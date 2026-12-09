// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Fbmcp.Pipeline.Segments;

/// <summary>
/// Ends a snapshot run in fbmcp-c (docs/features/datasets.md): <c>commit</c> after a successful run, so its rows replace
/// the workflow's earlier runs, or <c>abort</c> otherwise, so the run's partial rows are deleted and the last snapshot
/// stays whole. Sent once every row of the run was acknowledged.
/// </summary>
internal static class SnapshotCommit
{
    public const string Commit = "commit";
    public const string Abort = "abort";
    private const int MaxAttempts = 8;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(2) };

    /// <summary>The request body: snake_case, as the segment header.</summary>
    internal static byte[] Body(RowContext run, string outcome, long? rows)
    {
        using var buffer = new MemoryStream();
        using (var j = new Utf8JsonWriter(buffer))
        {
            j.WriteStartObject();
            j.WriteString("run_id"u8, run.RunId);
            j.WriteString("instance"u8, run.Instance);
            j.WriteString("workflow"u8, run.Workflow);
            j.WriteString("outcome"u8, outcome);
            if (rows is { } n) j.WriteNumber("rows"u8, n);
            j.WriteEndObject();
        }
        return buffer.ToArray();
    }

    /// <summary>Sends the outcome. Returns null when fbmcp-c took it, else why not.</summary>
    public static string? Send(SegmentTarget target, RowContext run, string outcome, long? rows, CancellationToken ct = default)
    {
        byte[] body = Body(run, outcome, rows);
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
            // 409: fbmcp-c has not stored every row yet; the last segment request may still be in its transaction.
            bool retry = status is null or HttpStatusCode.Conflict or HttpStatusCode.TooManyRequests
                or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError;
            if (!retry || attempt >= MaxAttempts)
            {
                return $"snapshot {outcome} to {target.Url} failed{(status is { } s ? $" ({(int)s})" : "")}: {Shorten(detail)}";
            }
            Thread.Sleep(delay);
            delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 5000));
        }
    }

    private static string Shorten(string s) => s.Length <= 300 ? s : s[..300] + "…";
}
