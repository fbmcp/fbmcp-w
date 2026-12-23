// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Fbmcp.Pipeline.Segments;

/// <summary>
/// Reports a finished run to fbmcp-c's <c>POST /ingest/runs</c> (docs/features/run-report.md), once, after the run's rows,
/// segments and snapshot call. For runs that no work item started; fbmcp-c would otherwise keep them at status running.
/// fbmcp-c stores it idempotently, so a failed request is sent again with the same body.
/// </summary>
internal static class RunReport
{
    private const int MaxAttempts = 8;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(2) };

    /// <summary>The request body: snake_case ids and times, camelCase stats, as fbmcp-c's contract.</summary>
    internal static byte[] Body(RowContext run, RunResult result)
    {
        using var buffer = new MemoryStream();
        using (var j = new Utf8JsonWriter(buffer))
        {
            j.WriteStartObject();
            j.WriteString("run_id"u8, run.RunId);
            j.WriteString("instance"u8, run.Instance);
            j.WriteString("workflow"u8, run.Workflow);
            // fbmcp-c knows succeeded, failed and cancelled; a run with some failed files is a success with its stats.
            j.WriteString("status"u8, result.Status switch
            {
                RunStatus.Failed => "failed",
                RunStatus.Cancelled => "cancelled",
                _ => "succeeded",
            });
            j.WriteString("started_at"u8, Iso(result.StartedAt));
            j.WriteString("finished_at"u8, Iso(result.FinishedAt));
            if (result.Error is { Length: > 0 } error) j.WriteString("error"u8, error);
            RunStats s = result.Stats ?? new RunStats();
            j.WriteStartObject("stats"u8);
            j.WriteNumber("files"u8, s.Files);
            j.WriteNumber("filesFailed"u8, s.FilesFailed);
            j.WriteNumber("records"u8, s.Records);
            j.WriteNumber("bytes"u8, s.Bytes);
            j.WriteNumber("rows"u8, s.Rows);
            j.WriteNumber("rejected"u8, s.Rejected);
            j.WriteNumber("durationMs"u8, s.DurationMs);
            j.WriteNumber("rowsPerSec"u8, s.RowsPerSec ?? 0);
            j.WriteEndObject();
            if (result.Source is { } src)
            {
                // What the source read (docs/features/sources.md); the name never holds a query string or a password.
                j.WriteStartObject("source"u8);
                j.WriteString("kind"u8, src.Kind);
                j.WriteString("name"u8, src.Name);
                j.WriteString("status"u8, src.Status);
                if (src.HttpStatus is { } http) j.WriteNumber("httpStatus"u8, http);
                j.WriteNumber("pages"u8, src.Pages);
                j.WriteNumber("requests"u8, src.Requests);
                j.WriteNumber("bytes"u8, src.Bytes);
                j.WriteNumber("recordsSeen"u8, src.RecordsSeen);
                j.WriteNumber("recordsOld"u8, src.RecordsOld);
                j.WriteNumber("recordsMatched"u8, src.RecordsMatched);
                j.WriteNumber("badTimes"u8, src.BadTimes);
                j.WriteBoolean("resumed"u8, src.Resumed);
                j.WriteBoolean("cursorSaved"u8, src.CursorSaved);
                j.WriteEndObject();
            }
            j.WriteEndObject();
        }
        return buffer.ToArray();
    }

    private static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>Sends the report. Returns null when fbmcp-c took it, else why not.</summary>
    public static string? Send(SegmentTarget target, RowContext run, RunResult result, CancellationToken ct = default)
    {
        byte[] body = Body(run, result);
        TimeSpan delay = TimeSpan.FromMilliseconds(100);
        for (int attempt = 1; ; attempt++)
        {
            HttpStatusCode? status = null;
            string detail;
            try
            {
                using var content = new ByteArrayContent(body);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                using var message = new HttpRequestMessage(HttpMethod.Post, target.Url) { Content = content };
                if (target.Token is { Length: > 0 } token) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using HttpResponseMessage response = Http.Send(message, ct);
                status = response.StatusCode;
                if (response.IsSuccessStatusCode) return null;
                using var reader = new StreamReader(response.Content.ReadAsStream(ct), Encoding.UTF8);
                detail = reader.ReadToEnd();
            }
            catch (HttpRequestException ex)
            {
                detail = ex.Message;
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
            {
                detail = "timed out: " + ex.Message;
            }
            bool retry = status is null or HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError;
            if (!retry || attempt >= MaxAttempts)
            {
                return $"run report to {target.Url} failed{(status is { } s ? $" ({(int)s})" : "")}: {(detail.Length <= 300 ? detail : detail[..300] + "…")}";
            }
            Thread.Sleep(delay);
            delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 5000));
        }
    }
}
