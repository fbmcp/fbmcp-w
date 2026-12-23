// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Fbmcp.Config.Model;

namespace Fbmcp.Pipeline;

/// <summary>Where a file's records come from, written as the record's <c>source</c>.</summary>
public sealed record FileSource(string Archive, string InnerArchive, string Path, string Terminal = "");

/// <summary>The run's values on every row (docs/features/bridge.md), written as the record's <c>run</c>.</summary>
public sealed record RowContext
{
    public string Instance { get; init; } = "";
    public string CycleId { get; init; } = "";
    public string BackupDir { get; init; } = "";
    public string Workflow { get; init; } = "";
    public long? Revision { get; init; }
    public string ConfigHash { get; init; } = "";
    public string RunId { get; init; } = "";

    /// <summary>The <c>run</c> object as JSON, written once and copied into every record.</summary>
    public byte[] ToJson()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteString("instance"u8, Instance);
            w.WriteString("cycle_id"u8, CycleId);
            w.WriteString("backup_dir"u8, BackupDir);
            w.WriteString("workflow"u8, Workflow);
            if (Revision is { } r) w.WriteNumber("revision"u8, r);
            else w.WriteNull("revision"u8);
            w.WriteString("config_hash"u8, ConfigHash);
            w.WriteString("id"u8, RunId);
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }
}

/// <summary>
/// Writes fbmp records as NDJSON lines for fbmdr (docs/features/bridge.md):
/// <code>{"ts":…,"has_time":…,"date":…,"time":…,"line":…,"offset":…,"raw":…,"run":{…},"source":{…},"attrs":{…}}</code>
/// <c>flags</c> is added when fbmp set any. Records kept only for a rule step (tag mask bit 0 clear) are skipped. <c>date</c> and <c>time</c> are the timestamp's
/// wall-clock date and time (docs/features/bridge.md). Text that is not valid UTF-8 is written with
/// replacement characters instead of failing the run.
/// </summary>
internal sealed class NdjsonRecordWriter : IDisposable
{
    private static readonly JsonWriterOptions Options = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        SkipValidation = true,
    };

    private readonly BridgeConfig _bridge;
    private readonly byte[] _run;
    private readonly DeriveEngine? _derive;
    private readonly ConcurrentBag<WorkerState> _workerPool = new();
    private readonly WorkerState _seqState = new();
    private ArrayBufferWriter<byte>[]? _waveBuffers;

    public NdjsonRecordWriter(BridgeConfig bridge, RowContext? row = null, DeriveEngine? derive = null)
    {
        _bridge = bridge;
        _run = (row ?? new RowContext()).ToJson();
        _derive = derive;
    }

    public void Dispose()
    {
        _seqState.Dispose();
        while (_workerPool.TryTake(out WorkerState? s))
        {
            s.Dispose();
        }
    }

    /// <summary>
    /// Writes every record in <paramref name="batches"/>. <paramref name="owner"/> owns the native memory the
    /// batches point into and is kept alive until the write ends.
    /// Zero per-row and zero per-attribute P/Invoke calls.
    /// </summary>
    public long Write(
        IDisposable owner, IReadOnlyList<RecordBatchView> batches, FileSource source,
        IBufferWriter<byte> output, Func<bool> afterRecord, SummaryAggregator? summary = null,
        CategoryAggregator? categories = null)
    {
        int count = 0;
        for (int b = 0; b < batches.Count; b++)
        {
            count += batches[b].Count;
        }
        if (count == 0)
        {
            return 0;
        }
        if (count < 256)
        {
            long seqWritten = WriteSequential(batches, source, output, afterRecord, summary, categories);
            GC.KeepAlive(owner);
            return seqWritten;
        }

        // Encode, hash, and aggregate summaries in parallel waves so all cores saturate JSON encoding
        // while keeping peak memory bounded and feeding fbmdr continuously in exact record order.
        const int chunkSize = 1024;
        var chunks = new List<(int BatchIdx, int RowStart, int RowEnd)>((count + chunkSize - 1) / chunkSize);
        for (int b = 0; b < batches.Count; b++)
        {
            int bc = batches[b].Count;
            for (int s = 0; s < bc; s += chunkSize)
            {
                chunks.Add((b, s, Math.Min(s + chunkSize, bc)));
            }
        }

        int workers = Math.Max(1, Environment.ProcessorCount);
        long written = 0;

        if (_waveBuffers is null || _waveBuffers.Length < workers)
        {
            _waveBuffers = new ArrayBufferWriter<byte>[workers];
            for (int i = 0; i < workers; i++)
            {
                _waveBuffers[i] = new ArrayBufferWriter<byte>(chunkSize * 512);
            }
        }
        ArrayBufferWriter<byte>[] waveBuffers = _waveBuffers;
        SummaryAggregator.LocalAccumulator[]? chunkSummaries = null;
        if (summary is not null)
        {
            int slots = Math.Min(workers, chunks.Count);
            chunkSummaries = new SummaryAggregator.LocalAccumulator[slots];
            for (int i = 0; i < slots; i++)
            {
                chunkSummaries[i] = summary.CreateLocal();
            }
        }
        CategoryAggregator.LocalAccumulator[]? chunkCategories = null;
        if (categories is not null)
        {
            int slots = Math.Min(workers, chunks.Count);
            chunkCategories = new CategoryAggregator.LocalAccumulator[slots];
            for (int i = 0; i < slots; i++)
            {
                chunkCategories[i] = categories.CreateLocal();
            }
        }

        int[] chunkKept = new int[workers];
        for (int waveStart = 0; waveStart < chunks.Count; waveStart += workers)
        {
            int numChunks = Math.Min(workers, chunks.Count - waveStart);

            Parallel.For(
                0,
                numChunks,
                new ParallelOptions { MaxDegreeOfParallelism = workers },
                () => _workerPool.TryTake(out WorkerState? s) ? s : new WorkerState(),
                (c, _, state) =>
                {
                    (int batchIdx, int start, int end) = chunks[waveStart + c];
                    RecordBatchView batch = batches[batchIdx];
                    ArrayBufferWriter<byte> buf = waveBuffers[c];
                    buf.ResetWrittenCount();
                    SummaryAggregator.LocalAccumulator? localSummary = chunkSummaries is not null ? chunkSummaries[c] : null;
                    localSummary?.Clear();
                    CategoryAggregator.LocalAccumulator? localCategories = chunkCategories is not null ? chunkCategories[c] : null;
                    localCategories?.Clear();

                    Utf8JsonWriter w = state.RecordWriter;
                    w.Reset(buf);
                    bool tagged = batch.HasTags;
                    int kept = 0;
                    for (int i = start; i < end; i++)
                    {
                        if (tagged && (batch.TagMask(i) & 1) == 0)
                        {
                            continue; // A rule step line only: not a row.
                        }
                        WriteRecord(w, in batch, i, source, state, localSummary, localCategories);
                        w.Flush();
                        buf.Write("\n"u8);
                        w.Reset(buf);
                        kept++;
                    }
                    chunkKept[c] = kept;
                    return state;
                },
                state => _workerPool.Add(state));

            for (int c = 0; c < numChunks; c++)
            {
                ArrayBufferWriter<byte> buf = waveBuffers[c];
                ReadOnlySpan<byte> span = buf.WrittenSpan;
                int sliceStart = 0;
                while (sliceStart < span.Length)
                {
                    int take = Math.Min(65536, span.Length - sliceStart);
                    output.Write(span.Slice(sliceStart, take));
                    sliceStart += take;
                    if (!afterRecord())
                    {
                        GC.KeepAlive(owner);
                        return written;
                    }
                }
                if (chunkSummaries is not null)
                {
                    summary!.Merge(chunkSummaries[c]);
                }
                if (chunkCategories is not null)
                {
                    categories!.Merge(chunkCategories[c]);
                }
                written += chunkKept[c];
                if (buf.Capacity > (8 << 20))
                {
                    waveBuffers[c] = new ArrayBufferWriter<byte>(chunkSize * 512);
                }
            }
        }
        GC.KeepAlive(owner);
        return written;
    }

    private long WriteSequential(
        IReadOnlyList<RecordBatchView> batches, FileSource source, IBufferWriter<byte> output,
        Func<bool> afterRecord, SummaryAggregator? summary, CategoryAggregator? categories)
    {
        long written = 0;
        WorkerState state = _seqState;
        Utf8JsonWriter w = state.RecordWriter;
        w.Reset(output);
        SummaryAggregator.LocalAccumulator? localSummary = summary?.CreateLocal();
        CategoryAggregator.LocalAccumulator? localCategories = categories?.CreateLocal();
        try
        {
            for (int b = 0; b < batches.Count; b++)
            {
                RecordBatchView batch = batches[b];
                int count = batch.Count;
                bool tagged = batch.HasTags;
                for (int i = 0; i < count; i++)
                {
                    if (tagged && (batch.TagMask(i) & 1) == 0)
                    {
                        continue; // A rule step line only: not a row.
                    }
                    WriteRecord(w, in batch, i, source, state, localSummary, localCategories);
                    w.Flush();
                    output.Write("\n"u8);
                    w.Reset(output);
                    written++;
                    if (!afterRecord())
                    {
                        return written;
                    }
                }
            }
        }
        finally
        {
            if (localSummary is not null)
            {
                summary!.Merge(localSummary);
            }
            if (localCategories is not null)
            {
                categories!.Merge(localCategories);
            }
        }
        return written;
    }

    private void WriteRecord(
        Utf8JsonWriter w, in RecordBatchView batch, int rowIndex, FileSource source,
        WorkerState state, SummaryAggregator.LocalAccumulator? localSummary,
        CategoryAggregator.LocalAccumulator? localCategories = null)
    {
        // Read attributes directly from columnar spans, deduplicate in managed code, and sort by ordinal
        // key order so the same sorted list drives attrs and SummaryAggregator.
        List<RowAttr> attrList = state.AttrList;
        attrList.Clear();
        int attrBegin = batch.AttrBegin(rowIndex);
        int n = batch.AttrCount(rowIndex);
        DuplicateAttributes dupMode = _bridge.DuplicateAttributes;
        for (int a = 0; a < n; a++)
        {
            int attrIdx = attrBegin + a;
            ReadOnlySpan<byte> attrKey = batch.AttrKey(attrIdx);
            ReadOnlySpan<byte> attrVal = batch.AttrValue(attrIdx);
            string key = state.DecodeKey(attrKey);
            int existing = -1;
            Span<RowAttr> curSpan = CollectionsMarshal.AsSpan(attrList);
            for (int k = 0; k < curSpan.Length; k++)
            {
                if (string.Equals(curSpan[k].Key, key, StringComparison.Ordinal))
                {
                    existing = k;
                    break;
                }
            }
            if (existing < 0)
            {
                // The value stays the batch's bytes; it becomes a string only if a summary or category reads it.
                attrList.Add(RowAttr.FromBatch(key, attrVal));
            }
            else
            {
                switch (dupMode)
                {
                    case DuplicateAttributes.First:
                        break;
                    case DuplicateAttributes.Last:
                        curSpan[existing].Value = Encoding.UTF8.GetString(attrVal);
                        break;
                    default:
                        ref RowAttr entry = ref curSpan[existing];
                        string val = Encoding.UTF8.GetString(attrVal);
                        if (entry.Values is null)
                        {
                            entry.Values = [entry.Value, val];
                        }
                        else
                        {
                            entry.Values.Add(val);
                        }
                        break;
                }
            }
        }

        if (_derive is not null)
        {
            state.Derived ??= new string?[_derive.Count];
            _derive.Evaluate(in batch, rowIndex, source, state.Derived);
            for (int d = 0; d < _derive.Count; d++)
            {
                if (state.Derived[d] is { } dv)
                {
                    attrList.Add(new RowAttr { Key = _derive.Names[d], Value = dv, FirstValue = dv, Values = null });
                }
            }
        }

        Span<RowAttr> sortedAttrs = CollectionsMarshal.AsSpan(attrList);
        if (sortedAttrs.Length > 1)
        {
            SortAttrs(sortedAttrs);
        }

        ArrayBufferWriter<byte> attrs = state.Attrs;
        Utf8JsonWriter attrsWriter = state.AttrsWriter;
        attrs.ResetWrittenCount();
        attrsWriter.Reset(attrs);
        attrsWriter.WriteStartObject();
        for (int i = 0; i < sortedAttrs.Length; i++)
        {
            ref readonly RowAttr e = ref sortedAttrs[i];
            attrsWriter.WritePropertyName(e.Key);
            if (e.Values is { } list)
            {
                attrsWriter.WriteStartArray();
                for (int j = 0; j < list.Count; j++)
                {
                    attrsWriter.WriteStringValue(list[j]);
                }
                attrsWriter.WriteEndArray();
            }
            else if (e.TryGetUtf8(out ReadOnlySpan<byte> utf8))
            {
                WriteText(attrsWriter, utf8);
            }
            else
            {
                attrsWriter.WriteStringValue(e.Value);
            }
        }
        attrsWriter.WriteEndObject();
        attrsWriter.Flush();
        ReadOnlySpan<byte> attrsJson = attrs.WrittenSpan;

        bool hasTime = batch.HasTime(rowIndex);
        long timestampNs = batch.TimestampNs(rowIndex);
        long? ts = hasTime ? timestampNs : null;
        string? date = null;
        Span<byte> time = stackalloc byte[TimeLength];
        if (hasTime && ToDateTime(timestampNs) is { } t)
        {
            date = state.FormatDate(t);
            FormatTime(t, time);
        }
        ReadOnlySpan<byte> raw = batch.Raw(rowIndex);
        ulong lineNumber = batch.LineNumber(rowIndex);
        ulong byteOffset = batch.ByteOffset(rowIndex);
        byte flags = batch.Flags(rowIndex);

        w.WriteStartObject();
        if (ts is { } tsValue)
        {
            w.WriteNumber("ts"u8, tsValue);
        }
        else
        {
            w.WriteNull("ts"u8);
        }
        w.WriteBoolean("has_time"u8, hasTime);
        if (date is not null)
        {
            w.WriteString("date"u8, date);
            w.WriteString("time"u8, time);
        }
        else
        {
            w.WriteNull("date"u8);
            w.WriteNull("time"u8);
        }
        w.WriteNumber("line"u8, lineNumber);
        w.WriteNumber("offset"u8, byteOffset);
        if (flags != 0)
        {
            w.WriteNumber("flags"u8, flags);
        }
        w.WritePropertyName("raw"u8);
        WriteText(w, raw);

        w.WritePropertyName("run"u8);
        w.WriteRawValue(_run, skipInputValidation: true);

        w.WriteStartObject("source"u8);
        w.WriteString("archive"u8, source.Archive);
        w.WriteString("inner"u8, source.InnerArchive);
        w.WriteString("path"u8, source.Path);
        w.WriteString("terminal"u8, source.Terminal);
        w.WriteEndObject();

        w.WritePropertyName("attrs"u8);
        w.WriteRawValue(attrsJson, skipInputValidation: true);

        w.WriteEndObject();

        localSummary?.Add(source, hasTime, timestampNs, date, sortedAttrs);
        localCategories?.Add(source, hasTime, timestampNs, date, sortedAttrs);
    }

    /// <summary>
    /// Writes UTF-8 text as a JSON string straight from its bytes. Text that is not valid UTF-8 goes through a string
    /// first, as it always did, so each invalid sequence becomes a replacement character (U+FFFD).
    /// </summary>
    private static void WriteText(Utf8JsonWriter w, ReadOnlySpan<byte> utf8)
    {
        if (Utf8.IsValid(utf8))
        {
            w.WriteStringValue(utf8);
        }
        else
        {
            w.WriteStringValue(Encoding.UTF8.GetString(utf8));
        }
    }

    private const int TimeLength = 12;

    /// <summary>The wall-clock time as <c>HH:mm:ss.fff</c>, the same text as <c>DateTime.ToString</c> with that format.</summary>
    private static void FormatTime(DateTime t, Span<byte> into)
    {
        Two(t.Hour, into);
        into[2] = (byte)':';
        Two(t.Minute, into[3..]);
        into[5] = (byte)':';
        Two(t.Second, into[6..]);
        into[8] = (byte)'.';
        int ms = t.Millisecond;
        into[9] = (byte)('0' + ms / 100);
        into[10] = (byte)('0' + ms / 10 % 10);
        into[11] = (byte)('0' + ms % 10);

        static void Two(int v, Span<byte> at)
        {
            at[0] = (byte)('0' + v / 10);
            at[1] = (byte)('0' + v % 10);
        }
    }

    private static void SortAttrs(Span<RowAttr> span)
    {
        if (span.Length <= 32)
        {
            for (int i = 1; i < span.Length; i++)
            {
                RowAttr cur = span[i];
                int j = i - 1;
                while (j >= 0 && string.CompareOrdinal(span[j].Key, cur.Key) > 0)
                {
                    span[j + 1] = span[j];
                    j--;
                }
                span[j + 1] = cur;
            }
            return;
        }
        span.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));
    }

    /// <summary>fbmp's timestamp as a date and time, or null when it is out of range.</summary>
    internal static DateTime? ToDateTime(long ns)
    {
        long ticks = ns / 100;
        long max = DateTime.MaxValue.Ticks - DateTime.UnixEpoch.Ticks;
        long min = -DateTime.UnixEpoch.Ticks;
        return ticks < min || ticks > max ? null : DateTime.UnixEpoch.AddTicks(ticks);
    }

    private sealed class WorkerState : IDisposable
    {
        public readonly ArrayBufferWriter<byte> Attrs = new(1024);
        public readonly Utf8JsonWriter RecordWriter;
        public readonly Utf8JsonWriter AttrsWriter;
        public readonly List<RowAttr> AttrList = new(16);
        public string?[]? Derived;
        private readonly List<(byte[] Utf8, string Text)> _keyCache = new(16);
        private long _lastDayNumber = -1;
        private string _lastDate = "";

        public WorkerState()
        {
            RecordWriter = new Utf8JsonWriter(Attrs, Options);
            AttrsWriter = new Utf8JsonWriter(Attrs, Options);
        }

        public string DecodeKey(ReadOnlySpan<byte> utf8)
        {
            if (utf8.Length <= 64)
            {
                for (int i = 0; i < _keyCache.Count; i++)
                {
                    if (utf8.SequenceEqual(_keyCache[i].Utf8))
                    {
                        return _keyCache[i].Text;
                    }
                }
                string s = Encoding.UTF8.GetString(utf8);
                if (_keyCache.Count < 64)
                {
                    _keyCache.Add((utf8.ToArray(), s));
                }
                return s;
            }
            return Encoding.UTF8.GetString(utf8);
        }

        public string FormatDate(DateTime t)
        {
            long day = t.Ticks / TimeSpan.TicksPerDay;
            if (day == _lastDayNumber)
            {
                return _lastDate;
            }
            _lastDayNumber = day;
            _lastDate = t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            return _lastDate;
        }

        public void Dispose()
        {
            RecordWriter.Dispose();
            AttrsWriter.Dispose();
        }
    }
}
