// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using Fbmcp.Config.Model;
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
    private readonly DeriveEngine? _derive;
    private readonly string?[]? _derivedValues;
    private readonly string?[]? _extraValues;
    private readonly string[] _extraNames = [];
    private readonly RuleCollector? _rules;
    private readonly Sandbox.ExplainCollector? _explain;
    private readonly MeasureAggregator? _measures;
    private readonly MeasureRows? _measureRows;
    private readonly MeasureSender? _measureSender;
    private SegmentReportException? _measureFailure;
    private readonly DecimalHints? _hints;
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
        MeasureAggregator? measures = null, DeriveEngine? derive = null, bool decimalComma = false)
    {
        _explain = explain;
        if (attributes is { Count: > 0 }) _hints = new DecimalHints(attributes, decimalComma);
        _summary = summary;
        _rules = rules;
        _categories = categories;
        _derive = derive;
        if (derive is { Count: > 0 })
        {
            _derivedValues = new string?[derive.Count];
        }
        if (categories is { Count: > 0 })
        {
            _categoryRows = new CategoryRows(categories);
            _categoryValues = new string?[categories.Count];
        }
        IReadOnlyList<string> derivedNames = derive is { Count: > 0 } ? derive.Names : [];
        IReadOnlyList<string> categoryNames = categories is { Count: > 0 } ? categories.Names : [];
        if (derivedNames.Count > 0 || categoryNames.Count > 0)
        {
            _extraNames = [.. derivedNames, .. categoryNames];
            _extraValues = new string?[_extraNames.Length];
        }
        if (segments is not null)
        {
            IReadOnlyList<string> attrs = attributes ?? [];
            _encoder = new SegmentEncoder([.. attrs, .. _extraNames], bridge.DuplicateAttributes, decimalComma);
            _sender = new SegmentSender(segments, row ?? new RowContext());
            _encoder.OnSegment = _sender.Add;
            if (measures is not null)
            {
                _measures = measures;
                _measureRows = new MeasureRows(measures, _extraNames, decimalComma);
                _measureSender = new MeasureSender(SegmentRoute.Measures(segments), row ?? new RowContext());
                measures.OnFlush = SendMeasures;
            }
            if (summary is not null)
            {
                _local = summary.CreateLocal();
                _summaryRows = new SummaryRows(summary, _extraNames);
            }
        }
        if (fbmdrConfig is null)
        {
            return;
        }
        _pipe = new ChunkPipe();
        _context = FbmdrContexts.Create(fbmdrConfig, fbmdrLicensePath);
        _writer = new NdjsonRecordWriter(bridge, row, derive);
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

    /// <summary>Warnings about values written with the other decimal mark.</summary>
    public IEnumerable<string> DecimalWarnings => _hints?.Warnings() ?? [];

    /// <summary>Warnings about dates that <c>derive</c> could not use.</summary>
    public IEnumerable<string> DeriveWarnings => _derive?.Warnings ?? [];

    /// <summary>
    /// Writes the columnar batches of one file. <paramref name="owner"/> owns the native memory the batches
    /// point into and is kept alive until the write ends. Returns false if a destination stopped.
    /// </summary>
    public bool Write(IDisposable owner, IReadOnlyList<RecordBatchView> batches, FileSource source)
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
            if (_hints is not null)
            {
                for (int b = 0; b < batches.Count; b++)
                {
                    RecordBatchView hinted = batches[b];
                    _hints.Add(in hinted);
                }
            }
            if (_encoder is not null)
            {
                for (int b = 0; b < batches.Count; b++)
                {
                    RecordBatchView batch = batches[b];
                    int n = batch.Count;
                    bool tagged = batch.HasTags;
                    for (int i = 0; i < n; i++)
                    {
                        if (tagged && (batch.TagMask(i) & 1) == 0)
                        {
                            continue; // A rule step line only.
                        }
                        if (_derive is not null)
                        {
                            _derive.Evaluate(in batch, i, source, _derivedValues!);
                        }
                        if (_categoryRows is not null)
                        {
                            _categoryRows.Add(_categories!, _categoryValues!, in batch, i, source);
                        }
                        if (_extraValues is not null)
                        {
                            int off = 0;
                            if (_derivedValues is not null)
                            {
                                _derivedValues.AsSpan().CopyTo(_extraValues);
                                off = _derivedValues.Length;
                            }
                            if (_categoryValues is not null)
                            {
                                _categoryValues.AsSpan().CopyTo(_extraValues.AsSpan(off));
                            }
                        }
                        _encoder.Add(in batch, i, source, _extraValues);
                        _bytesIn += batch.Raw(i).Length;
                        _summaryRows?.Add(_local!, in batch, i, source, _extraValues);
                        _measureRows?.Add(in batch, i, source, _extraValues);
                    }
                }
                // A segment never spans two files.
                _encoder.Finish();
                ok = _sender!.Accepting && _measureFailure is null;
            }
            if (_writer is not null && _pipe is not null)
            {
                // Rows are counted once: by the segment path when there is one.
                _writer.Write(owner, batches, source, _pipe.Writer, () => ok &= _pipe.FlushIfFull(), _encoder is null ? _summary : null,
                    _encoder is null ? _categories : null);
                ok &= _pipe.Flush();
            }
            GC.KeepAlive(owner);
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
            // After the rows, so every measure is stored before the run's result.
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
    private sealed class SummaryRows
    {
        private readonly SummaryAggregator _summary;
        private readonly (string Name, byte[] Key, int ExtraIndex)[] _attrs;
        private readonly RowAttr[] _values;
        private long _day = long.MinValue;
        private string _date = "";

        public SummaryRows(SummaryAggregator summary, string[] extraNames)
        {
            _summary = summary;
            _attrs = [.. summary.AttrKeys.Order(StringComparer.Ordinal)
                .Select(k => (k, System.Text.Encoding.UTF8.GetBytes(k), Array.IndexOf(extraNames, k)))];
            _values = new RowAttr[_attrs.Length];
        }

        public void Add(SummaryAggregator.LocalAccumulator local, in RecordBatchView batch, int i, FileSource source, ReadOnlySpan<string?> extraValues = default)
        {
            bool hasTime = batch.HasTime(i);
            long ts = batch.TimestampNs(i);
            string? date = null;
            if (hasTime && _summary.NeedsDay)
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
                    int extraIdx = _attrs[a].ExtraIndex;
                    if (extraIdx >= 0 && extraIdx < extraValues.Length)
                    {
                        value = extraValues[extraIdx] ?? "";
                    }
                    else
                    {
                        for (int k = 0; k < n; k++)
                        {
                            if (batch.AttrKey(begin + k).SequenceEqual(_attrs[a].Key))
                            {
                                value = System.Text.Encoding.UTF8.GetString(batch.AttrValue(begin + k));
                                break;
                            }
                        }
                    }
                    _values[a] = new RowAttr { Key = _attrs[a].Name, Value = value, FirstValue = value };
                }
            }
            local.Add(source, hasTime, ts, date, _values);
        }
    }

    /// <summary>Feeds the measures from fbmp's batches: the day of each time, dimension values and parsed measure values.</summary>
    private sealed class MeasureRows
    {
        private readonly MeasureAggregator _measures;
        private readonly byte[][] _dimKeys;
        private readonly int[] _dimExtra;
        private readonly byte[][] _measureKeys;
        private readonly bool _decimalComma;
        private readonly int[] _measureExtra;
        private readonly string?[] _dims;
        private readonly MeasureAggregator.Cell[] _cells;
        private readonly double[] _numbers;
        private long _day = long.MinValue;
        private string _date = "";

        public MeasureRows(MeasureAggregator measures, string[] extraNames, bool decimalComma)
        {
            _decimalComma = decimalComma;
            _measures = measures;
            _dimKeys = [.. measures.Dimensions.Select(System.Text.Encoding.UTF8.GetBytes)];
            _dimExtra = [.. measures.Dimensions.Select(d => Array.IndexOf(extraNames, d))];
            _measureKeys = [.. measures.Measures.Select(System.Text.Encoding.UTF8.GetBytes)];
            _measureExtra = [.. measures.Measures.Select(m => Array.IndexOf(extraNames, m))];
            _dims = new string?[measures.Dimensions.Count];
            _cells = new MeasureAggregator.Cell[measures.Measures.Count];
            _numbers = new double[measures.Measures.Count];
        }

        public void Add(in RecordBatchView batch, int i, FileSource source, ReadOnlySpan<string?> extraValues = default)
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
                int extraIdx = _dimExtra[d];
                if (extraIdx >= 0 && extraIdx < extraValues.Length)
                {
                    _dims[d] = extraValues[extraIdx];
                    continue;
                }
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
                int extraIdx = _measureExtra[m];
                if (extraIdx >= 0 && extraIdx < extraValues.Length)
                {
                    string? extraVal = extraValues[extraIdx];
                    if (extraVal is { Length: > 0 } && !string.IsNullOrWhiteSpace(extraVal))
                    {
                        _cells[m] = SegmentEncoder.TryNumber(System.Text.Encoding.UTF8.GetBytes(extraVal), _decimalComma, out double number)
                            && double.IsFinite(number)
                            ? MeasureAggregator.Cell.Number : MeasureAggregator.Cell.Invalid;
                        _numbers[m] = number;
                    }
                    continue;
                }
                for (int k = 0; k < n; k++)
                {
                    if (!batch.AttrKey(begin + k).SequenceEqual(_measureKeys[m])) continue;
                    ReadOnlySpan<byte> v = batch.AttrValue(begin + k);
                    if (v.Trim(" \t"u8).IsEmpty) break;
                    _cells[m] = SegmentEncoder.TryNumber(v, _decimalComma, out double number) && double.IsFinite(number)
                        ? MeasureAggregator.Cell.Number : MeasureAggregator.Cell.Invalid;
                    _numbers[m] = number;
                    break;
                }
            }
            _measures.Add(date, source.Terminal, _dims, _cells, _numbers);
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

        public void Add(CategoryAggregator aggregator, string?[] derived, in RecordBatchView batch, int i, FileSource source)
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
