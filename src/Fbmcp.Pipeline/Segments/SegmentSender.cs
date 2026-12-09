// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Encodings.Web;
using System.Text.Json;
using Fbmcp.Native;

namespace Fbmcp.Pipeline.Segments;

/// <summary>Where a run's segments go: fbmcp-c's /ingest/segments, with the agent's token.</summary>
internal sealed record SegmentTarget(Uri Url, string? Token);

/// <summary>The segment report failed: fbmcp-c refused a request, or kept failing.</summary>
internal sealed class SegmentReportException : IOException
{
    public SegmentReportException()
    {
    }

    public SegmentReportException(string message) : base(message)
    {
    }

    public SegmentReportException(string message, Exception inner) : base(message, inner)
    {
    }
}

/// <summary>
/// Sends one run's segments to fbmcp-c (docs/features/segments.md): each segment is compressed with zstd-1 on the thread
/// pool, up to <see cref="SegmentsPerRequest"/> segments make one request, and a request leaves after at most
/// <see cref="FlushAfter"/> so a quiet workflow's rows still show up quickly. Requests in flight are capped for the
/// whole process (a fixed number of credits), and each run holds at most a few waiting, so memory is a sum of
/// configured bounds. A failed request is retried with the same number, which fbmcp-c de-duplicates.
/// </summary>
internal sealed class SegmentSender : IDisposable
{
    public const int SegmentsPerRequest = 16;
    public static readonly TimeSpan FlushAfter = TimeSpan.FromMilliseconds(250);
    private const int MaxAttempts = 8;

    /// <summary>Requests in flight across every run of the process.</summary>
    private static readonly SemaphoreSlim Credits = new(Window(), Window());

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        MaxConnectionsPerServer = Window(),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        AutomaticDecompression = DecompressionMethods.None,
    })
    { Timeout = TimeSpan.FromMinutes(2) };

    private readonly SegmentTarget _target;
    private readonly RowContext _run;
    private readonly string _rule;
    private readonly System.Runtime.CompilerServices.StrongBox<long> _request;
    private readonly object _gate = new();
    private readonly List<Task<byte[]>> _pending = [];
    private readonly SemaphoreSlim _queued = new(4, 4);
    private readonly List<Task> _inFlight = [];
    private readonly CancellationTokenSource _cancel = new();
    private readonly Timer _timer;
    private long _firstPendingAt;
    private Exception? _failure;
    private long _rows, _requests, _bytes, _failures, _segments;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    /// <param name="rule">For rule segments, the rule whose rows they hold; '' for match rows.</param>
    /// <param name="requests">The request counter, shared by the senders of a run's rule segments.</param>
    public SegmentSender(SegmentTarget target, RowContext run, string rule = "", System.Runtime.CompilerServices.StrongBox<long>? requests = null)
    {
        _target = target;
        _run = run;
        _rule = rule;
        _request = requests ?? new();
        _timer = new Timer(_ => FlushIfOld(), null, FlushAfter, FlushAfter);
    }

    /// <summary>The number of requests in flight across the process: FBMCP_SEGMENT_WINDOW, default 16.</summary>
    public static int Window() =>
        int.TryParse(Environment.GetEnvironmentVariable("FBMCP_SEGMENT_WINDOW"), out int w) && w > 0 ? Math.Min(w, 256) : 16;

    /// <summary>False once a request failed for good: the run should stop producing.</summary>
    public bool Accepting => Volatile.Read(ref _failure) is null;

    public long Rows => Interlocked.Read(ref _rows);

    /// <summary>Queues a segment; compression starts at once on the thread pool.</summary>
    public void Add(EncodedSegment segment)
    {
        Interlocked.Add(ref _rows, segment.Rows);
        Interlocked.Increment(ref _segments);
        Task<byte[]> compressed = Task.Run(() => Wire(segment));
        List<Task<byte[]>>? full = null;
        lock (_gate)
        {
            if (_pending.Count == 0) _firstPendingAt = _clock.ElapsedMilliseconds;
            _pending.Add(compressed);
            if (_pending.Count >= SegmentsPerRequest)
            {
                full = [.. _pending];
                _pending.Clear();
            }
        }
        if (full is not null) Send(full, wait: true);
    }

    private void FlushIfOld()
    {
        List<Task<byte[]>>? due = null;
        lock (_gate)
        {
            if (_pending.Count > 0 && _clock.ElapsedMilliseconds - _firstPendingAt >= FlushAfter.TotalMilliseconds)
            {
                due = [.. _pending];
                _pending.Clear();
            }
        }
        if (due is not null) Send(due, wait: false);
    }

    /// <summary>Sends what is left and waits for every request. Throws <see cref="SegmentReportException"/> on failure.</summary>
    public Fbmdr.ReporterStats Complete()
    {
        _timer.Change(Timeout.Infinite, Timeout.Infinite);
        List<Task<byte[]>> rest;
        lock (_gate)
        {
            rest = [.. _pending];
            _pending.Clear();
        }
        if (rest.Count > 0) Send(rest, wait: true);
        Task[] all;
        lock (_inFlight) all = [.. _inFlight];
        try
        {
            Task.WaitAll(all);
        }
        catch (AggregateException)
        {
            // The failure is recorded below.
        }
        if (Volatile.Read(ref _failure) is { } failure)
        {
            throw failure as SegmentReportException ?? new SegmentReportException(failure.Message, failure);
        }
        return new Fbmdr.ReporterStats
        {
            RowsWritten = (ulong)Rows,
            BytesWritten = (ulong)Interlocked.Read(ref _bytes),
            Requests = (ulong)Interlocked.Read(ref _requests),
            Failures = (ulong)Interlocked.Read(ref _failures),
        };
    }

    public void Cancel() => _cancel.Cancel();

    /// <summary>One segment on the wire: metadata, then FC2\0 per-column sections or legacy single-frame columns.</summary>
    private static byte[] Wire(EncodedSegment s)
    {
        if (s.Fc2 is { } fc2)
        {
            return WireFc2(s.Meta, fc2);
        }
        byte[] cols = s.Columns!;
        int bound = Zstd.Bound(cols.Length);
        byte[] buf = new byte[4 + s.Meta.Length + 8 + bound];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, (uint)s.Meta.Length);
        s.Meta.CopyTo(buf.AsSpan(4));
        int at = 4 + s.Meta.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(at), (uint)cols.Length);
        int n = Zstd.Compress(cols, buf.AsSpan(at + 8), level: 1);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(at + 4), (uint)n);
        Array.Resize(ref buf, at + 8 + n);
        return buf;
    }

    private static byte[] WireFc2(byte[] meta, Fc2Columns f)
    {
        int totalRaw = f.Time.Length + f.Meta.Length + f.Raw.Length;
        for (int a = 0; a < f.Attrs.Length; a++) totalRaw += f.Attrs[a].Bytes.Length;
        if (totalRaw < 1) totalRaw = 1;

        var header = new ByteWriter(64 + f.Attrs.Length * 32);
        header.Bytes("FC2\0"u8);
        header.Var((ulong)f.Rows);
        header.Var((ulong)f.Attrs.Length);
        header.Byte(f.HasTime ? (byte)1 : (byte)0);

        var payload = new ByteWriter(Math.Max(256, totalRaw / 2));

        static void WriteSection(ByteWriter h, ByteWriter p, ReadOnlySpan<byte> raw)
        {
            if (raw.IsEmpty)
            {
                h.U32(0);
                h.U32(0);
                h.U32(0);
                return;
            }
            uint off = (uint)p.Length;
            int bound = Zstd.Bound(raw.Length);
            int n = Zstd.Compress(raw, p.GetSpan(bound), level: 1);
            p.Advance(n);
            h.U32(off);
            h.U32((uint)n);
            h.U32((uint)raw.Length);
        }

        WriteSection(header, payload, f.Time);
        WriteSection(header, payload, f.Meta);
        WriteSection(header, payload, f.Raw);
        for (int a = 0; a < f.Attrs.Length; a++)
        {
            Fc2AttrColumn col = f.Attrs[a];
            header.Byte(col.Kind);
            WriteSection(header, payload, col.Bytes);
            if (col.Kind is SegmentEncoder.ColFloat64 or SegmentEncoder.ColFloat64WithText)
            {
                header.F64(col.Min);
                header.F64(col.Max);
            }
        }

        int dataLen = header.Length + payload.Length;
        byte[] buf = new byte[4 + meta.Length + 8 + dataLen];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, (uint)meta.Length);
        meta.CopyTo(buf.AsSpan(4));
        int at = 4 + meta.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(at), (uint)totalRaw);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(at + 4), (uint)dataLen);
        header.Span.CopyTo(buf.AsSpan(at + 8));
        payload.Span.CopyTo(buf.AsSpan(at + 8 + header.Length));
        return buf;
    }

    private void Send(List<Task<byte[]>> segments, bool wait)
    {
        if (!Accepting) return;
        // Back-pressure: a run waits when it has several requests queued, so it never runs ahead of fbmcp-c.
        if (wait)
        {
            try
            {
                _queued.Wait(_cancel.Token);
            }
            catch (OperationCanceledException)
            {
                return; // The run was cancelled; its status says so.
            }
        }
        else if (!_queued.Wait(0))
        {
            // The timer never blocks; it puts the segments back for the next full request.
            lock (_gate)
            {
                if (_pending.Count == 0) _firstPendingAt = _clock.ElapsedMilliseconds;
                _pending.InsertRange(0, segments);
            }
            return;
        }
        // Numbered only once it will be sent: a number is never reused, or fbmcp-c would drop it as a repeat.
        long request = Interlocked.Increment(ref _request.Value);
        Task t = Task.Run(async () =>
        {
            try
            {
                byte[][] wires = await Task.WhenAll(segments).ConfigureAwait(false);
                byte[] body = Body(request, wires);
                await PostAsync(body).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !_cancel.IsCancellationRequested)
            {
                Interlocked.CompareExchange(ref _failure, ex, null);
            }
            finally
            {
                _queued.Release();
            }
        });
        lock (_inFlight)
        {
            _inFlight.RemoveAll(x => x.IsCompleted);
            _inFlight.Add(t);
        }
    }

    private byte[] Body(long request, byte[][] wires)
    {
        var w = new ByteWriter(64 + wires.Sum(x => x.Length) + 512);
        w.Bytes("FBS1"u8);
        byte[] header = Header(request);
        w.U32((uint)header.Length);
        w.Bytes(header);
        w.U32((uint)wires.Length);
        foreach (byte[] s in wires) w.Bytes(s);
        w.U32(Crc32C(w.Span));
        return w.Span.ToArray();
    }

    private byte[] Header(long request)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(512);
        using (var j = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            j.WriteStartObject();
            j.WriteNumber("request"u8, request);
            j.WriteString("run_id"u8, _run.RunId);
            j.WriteString("instance"u8, _run.Instance);
            j.WriteString("cycle_id"u8, _run.CycleId);
            j.WriteString("backup_dir"u8, _run.BackupDir);
            j.WriteString("workflow"u8, _run.Workflow);
            if (_run.Revision is { } r) j.WriteNumber("revision"u8, r);
            else j.WriteNull("revision"u8);
            j.WriteString("config_hash"u8, _run.ConfigHash);
            if (_rule.Length > 0) j.WriteString("rule"u8, _rule);
            j.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private async Task PostAsync(byte[] body)
    {
        TimeSpan delay = TimeSpan.FromMilliseconds(100);
        for (int attempt = 1; ; attempt++)
        {
            await Credits.WaitAsync(_cancel.Token).ConfigureAwait(false);
            HttpStatusCode? status = null;
            string? detail = null;
            try
            {
                using var content = new ByteArrayContent(body);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.fbmcp.segments");
                using var message = new HttpRequestMessage(HttpMethod.Post, _target.Url) { Content = content };
                if (_target.Token is { Length: > 0 } token) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using HttpResponseMessage response = await Http.SendAsync(message, _cancel.Token).ConfigureAwait(false);
                status = response.StatusCode;
                if (response.IsSuccessStatusCode)
                {
                    Interlocked.Increment(ref _requests);
                    Interlocked.Add(ref _bytes, body.Length);
                    return;
                }
                detail = await response.Content.ReadAsStringAsync(_cancel.Token).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                detail = ex.Message;
            }
            catch (TaskCanceledException ex) when (!_cancel.IsCancellationRequested)
            {
                detail = "timed out: " + ex.Message;
            }
            finally
            {
                Credits.Release();
            }
            Interlocked.Increment(ref _failures);
            bool retry = status is null or HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError;
            if (!retry || attempt >= MaxAttempts)
            {
                throw new SegmentReportException(
                    $"fbmcp-c refused a segment request ({(status is null ? "no answer" : $"HTTP {(int)status}")}): {Truncate(detail)}");
            }
            await Task.Delay(delay, _cancel.Token).ConfigureAwait(false);
            delay = TimeSpan.FromMilliseconds(Math.Min(5000, delay.TotalMilliseconds * 2));
        }
    }

    private static string Truncate(string? s) => s is null ? "" : s.Length <= 300 ? s : s[..300];

    internal static uint Crc32C(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        int i = 0;
        for (; i + 8 <= data.Length; i += 8) crc = System.Numerics.BitOperations.Crc32C(crc, BinaryPrimitives.ReadUInt64LittleEndian(data[i..]));
        for (; i < data.Length; i++) crc = System.Numerics.BitOperations.Crc32C(crc, data[i]);
        return ~crc;
    }

    public void Dispose()
    {
        _timer.Dispose();
        _cancel.Cancel();
        Task[] all;
        lock (_inFlight) all = [.. _inFlight];
        try
        {
            Task.WaitAll(all);
        }
        catch (AggregateException)
        {
        }
        _cancel.Dispose();
        _queued.Dispose();
    }
}
