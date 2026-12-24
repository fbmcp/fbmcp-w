// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Fbmcp.Config.Model;
using Fbmcp.Pipeline.Segments;

namespace Fbmcp.Pipeline;

/// <summary>
/// Evaluates <c>derive[]</c> entries per row in config order.
/// Supports reading from parsed attributes, file/archive/path/sheet names (cached per <see cref="FileSource"/>),
/// lookup maps, regex rules, numeric range buckets, and safe arithmetic expressions.
/// </summary>
internal sealed class DeriveEngine
{
    private readonly Entry[] _entries;
    private readonly Lock _cacheGate = new();
    private FileSource? _cachedSource;
    private string?[] _sourceValues = [];

    public DeriveEngine(IReadOnlyList<DeriveConfig> entries, ParseConfig? parse = null)
    {
        bool decimalComma = parse?.DecimalComma() ?? false;
        var days = new DayReader(parse);
        _entries = new Entry[entries.Count];
        var names = new List<string>(entries.Count);
        var byName = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < entries.Count; i++)
        {
            _entries[i] = new Entry(entries[i], byName, decimalComma, days);
            names.Add(entries[i].Name);
            byName[entries[i].Name] = i;
        }
        Names = names;
    }

    public int Count => _entries.Length;
    public IReadOnlyList<string> Names { get; }

    /// <summary>Warnings about dates that <c>dateDiffDays</c> could not use. The values stay out: a date may be personal.</summary>
    public IEnumerable<string> Warnings => _entries.SelectMany((e, i) => e.DateWarnings(Names[i]));

    public void Evaluate(in RecordBatchView batch, int rowIndex, FileSource source, string?[] output)
    {
        string?[]? sourceVals = GetSourceValues(source);
        int begin = batch.AttrBegin(rowIndex), n = batch.AttrCount(rowIndex);

        for (int k = 0; k < _entries.Length; k++)
        {
            Entry e = _entries[k];
            output[k] = e.IsSourceOnly
                ? sourceVals![k]
                : e.EvaluateRow(in batch, begin, n, output, sourceVals?[k]);
        }
    }

    private string?[] GetSourceValues(FileSource source)
    {
        lock (_cacheGate)
        {
            if (ReferenceEquals(source, _cachedSource))
            {
                return _sourceValues;
            }
            var vals = new string?[_entries.Length];
            for (int k = 0; k < _entries.Length; k++)
            {
                if (_entries[k].HasSourceCapture)
                {
                    vals[k] = _entries[k].EvaluateSource(source);
                }
            }
            _cachedSource = source;
            _sourceValues = vals;
            return vals;
        }
    }

    private sealed class Entry
    {
        private enum SourceKind { Attr, File, Archive, Path, Sheet, Expr, DateDiffDays }

        private readonly bool _decimalComma;
        private readonly SourceKind _sourceKind;
        private readonly string? _sourceAttrName;
        private readonly byte[]? _sourceAttrBytes;
        private readonly int _sourceDerivedIndex = -1;
        private readonly DayReader _days;
        private readonly DateField? _dateFrom;
        private readonly DateField? _dateTo;
        private volatile bool _dateRows;
        private readonly Regex? _sourceRegex;
        private readonly Regex? _regex;
        private readonly Dictionary<string, string>? _map;
        private readonly (string Value, Regex Regex)[] _rules;
        private readonly (double? Min, double? Max, string Label)[] _buckets;
        private readonly DeriveExpression? _expr;
        private readonly (string Name, byte[] KeyBytes, int DerivedIdx)[] _exprRefs = [];
        private readonly string _fallback;
        private readonly int _maxLength;

        public Entry(DeriveConfig config, Dictionary<string, int> priorDerived, bool decimalComma, DayReader days)
        {
            _days = days;
            _decimalComma = decimalComma;
            _regex = config.Regex is { Length: > 0 } re ? Compile(re) : null;
            _map = config.Map is { Count: > 0 } ? new Dictionary<string, string>(config.Map, StringComparer.Ordinal) : null;
            _rules = config.Rules is { Count: > 0 }
                ? [.. config.Rules.Select(r => (r.Value, Compile(r.Regex)))]
                : [];
            _buckets = config.Buckets is { Count: > 0 }
                ? [.. config.Buckets.Select(b => (b.Min, b.Max, b.Label))]
                : [];
            _fallback = config.Fallback ?? "";
            _maxLength = config.MaxLength is > 0 and <= 512 ? config.MaxLength : 128;

            if (!string.IsNullOrEmpty(config.FromAttr))
            {
                _sourceKind = SourceKind.Attr;
                _sourceAttrName = config.FromAttr;
                if (!priorDerived.TryGetValue(config.FromAttr, out _sourceDerivedIndex))
                {
                    _sourceDerivedIndex = -1;
                    _sourceAttrBytes = Encoding.UTF8.GetBytes(config.FromAttr);
                }
            }
            else if (!string.IsNullOrEmpty(config.FromFile))
            {
                _sourceKind = SourceKind.File;
                _sourceRegex = Compile(config.FromFile);
            }
            else if (!string.IsNullOrEmpty(config.FromArchive))
            {
                _sourceKind = SourceKind.Archive;
                _sourceRegex = Compile(config.FromArchive);
            }
            else if (!string.IsNullOrEmpty(config.FromPath))
            {
                _sourceKind = SourceKind.Path;
                _sourceRegex = Compile(config.FromPath);
            }
            else if (!string.IsNullOrEmpty(config.FromSheet))
            {
                _sourceKind = SourceKind.Sheet;
                _sourceRegex = Compile(config.FromSheet);
            }
            else if (!string.IsNullOrEmpty(config.Expr))
            {
                _sourceKind = SourceKind.Expr;
                if (DeriveExpression.TryParse(config.Expr, out _expr, out _) && _expr is not null)
                {
                    _exprRefs = [.. _expr.ReferencedAttrs.Select(name =>
                        (name, Encoding.UTF8.GetBytes(name), priorDerived.TryGetValue(name, out int idx) ? idx : -1))];
                }
            }
            else if (config.DateDiffDays is not null)
            {
                _sourceKind = SourceKind.DateDiffDays;
                _dateFrom = new DateField(config.DateDiffDays.From, priorDerived);
                _dateTo = new DateField(config.DateDiffDays.To, priorDerived);
            }
        }

        public IEnumerable<string> DateWarnings(string name)
        {
            if (!_dateRows) yield break;
            foreach (DateField field in new[] { _dateFrom!, _dateTo! })
            {
                if (!field.Seen)
                    yield return $"derive.{name}: no row has the field '{field.Name}'. A csv column that is the row's time is also a field "
                                 + "only when parse.settings.columns names it twice, such as ts=Arrival,arrival_date=Arrival";
                if (field.Unreadable)
                    yield return $"derive.{name}: some values of '{field.Name}' cannot be read as a date, so those rows have no {name}. "
                                 + "Set parse.settings.date_order (dmy, mdy or ymd) when the day and the month could be swapped";
            }
        }

        public bool HasSourceCapture => _sourceKind is SourceKind.File or SourceKind.Archive or SourceKind.Path or SourceKind.Sheet;

        public bool IsSourceOnly => HasSourceCapture;

        public string? EvaluateSource(FileSource source)
        {
            string input = _sourceKind switch
            {
                SourceKind.File => Path.GetFileName(source.Path),
                SourceKind.Archive => Path.GetFileName(source.Archive),
                SourceKind.Path => source.Path,
                SourceKind.Sheet => source.Path,
                _ => "",
            };
            string value = _sourceRegex is null || input.Length == 0 ? "" : Capture(_sourceRegex, input);
            return PostProcess(value);
        }

        public string? EvaluateRow(in RecordBatchView batch, int begin, int attrCount, string?[] priorOutputs, string? cachedSource)
        {
            if (HasSourceCapture) return cachedSource;

            if (_sourceKind == SourceKind.DateDiffDays)
            {
                _dateRows = true;
                // Both are read, so that each can report what is wrong with it.
                bool hasFrom = _dateFrom!.TryRead(_days, in batch, begin, attrCount, priorOutputs, out DateOnly dFrom);
                bool hasTo = _dateTo!.TryRead(_days, in batch, begin, attrCount, priorOutputs, out DateOnly dTo);
                if (!hasFrom || !hasTo)
                {
                    return ApplyFallback("");
                }
                int days = dTo.DayNumber - dFrom.DayNumber;
                if (_buckets.Length > 0)
                {
                    return BucketLabel(days) ?? ApplyFallback("");
                }
                return FinalizeString(days.ToString(CultureInfo.InvariantCulture));
            }

            if (_sourceKind == SourceKind.Expr)
            {
                if (_expr is null) return PostProcess("");
                int m = _exprRefs.Length;
                Span<double> vals = m <= 16 ? stackalloc double[m] : new double[m];
                Span<bool> pres = m <= 16 ? stackalloc bool[m] : new bool[m];
                for (int r = 0; r < m; r++)
                {
                    ReadOnlySpan<byte> raw = ReadAttrBytes(in batch, begin, attrCount, priorOutputs, _exprRefs[r].KeyBytes, _exprRefs[r].DerivedIdx);
                    if (!raw.IsEmpty && SegmentEncoder.TryNumber(raw, _decimalComma, out double num) && double.IsFinite(num))
                    {
                        vals[r] = num;
                        pres[r] = true;
                    }
                }
                if (!_expr.TryEvaluate(vals, pres, out double res))
                {
                    return ApplyFallback("");
                }
                if (_buckets.Length > 0)
                {
                    return BucketLabel(res) ?? ApplyFallback("");
                }
                // Written as the files write numbers, so it is read back the same way.
                string text = res.ToString("G15", CultureInfo.InvariantCulture);
                return FinalizeString(_decimalComma ? text.Replace('.', ',') : text);
            }

            ReadOnlySpan<byte> attrBytes = _sourceDerivedIndex >= 0
                ? (priorOutputs[_sourceDerivedIndex] is { Length: > 0 } ds ? Encoding.UTF8.GetBytes(ds) : ReadOnlySpan<byte>.Empty)
                : FindBatchAttr(in batch, begin, attrCount, _sourceAttrBytes!);
            string value = attrBytes.IsEmpty ? "" : Encoding.UTF8.GetString(attrBytes);
            return PostProcess(value);
        }

        private string? PostProcess(string value)
        {
            if (_regex is not null && value.Length > 0)
                value = Capture(_regex, value);
            if (_map is not null && value.Length > 0)
                value = _map.TryGetValue(value, out string? mapped) ? mapped : "";
            if (_rules.Length > 0)
                value = MatchRule(value);
            if (_buckets.Length > 0 && value.Length > 0)
            {
                if (SegmentEncoder.TryNumber(Encoding.UTF8.GetBytes(value), _decimalComma, out double num))
                    value = BucketLabel(num) ?? "";
                else
                    value = "";
            }
            return ApplyFallback(value);
        }

        private string? ApplyFallback(string value)
        {
            if (value.Length == 0) value = _fallback;
            return value.Length == 0 ? null : FinalizeString(value);
        }

        private string FinalizeString(string value) =>
            value.Length > _maxLength ? value[.._maxLength] : value;

        private string MatchRule(string input)
        {
            if (input.Length == 0) return "";
            foreach ((string label, Regex regex) in _rules)
            {
                if (regex.IsMatch(input)) return label;
            }
            return "";
        }

        private string? BucketLabel(double v)
        {
            foreach ((double? min, double? max, string label) in _buckets)
            {
                if ((min is null || v >= min.Value) && (max is null || v < max.Value))
                    return label;
            }
            return null;
        }

        private static ReadOnlySpan<byte> ReadAttrBytes(
            in RecordBatchView batch, int begin, int attrCount, string?[] priorOutputs, byte[] keyBytes, int derivedIdx)
        {
            if (derivedIdx >= 0)
                return priorOutputs[derivedIdx] is { } s ? Encoding.UTF8.GetBytes(s) : ReadOnlySpan<byte>.Empty;
            return FindBatchAttr(in batch, begin, attrCount, keyBytes);
        }

        private static ReadOnlySpan<byte> FindBatchAttr(in RecordBatchView batch, int begin, int attrCount, byte[] keyBytes)
        {
            for (int k = 0; k < attrCount; k++)
            {
                if (batch.AttrKey(begin + k).SequenceEqual(keyBytes))
                    return batch.AttrValue(begin + k);
            }
            return ReadOnlySpan<byte>.Empty;
        }

        private static string Capture(Regex regex, string input)
        {
            Match m = regex.Match(input);
            if (!m.Success) return "";
            Group named = m.Groups["value"];
            if (named.Success) return named.Value;
            if (m.Groups.Count > 1) return m.Groups[1].Value;
            return m.Value;
        }

        private static Regex Compile(string pattern) =>
            new(pattern, RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// One date that <c>dateDiffDays</c> reads. It remembers what went wrong; the flags are only ever set, so rows may
    /// be read on several threads and more than once.
    /// </summary>
    private sealed class DateField(string name, Dictionary<string, int> priorDerived)
    {
        private readonly byte[] _key = Encoding.UTF8.GetBytes(name);
        private readonly int _derived = priorDerived.TryGetValue(name, out int i) ? i : -1;
        private volatile bool _seen;
        private volatile bool _unreadable;

        public string Name => name;
        public bool Seen => _seen || _derived >= 0;
        public bool Unreadable => _unreadable;

        public bool TryRead(DayReader days, in RecordBatchView batch, int begin, int attrCount, string?[] priorOutputs, out DateOnly day)
        {
            day = default;
            string? text = _derived >= 0 ? priorOutputs[_derived] : Find(in batch, begin, attrCount);
            if (string.IsNullOrWhiteSpace(text)) return false;
            if (days.TryRead(text, out day)) return true;
            _unreadable = true;
            return false;
        }

        private string? Find(in RecordBatchView batch, int begin, int attrCount)
        {
            for (int k = begin; k < begin + attrCount; k++)
            {
                if (!batch.AttrKey(k).SequenceEqual(_key)) continue;
                _seen = true;
                return Encoding.UTF8.GetString(batch.AttrValue(k));
            }
            return null;
        }
    }
}
