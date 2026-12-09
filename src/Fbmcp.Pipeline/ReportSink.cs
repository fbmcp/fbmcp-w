// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using Fbmcp.Config.Model;
using Fbmp;
using Fbmcp.Pipeline.Measures;
using Fbmcp.Pipeline.Rules;
using Fbmcp.Pipeline.Segments;
using Fbmdr;

namespace Fbmcp.Pipeline;

/// <summary>
/// The report stage. Rows bound for fbmcp-c are encoded as segments straight from fbmp's batches and sent by
/// <see cref="SegmentSender"/> (docs/features/segments.md); rows for any other destination still go to an fbmdr context as
/// NDJSON, which reads on its own thread. <see cref="Write"/> may be called from any thread.
/// </summary>
internal sealed class ReportSink : IDisposable
{
    private readonly FbmdrContext? _context;
    private readonly ChunkPipe? _pipe;
    private readonly NdjsonRecordWriter? _writer;
    private readonly Task<ReportStats>? _reader;
    private readonly SegmentEncoder? _encoder;
    private readonly SegmentSender? _sender;
    private readonly SummaryAggregator? _summary;
    private readonly SummaryAggregator.LocalAccumulator? _local;
    private readonly SummaryRows? _summaryRows;
    private readonly CategoryAggregator? _categories;
    private readonly CategoryRows? _categoryRows;
    private readonly string?[]? _categoryValues;
    private readonly RuleCollector? _rules;
    private readonly Sandbox.ExplainCollector? _explain;
    private readonly MeasureAggregator? _measures;
    private readonly MeasureRows? _measureRows;
    private readonly MeasureSender? _measureSender;
    private SegmentReportException? _measureFailure;
    private readonly object _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _bytesIn;
    private bool _completed;

    /// <param name="fbmdrConfig">The fbmdr config of the other destinations, or null when there are none.</param>
    /// <param name="segments">fbmcp-c's segment endpoint, or null when no row goes to fbmcp-c.</param>
    /// <param name="attributes">The attributes a row keeps (<c>report.attributes</c>).</param>
    /// <param name="fbmdrLicensePath">fbmdr's license file, or null to let fbmdr find its own.</param>
    /// <param name="rules">Buffers the rule step lines, when the workflow has rules. Records kept only for a rule step
    /// (tag mask bit 0 clear) go only there: they are not rows and are not counted (docs/features/rules.md).</param>
    /// <param name="measures">Adds up the dataset's measures, sent to fbmcp-c next to the segments
    /// (docs/features/measures.md). Only used with <paramref name="segments"/>.</param>
    public ReportSink(
        string? fbmdrConfig, BridgeConfig bridge, RowContext? row = null, SummaryAggregator? summary = null,
        SegmentTarget? segments = null, IReadOnlyList<string>? attributes = null, CategoryAggregator? categories = null,
        string? fbmdrLicensePath = null, RuleCollector? rules = null, Sandbox.ExplainCollector? explain = null,
        MeasureAggregator? measures = null)
    {
        _explain = explain;
        _summary = summary;
        _rules = rules;
        _categories = categories;
        if (categories is { Count: > 0 })
        {
            _categoryRows = new CategoryRows(categories);
            _categoryValues = new string?[categories.Count];
        }
        if (segments is not null)
        {
            IReadOnlyList<string> attrs = attributes ?? [];
            IReadOnlyList<string> categoryNames = categories is { Count: > 0 } ? categories.Names : [];
            _encoder = new SegmentEncoder([.. attrs, .. categoryNames], bridge.DuplicateAttributes);
            _sender = new SegmentSender(segments, row ?? new RowContext());
            _encoder.OnSegment = _sender.Add;
            if (measures is not null)
            {
                _measures = measures;
                _measureRows = new MeasureRows(measures);
                _measureSender = new MeasureSender(SegmentRoute.Measures(segments), row ?? new RowContext());
                measures.OnFlush = SendMeasures;
            }
            if (summary is not null)
            {
                _local = summary.CreateLocal();
                _summaryRows = new SummaryRows(summary);
            }
        }
        if (fbmdrConfig is null)
        {
            return;
        }
        _pipe = new ChunkPipe();
        _context = FbmdrContexts.Create(fbmdrConfig, fbmdrLicensePath);
        _writer = new NdjsonRecordWriter(bridge, row);
        FbmdrContext context = _context;
        ChunkPipe pipe = _pipe;
        _reader = Task.Factory.StartNew(
            () =>
            {
                try
                {
                    return context.ReportStream(pipe.Reader);
                }
                finally
                {
                    pipe.StopReader();
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    /// <summary>False once a destination stopped (it failed or was cancelled): stop producing.</summary>
    public bool Accepting => (_pipe is null || !_pipe.ReaderStopped) && (_sender is null || _sender.Accepting) && _measureFailure is null;

    /// <summary>Dimensions that look like one value per row (an id); see <see cref="MeasureAggregator.UniqueDimensions"/>.</summary>
    public IReadOnlyList<string> UniqueDimensions => _measures?.UniqueDimensions() ?? [];

    private void SendMeasures(IReadOnlyList<MeasureRow> rows)
    {
        if (_measureFailure is not null) return;
        try
        {
            _measureSender!.Send(rows);
        }
        catch (SegmentReportException ex)
        {
            _measureFailure = ex;
        }
    }

    /// <summary>Writes a file's records. Returns false if a destination stopped.</summary>
    public bool Write(FbmpResults results, FileSource source)
    {
        int batchCount = results.BatchCount;
        var batches = new FbmpBatchView[batchCount];
        for (int b = 0; b < batchCount; b++)
        {
            batches[b] = results.GetBatch(b);
        }
        return Write(results, batches, source);
    }

    /// <summary>Writes a subset of columnar batches belonging to one file. Returns false if a destination stopped.</summary>
    public bool Write(FbmpResults results, IReadOnlyList<FbmpBatchView> batches, FileSource source)
    {
        lock (_gate)
        {
            if (_completed || !Accepting)
            {
                return false;
            }
            bool ok = true;
            // Explain sessions (the sandbox) also deliver records that passed nothing (mask 0); every path below
            // skips them, so only the explain collector sees them.
            _explain?.Add(batches, source);
            _rules?.Add(batches, source);
            if (_encoder is not null)
            {
                for (int b = 0; b < batches.Count; b++)
                {
                    FbmpBatchView batch = batches[b];
                    int n = batch.Count;
                    bool tagged = batch.HasTags;
                    for (int i = 0; i < n; i++)
                    {
                        if (tagged && (batch.TagMask(i) & 1) == 0)
                        {
                            continue; // A rule step line only.
                        }
                        if (_categoryRows is not null)
                        {
                            _categoryRows.Add(_categories!, _categoryValues!, in batch, i, source);
                        }
                        _encoder.Add(in batch, i, source, _categoryValues);
                        _bytesIn += batch.Raw(i).Length;
                        _summaryRows?.Add(_local!, in batch, i, source);
                        _measureRows?.Add(in batch, i, source);
                    }
                }
                // A segment never spans two files.
                _encoder.Finish();
                ok = _sender!.Accepting && _measureFailure is null;
            }
            if (_writer is not null && _pipe is not null)
            {
                // Rows are counted once: by the segment path when there is one.
                _writer.Write(results, batches, source, _pipe.Writer, () => ok &= _pipe.FlushIfFull(), _encoder is null ? _summary : null,
                    _encoder is null ? _categories : null);
                ok &= _pipe.Flush();
            }
            GC.KeepAlive(results);
            return ok;
        }
    }

    /// <summary>Ends the input and waits for every destination. Throws if one failed.</summary>
    public ReportStats Complete()
    {
        lock (_gate)
        {
            if (!_completed)
            {
                _completed = true;
                _encoder?.Finish();
                _pipe?.CompleteWriting();
                if (_local is not null) _summary!.Merge(_local);
            }
        }
        ReportStats? fbmdr = _reader?.GetAwaiter().GetResult();
        if (_sender is null)
        {
            return fbmdr!;
        }
        ReporterStats segments = _sender.Complete();
        var reporters = new List<Fbmdr.ReporterResult>(fbmdr?.Reporters ?? []) { new("fbmcp-c segments", segments) };
        if (_measures is not null)
        {
            // After the rows: a snapshot commit follows Complete, so every measure is stored before it.
            _measures.Flush();
            if (_measureFailure is not null) throw _measureFailure;
            reporters.Add(new("fbmcp-c measures", _measureSender!.Stats()));
        }
        ulong rows = segments.RowsWritten + (fbmdr?.RowsOut ?? 0);
        return new ReportStats(
            (ulong)_bytesIn + (fbmdr?.BytesIn ?? 0), (ulong)_sender.Rows, rows, fbmdr?.RowsRejected ?? 0,
            segments.Requests + (fbmdr?.Batches ?? 0), _clock.Elapsed, fbmdr?.PeakMemory ?? 0, reporters);
    }

    /// <summary>Asks every destination to stop. <see cref="Complete"/> then throws.</summary>
    public void Cancel()
    {
        _context?.Cancel();
        _sender?.Cancel();
        _measureSender?.Cancel();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (!_completed)
            {
                _completed = true;
                _context?.Cancel();
                _sender?.Cancel();
                _pipe?.CompleteWriting();
            }
        }
        try
        {
            _reader?.GetAwaiter().GetResult();
        }
        catch (FbmdrException)
        {
            // Already reported by Complete, or the run is being torn down.
        }
        _sender?.Dispose();
        _measureSender?.Dispose();
        _writer?.Dispose();
        _context?.Dispose();
        _pipe?.Dispose();
    }

    /// <summary>Feeds the summary from fbmp's batches: the day of each time, and the attribute values a group key names.</summary>
    private sealed class SummaryRows(SummaryAggregator summary)
    {
        private readonly (string Name, byte[] Key)[] _attrs = [.. summary.AttrKeys.Order(StringComparer.Ordinal)
            .Select(k => (k, System.Text.Encoding.UTF8.GetBytes(k)))];
        private readonly RowAttr[] _values = new RowAttr[summary.AttrKeys.Count];
        private long _day = long.MinValue;
        private string _date = "";

        public void Add(SummaryAggregator.LocalAccumulator local, in FbmpBatchView batch, int i, FileSource source)
        {
            bool hasTime = batch.HasTime(i);
            long ts = batch.TimestampNs(i);
            string? date = null;
            if (hasTime && summary.NeedsDay)
            {
                long day = SegmentEncoder.FloorDiv(ts, 86_400_000_000_000L);
                if (day != _day && NdjsonRecordWriter.ToDateTime(ts) is { } t)
                {
                    _day = day;
                    _date = t.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                }
                date = _date;
            }
            if (_attrs.Length > 0)
            {
                int begin = batch.AttrBegin(i), n = batch.AttrCount(i);
                for (int a = 0; a < _attrs.Length; a++)
                {
                    string value = "";
                    for (int k = 0; k < n; k++)
                    {
                        if (batch.AttrKey(begin + k).SequenceEqual(_attrs[a].Key))
                        {
                            value = System.Text.Encoding.UTF8.GetString(batch.AttrValue(begin + k));
                            break;
                        }
                    }
                    _values[a] = new RowAttr { Key = _attrs[a].Name, Value = value, FirstValue = value };
                }
            }
            local.Add(source, hasTime, ts, date, _values);
        }
    }

    /// <summary>Feeds the measures from fbmp's batches: the day of each time, dimension values and parsed measure values.</summary>
    private sealed class MeasureRows(MeasureAggregator measures)
    {
        private readonly byte[][] _dimKeys = [.. measures.Dimensions.Select(System.Text.Encoding.UTF8.GetBytes)];
        private readonly byte[][] _measureKeys = [.. measures.Measures.Select(System.Text.Encoding.UTF8.GetBytes)];
        private readonly string?[] _dims = new string?[measures.Dimensions.Count];
        private readonly MeasureAggregator.Cell[] _cells = new MeasureAggregator.Cell[measures.Measures.Count];
        private readonly double[] _numbers = new double[measures.Measures.Count];
        private long _day = long.MinValue;
        private string _date = "";

        public void Add(in FbmpBatchView batch, int i, FileSource source)
        {
            string date = "";
            if (batch.HasTime(i))
            {
                long ts = batch.TimestampNs(i);
                long day = SegmentEncoder.FloorDiv(ts, 86_400_000_000_000L);
                if (day != _day && NdjsonRecordWriter.ToDateTime(ts) is { } t)
                {
                    _day = day;
                    _date = t.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                }
                date = _date;
            }
            int begin = batch.AttrBegin(i), n = batch.AttrCount(i);
            for (int d = 0; d < _dimKeys.Length; d++)
            {
                _dims[d] = null;
                for (int k = 0; k < n; k++)
                {
                    if (batch.AttrKey(begin + k).SequenceEqual(_dimKeys[d]))
                    {
                        _dims[d] = System.Text.Encoding.UTF8.GetString(batch.AttrValue(begin + k));
                        break;
                    }
                }
            }
            for (int m = 0; m < _measureKeys.Length; m++)
            {
                _cells[m] = MeasureAggregator.Cell.Missing;
                for (int k = 0; k < n; k++)
                {
                    if (!batch.AttrKey(begin + k).SequenceEqual(_measureKeys[m])) continue;
                    ReadOnlySpan<byte> v = batch.AttrValue(begin + k);
                    if (v.Trim(" \t"u8).IsEmpty) break;
                    _cells[m] = SegmentEncoder.TryNumber(v, out double number) && double.IsFinite(number)
                        ? MeasureAggregator.Cell.Number : MeasureAggregator.Cell.Invalid;
                    _numbers[m] = number;
                    break;
                }
            }
            measures.Add(date, source.Terminal, _dims, _cells, _numbers);
        }
    }

    /// <summary>Feeds the categories from fbmp's batches: the day of each time, and the attribute values a category reads.</summary>
    private sealed class CategoryRows(CategoryAggregator categories)
    {
        private readonly (string Name, byte[] Key)[] _attrs = [.. categories.AttrNames
            .Select(k => (k, System.Text.Encoding.UTF8.GetBytes(k)))];
        private readonly RowAttr[] _values = new RowAttr[categories.AttrNames.Count];
        private long _day = long.MinValue;
        private string _date = "";

        public void Add(CategoryAggregator aggregator, string?[] derived, in FbmpBatchView batch, int i, FileSource source)
        {
            bool hasTime = batch.HasTime(i);
            long ts = batch.TimestampNs(i);
            string? date = null;
            if (hasTime)
            {
                long day = SegmentEncoder.FloorDiv(ts, 86_400_000_000_000L);
                if (day != _day && NdjsonRecordWriter.ToDateTime(ts) is { } t)
                {
                    _day = day;
                    _date = t.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                }
                date = _date;
            }
            int begin = batch.AttrBegin(i), n = batch.AttrCount(i);
            for (int a = 0; a < _attrs.Length; a++)
            {
                string value = "";
                for (int k = 0; k < n; k++)
                {
                    if (batch.AttrKey(begin + k).SequenceEqual(_attrs[a].Key))
                    {
                        value = System.Text.Encoding.UTF8.GetString(batch.AttrValue(begin + k));
                        break;
                    }
                }
                _values[a] = new RowAttr { Key = _attrs[a].Name, Value = value, FirstValue = value };
            }
            aggregator.Add(source, hasTime, ts, date, _values, derived);
        }
    }
}
