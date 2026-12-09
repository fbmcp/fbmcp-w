// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Fbmcp.Pipeline.Segments;

namespace Fbmcp.Pipeline.Measures;

/// <summary>
/// Sends measure rows to fbmcp-c's <c>/ingest/measures</c> (docs/features/measures.md): JSON
/// <c>{"request": n, "rows": [...]}</c>, at most <see cref="RowsPerRequest"/> rows a request. A failed request is retried
/// with the same number, which fbmcp-c de-duplicates, because it adds each request to what it holds. Sends on the
/// caller's thread: a flush is rare, and the run's rows wait for it.
/// </summary>
internal sealed class MeasureSender(SegmentTarget target, RowContext run) : IDisposable
{
    public const int RowsPerRequest = 2000;
    private const int MaxAttempts = 8;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(2) };
    private readonly CancellationTokenSource _cancel = new();
    private long _request;

    public ulong Rows { get; private set; }
    public ulong Requests { get; private set; }
    public ulong Bytes { get; private set; }
    public ulong Failures { get; private set; }

    /// <summary>Sends the rows. Throws <see cref="SegmentReportException"/> when fbmcp-c refuses them or keeps failing.</summary>
    public void Send(IReadOnlyList<MeasureRow> rows)
    {
        for (int i = 0; i < rows.Count; i += RowsPerRequest)
        {
            int n = Math.Min(RowsPerRequest, rows.Count - i);
            Post(Body(++_request, run, rows, i, n));
            Rows += (ulong)n;
        }
    }

    /// <summary>Stops a request in flight; the next send throws.</summary>
    public void Cancel() => _cancel.Cancel();

    public void Dispose() => _cancel.Dispose();

    public Fbmdr.ReporterStats Stats() =>
        new() { RowsWritten = Rows, BytesWritten = Bytes, Requests = Requests, Failures = Failures };

    /// <summary>The request body; every row carries the run, as fbmcp-c's other JSON ingest endpoints expect.</summary>
    internal static byte[] Body(long request, RowContext run, IReadOnlyList<MeasureRow> rows, int start, int count)
    {
        using var buffer = new MemoryStream();
        using (var j = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            j.WriteStartObject();
            j.WriteNumber("request"u8, request);
            j.WriteStartArray("rows"u8);
            for (int i = start; i < start + count; i++)
            {
                MeasureRow r = rows[i];
                j.WriteStartObject();
                j.WriteString("run_id"u8, run.RunId);
                j.WriteString("instance"u8, run.Instance);
                j.WriteString("workflow"u8, run.Workflow);
                if (run.Revision is { } rev) j.WriteNumber("workflow_revision"u8, rev);
                j.WriteString("config_hash"u8, run.ConfigHash);
                j.WriteString("cycle_id"u8, run.CycleId);
                j.WriteString("day"u8, r.Day);
                j.WriteString("dimension"u8, r.Dimension);
                j.WriteString("value"u8, r.Value);
                j.WriteString("measure"u8, r.Measure);
                j.WriteNumber("n"u8, r.N);
                if (r.Measure.Length > 0)
                {
                    j.WriteNumber("invalid"u8, r.Invalid);
                    j.WriteNumber("sum"u8, r.Sum);
                    if (r.Min is { } min) j.WriteNumber("min"u8, min);
                    if (r.Max is { } max) j.WriteNumber("max"u8, max);
                    if (r.Sketch is { } sketch)
                    {
                        j.WritePropertyName("sketch"u8);
                        sketch.Write(j);
                    }
                }
                j.WriteEndObject();
            }
            j.WriteEndArray();
            j.WriteEndObject();
        }
        return buffer.ToArray();
    }

    private void Post(byte[] body)
    {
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
                using HttpResponseMessage response = Http.Send(message, _cancel.Token);
                status = response.StatusCode;
                if (response.IsSuccessStatusCode)
                {
                    Requests++;
                    Bytes += (ulong)body.Length;
                    return;
                }
                using var reader = new StreamReader(response.Content.ReadAsStream(_cancel.Token), Encoding.UTF8);
                detail = reader.ReadToEnd();
            }
            catch (HttpRequestException ex)
            {
                detail = ex.Message;
            }
            catch (OperationCanceledException) when (_cancel.IsCancellationRequested)
            {
                throw new SegmentReportException("the measures report was cancelled");
            }
            catch (TaskCanceledException ex)
            {
                detail = "timed out: " + ex.Message;
            }
            Failures++;
            bool retry = status is null or HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError;
            if (!retry || attempt >= MaxAttempts)
            {
                throw new SegmentReportException(
                    $"fbmcp-c refused a measures request ({(status is { } s ? $"HTTP {(int)s}" : "no answer")}): {(detail.Length <= 300 ? detail : detail[..300])}");
            }
            Thread.Sleep(delay);
            delay = TimeSpan.FromMilliseconds(Math.Min(5000, delay.TotalMilliseconds * 2));
        }
    }
}
