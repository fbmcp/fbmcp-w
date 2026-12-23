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

    public DeriveEngine(IReadOnlyList<DeriveConfig> entries, bool decimalComma = false)
    {
        _entries = new Entry[entries.Count];
        var names = new List<string>(entries.Count);
        var byName = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < entries.Count; i++)
        {
            _entries[i] = new Entry(entries[i], i, byName, decimalComma);
            names.Add(entries[i].Name);
            byName[entries[i].Name] = i;
        }
        Names = names;
    }

    public int Count => _entries.Length;
    public IReadOnlyList<string> Names { get; }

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

        private readonly int _index;
        private readonly bool _decimalComma;
        private readonly SourceKind _sourceKind;
        private readonly string? _sourceAttrName;
        private readonly byte[]? _sourceAttrBytes;
        private readonly int _sourceDerivedIndex = -1;
        private readonly byte[]? _dateFromBytes;
        private readonly int _dateFromDerivedIndex = -1;
        private readonly byte[]? _dateToBytes;
        private readonly int _dateToDerivedIndex = -1;
        private readonly Regex? _sourceRegex;
        private readonly Regex? _regex;
        private readonly Dictionary<string, string>? _map;
        private readonly (string Value, Regex Regex)[] _rules;
        private readonly (double? Min, double? Max, string Label)[] _buckets;
        private readonly DeriveExpression? _expr;
        private readonly (string Name, byte[] KeyBytes, int DerivedIdx)[] _exprRefs = [];
        private readonly string _fallback;
        private readonly int _maxLength;

        public Entry(DeriveConfig config, int index, Dictionary<string, int> priorDerived, bool decimalComma)
        {
            _decimalComma = decimalComma;
            _index = index;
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
                if (!priorDerived.TryGetValue(config.DateDiffDays.From, out _dateFromDerivedIndex))
                {
                    _dateFromDerivedIndex = -1;
                    _dateFromBytes = Encoding.UTF8.GetBytes(config.DateDiffDays.From);
                }
                if (!priorDerived.TryGetValue(config.DateDiffDays.To, out _dateToDerivedIndex))
                {
                    _dateToDerivedIndex = -1;
                    _dateToBytes = Encoding.UTF8.GetBytes(config.DateDiffDays.To);
                }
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
                ReadOnlySpan<byte> fromRaw = ReadAttrBytes(in batch, begin, attrCount, priorOutputs, _dateFromBytes ?? [], _dateFromDerivedIndex);
                ReadOnlySpan<byte> toRaw = ReadAttrBytes(in batch, begin, attrCount, priorOutputs, _dateToBytes ?? [], _dateToDerivedIndex);
                if (!TryParseDay(fromRaw, out DateOnly dFrom) || !TryParseDay(toRaw, out DateOnly dTo))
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

        private static bool TryParseDay(ReadOnlySpan<byte> utf8, out DateOnly day)
        {
            day = default;
            if (utf8.IsEmpty) return false;
            string s = Encoding.UTF8.GetString(utf8).Trim();
            if (s.Length >= 10 && DateOnly.TryParseExact(s[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day))
                return true;
            if (DateOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out day))
                return true;
            if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset dto))
            {
                day = DateOnly.FromDateTime(dto.UtcDateTime);
                return true;
            }
            return false;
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
}
