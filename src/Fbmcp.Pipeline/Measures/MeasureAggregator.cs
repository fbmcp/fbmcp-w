// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Config.Model;

namespace Fbmcp.Pipeline.Measures;

/// <summary>One measure of one group: what fbmcp-c stores in <c>run_measures</c> (docs/features/measures.md).</summary>
/// <param name="Day">The UTC day ("yyyy-MM-dd"), or "" for rows without a time.</param>
/// <param name="Dimension">The dimension, <see cref="MeasureAggregator.Source"/>, or "" for every row.</param>
/// <param name="Value">The dimension's value; "" for every row, or when a row has no value.</param>
/// <param name="Measure">The measure, or "" for the row count.</param>
/// <param name="N">How many numbers were added (the row count for measure "").</param>
/// <param name="Invalid">How many rows had a value that is not a number.</param>
public sealed record MeasureRow(
    string Day, string Dimension, string Value, string Measure, long N, long Invalid, double Sum, double? Min, double? Max,
    ValueSketch? Sketch);

/// <summary>
/// Adds up a dataset's measures per UTC day and per value of each dimension, one dimension at a time, plus a group of
/// every row (docs/features/measures.md). Every value is kept: nothing is capped or folded into "other". Memory stays
/// bounded because the groups are handed to <see cref="OnFlush"/> whenever their estimated size passes
/// <see cref="FlushBytes"/>; fbmcp-c merges groups it sees more than once. The size is estimated, not measured: a fixed
/// cost per group and per measure, plus one per value or bucket a sketch holds, so groups with many different numbers
/// are sent sooner than groups with few.
/// </summary>
public sealed class MeasureAggregator
{
    /// <summary>The dimension of each row's source (its terminal).</summary>
    public const string Source = "@source";

    /// <summary>Dimension values are cut to fbmcp-c's column width; two values that differ only after it are merged.</summary>
    public const int MaxValue = 512;

    /// <summary>A dimension with more distinct values than this, and almost one per row, gets a warning.</summary>
    public const int UniqueWarning = 1000;

    private const int UniqueSample = 100_000;

    /// <summary>Estimated bytes of a group: its key, dictionary entry, object and measure array, plus its value.</summary>
    internal const int GroupBytes = 160;

    /// <summary>Estimated bytes of one measure of a group, with its empty sketch.</summary>
    internal const int StatBytes = 300;

    /// <summary>Estimated bytes of one value or bucket in a sketch (a sorted dictionary node).</summary>
    internal const int EntryBytes = 56;

    private readonly string[] _measures;
    private readonly string[] _dimensions;
    private readonly Dictionary<(string Day, int Dim, string Value), Group> _groups = [];
    private readonly HashSet<int>[] _distinct;
    private readonly long[] _sampled;
    private long _rows;
    private long _bytes;

    /// <param name="measures">The attributes whose values are numbers to add up.</param>
    /// <param name="dimensions">The attributes to group by; <see cref="Source"/> is added after them.</param>
    public MeasureAggregator(IReadOnlyList<string> measures, IReadOnlyList<string> dimensions)
    {
        _measures = [.. measures];
        _dimensions = [.. dimensions, Source];
        _distinct = [.. _dimensions.Select(_ => new HashSet<int>())];
        _sampled = new long[_dimensions.Length];
    }

    /// <summary>The measures and dimensions of a dataset that fbmcp-c sees (report + derived + category attributes); null when it has none.</summary>
    public static MeasureAggregator? For(DatasetConfig? dataset, IReadOnlyList<string> attributes)
    {
        if (dataset is null) return null;
        var inReport = new HashSet<string>(attributes, StringComparer.Ordinal);
        string[] Of(FieldRole role) => [.. dataset.Fields.Where(f => f.Value.Role == role && inReport.Contains(f.Key)).Select(f => f.Key).Order(StringComparer.Ordinal)];
        string[] measures = Of(FieldRole.Measure), dimensions = Of(FieldRole.Dimension);
        // The subject is added up too, so the portal can rank subjects (students by their average grade). It may be an
        // id, one value per few rows: that is expected, so it gets no "looks unique" warning.
        string? subject = dataset.Subject?.Field is { Length: > 0 } f && inReport.Contains(f)
            && dataset.Fields.GetValueOrDefault(f)?.Role != FieldRole.Personal ? f : null;
        if (subject is not null && !dimensions.Contains(subject, StringComparer.Ordinal))
            dimensions = [.. dimensions.Append(subject).Order(StringComparer.Ordinal)];
        return measures.Length == 0 && dimensions.Length == 0 ? null : new MeasureAggregator(measures, dimensions) { Subject = subject };
    }

    /// <summary>The subject field, when it is one of the dimensions: never reported as looking unique.</summary>
    public string? Subject { get; init; }

    /// <summary>The estimated memory the groups may use before they are flushed (default 64 MB).</summary>
    public long FlushBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>The estimated memory the groups use now.</summary>
    public long HeldBytes => _bytes;

    /// <summary>Receives the rows of every flush, then of <see cref="Complete"/>.</summary>
    public Action<IReadOnlyList<MeasureRow>>? OnFlush { get; set; }

    public IReadOnlyList<string> Measures => _measures;

    /// <summary>The dimension attributes, without <see cref="Source"/>.</summary>
    public IReadOnlyList<string> Dimensions => _dimensions[..^1];

    public long Rows => _rows;

    /// <summary>The state of one measure value in a row.</summary>
    public enum Cell : byte { Missing, Number, Invalid }

    /// <summary>
    /// Adds a row. <paramref name="dimensions"/> holds one value per <see cref="Dimensions"/> (null or "" when missing);
    /// <paramref name="cells"/> and <paramref name="numbers"/> one entry per <see cref="Measures"/>.
    /// </summary>
    public void Add(string day, string source, ReadOnlySpan<string?> dimensions, ReadOnlySpan<Cell> cells, ReadOnlySpan<double> numbers)
    {
        _rows++;
        AddTo(GroupOf((day, -1, "")), cells, numbers);
        for (int d = 0; d < _dimensions.Length; d++)
        {
            string value = d < _dimensions.Length - 1 ? dimensions[d] ?? "" : source;
            if (value.Length > MaxValue) value = value[..MaxValue];
            AddTo(GroupOf((day, d, value)), cells, numbers);
            if (_distinct[d].Count < UniqueSample)
            {
                _sampled[d]++;
                _distinct[d].Add(StringComparer.Ordinal.GetHashCode(value));
            }
        }
        if (_bytes > FlushBytes) Flush();
    }

    private Group GroupOf((string, int, string) key)
    {
        if (!_groups.TryGetValue(key, out Group? g))
        {
            g = new Group(_measures.Length);
            _groups[key] = g;
            _bytes += GroupBytes + 2L * key.Item3.Length;
        }
        return g;
    }

    private void AddTo(Group g, ReadOnlySpan<Cell> cells, ReadOnlySpan<double> numbers)
    {
        g.Rows++;
        for (int m = 0; m < g.Stats.Length; m++)
        {
            if (cells[m] == Cell.Missing) continue;
            if (g.Stats[m] is not { } s)
            {
                s = g.Stats[m] = new Stat();
                _bytes += StatBytes;
            }
            if (cells[m] == Cell.Invalid)
            {
                s.Invalid++;
                continue;
            }
            double v = numbers[m];
            if (s.N == 0)
            {
                s.Min = v;
                s.Max = v;
            }
            else
            {
                s.Min = Math.Min(s.Min, v);
                s.Max = Math.Max(s.Max, v);
            }
            s.N++;
            s.Sum += v;
            int entries = s.Sketch.Entries;
            s.Sketch.Add(v);
            _bytes += (long)(s.Sketch.Entries - entries) * EntryBytes;
        }
    }

    /// <summary>Hands the groups held so far to <see cref="OnFlush"/> and forgets them.</summary>
    public void Flush()
    {
        if (_groups.Count == 0) return;
        List<MeasureRow> rows = Drain();
        OnFlush?.Invoke(rows);
    }

    /// <summary>The groups held so far, then forgotten.</summary>
    public List<MeasureRow> Drain()
    {
        var rows = new List<MeasureRow>(_groups.Count * (1 + _measures.Length));
        foreach (((string day, int dim, string value), Group g) in _groups
                     .OrderBy(k => k.Key.Day, StringComparer.Ordinal).ThenBy(k => k.Key.Dim).ThenBy(k => k.Key.Value, StringComparer.Ordinal))
        {
            string dimension = dim < 0 ? "" : _dimensions[dim];
            rows.Add(new MeasureRow(day, dimension, value, "", g.Rows, 0, 0, null, null, null));
            for (int m = 0; m < _measures.Length; m++)
            {
                if (g.Stats[m] is not { } s) continue;
                rows.Add(new MeasureRow(day, dimension, value, _measures[m], s.N, s.Invalid, s.Sum,
                    s.N > 0 ? s.Min : null, s.N > 0 ? s.Max : null, s.N > 0 ? s.Sketch : null));
            }
        }
        _groups.Clear();
        _bytes = 0;
        return rows;
    }

    /// <summary>
    /// Dimensions that look like one value per row (an id): more than <see cref="UniqueWarning"/> distinct values and
    /// more than 90% of the rows, judged on up to 100,000 distinct values. They are still sent in full.
    /// </summary>
    public IReadOnlyList<string> UniqueDimensions() =>
        [.. Enumerable.Range(0, _dimensions.Length)
            .Where(d => _dimensions[d] != Subject && _distinct[d].Count > UniqueWarning && _distinct[d].Count > 0.9 * _sampled[d])
            .Select(d => _dimensions[d])];

    private sealed class Group(int measures)
    {
        public long Rows;
        public readonly Stat?[] Stats = new Stat?[measures];
    }

    private sealed class Stat
    {
        public long N, Invalid;
        public double Sum, Min, Max;
        public readonly ValueSketch Sketch = new();
    }
}
