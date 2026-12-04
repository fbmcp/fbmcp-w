// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Fbmcp.Config.Model;
using Fbmp;
using Fbmdr;

namespace Fbmcp.Pipeline;

/// <summary>
/// Counts workflow-defined categories (docs/features/categories.md) while the records stream to their
/// destinations. A category's value is a parsed attribute, or a regex on it; it is counted per UTC day.
/// Not thread-safe: the report sink calls it under its own lock.
/// </summary>
internal sealed class CategoryAggregator
{
    private const string Other = "other";

    private readonly Entry[] _entries;
    private readonly Dictionary<string, Group> _groups = new(StringComparer.Ordinal);

    public CategoryAggregator(IReadOnlyList<CategoryConfig> entries)
    {
        _entries = [.. entries.Select(e => new Entry(e))];
    }

    public int Count => _entries.Length;

    /// <summary>The category names, in config order; they are also the row attributes that hold the values.</summary>
    public IReadOnlyList<string> Names => [.. _entries.Select(e => e.Name)];

    /// <summary>The distinct attribute names the categories read, sorted; the order of the value array.</summary>
    public IReadOnlyList<string> AttrNames =>
        [.. _entries.Select(e => e.Attr).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    public bool NeedsDay => _entries.Length > 0;

    public LocalAccumulator CreateLocal() => new(this);

    public void Merge(LocalAccumulator local)
    {
        foreach ((string id, Group src) in local.Groups)
        {
            if (!_groups.TryGetValue(id, out Group? dst))
            {
                dst = new Group(src.Name, src.Value, src.Day);
                _groups[id] = dst;
            }
            dst.Matched += src.Matched;
            if (src.FirstTs is { } sf)
            {
                dst.FirstTs = dst.FirstTs is { } df ? Math.Min(df, sf) : sf;
            }
            if (src.LastTs is { } sl)
            {
                dst.LastTs = dst.LastTs is { } dl ? Math.Max(dl, sl) : sl;
            }
        }
        local.Clear();
    }

    /// <summary>
    /// Derives each category's value for a record, counts it, and fills <paramref name="derived"/> (one slot
    /// per category) so the caller can also store the values on the row. A null slot is a value not counted.
    /// </summary>
    public void Add(FileSource source, bool hasTime, long timestampNs, string? date,
        ReadOnlySpan<RowAttr> sortedAttrs, string?[] derived)
    {
        string day = hasTime ? date ?? "" : "";
        for (int i = 0; i < _entries.Length; i++)
        {
            Entry e = _entries[i];
            if (!e.Derive(sortedAttrs, out string value))
            {
                derived[i] = null;
                continue;
            }
            derived[i] = value;
            Group g = Get(e.Name, value, day);
            g.Matched++;
            if (hasTime)
            {
                g.FirstTs = g.FirstTs is { } f ? Math.Min(f, timestampNs) : timestampNs;
                g.LastTs = g.LastTs is { } l ? Math.Max(l, timestampNs) : timestampNs;
            }
        }
    }

    public IReadOnlyList<CategoryRow> Rows() =>
        [.. _groups.Values
            .OrderBy(g => g.Name, StringComparer.Ordinal)
            .ThenBy(g => g.Day, StringComparer.Ordinal)
            .ThenBy(g => g.Value, StringComparer.Ordinal)
            .Select(g => new CategoryRow
            {
                Name = g.Name,
                Value = g.Value,
                Day = g.Day,
                Matched = g.Matched,
                FirstTs = g.FirstTs,
                LastTs = g.LastTs,
            })];

    private Group Get(string name, string value, string day)
    {
        string id = string.Concat(name, "\u001f", value, "\u001f", day);
        if (!_groups.TryGetValue(id, out Group? g))
        {
            g = new Group(name, value, day);
            _groups[id] = g;
        }
        return g;
    }

    internal sealed class LocalAccumulator
    {
        private readonly CategoryAggregator _owner;
        private readonly string?[] _scratch;
        private readonly Dictionary<string, Group> _groups = new(StringComparer.Ordinal);

        public LocalAccumulator(CategoryAggregator owner)
        {
            _owner = owner;
            _scratch = new string?[owner._entries.Length];
        }

        internal Dictionary<string, Group> Groups => _groups;

        public void Add(FileSource source, bool hasTime, long timestampNs, string? date, ReadOnlySpan<RowAttr> sortedAttrs)
        {
            string day = hasTime ? date ?? "" : "";
            for (int i = 0; i < _owner._entries.Length; i++)
            {
                Entry e = _owner._entries[i];
                if (!e.Derive(sortedAttrs, out string value)) continue;
                string id = string.Concat(e.Name, "\u001f", value, "\u001f", day);
                if (!_groups.TryGetValue(id, out Group? g))
                {
                    g = new Group(e.Name, value, day);
                    _groups[id] = g;
                }
                g.Matched++;
                if (hasTime)
                {
                    g.FirstTs = g.FirstTs is { } f ? Math.Min(f, timestampNs) : timestampNs;
                    g.LastTs = g.LastTs is { } l ? Math.Max(l, timestampNs) : timestampNs;
                }
            }
        }

        public void Clear() => _groups.Clear();
    }

    internal sealed class Group(string name, string value, string day)
    {
        public string Name { get; } = name;
        public string Value { get; } = value;
        public string Day { get; } = day;
        public long Matched { get; set; }
        public long? FirstTs { get; set; }
        public long? LastTs { get; set; }
    }

    /// <summary>One configured category: how to derive its value and the values seen so far.</summary>
    private sealed class Entry
    {
        private readonly string _attrName;
        private readonly Regex? _regex;
        private readonly (string Value, Regex Regex)[] _rules;
        private readonly string _fallback;
        private readonly int _maxLength;
        private readonly int _maxValues;
        private readonly HashSet<string> _known = new(StringComparer.Ordinal);

        public Entry(CategoryConfig config)
        {
            Name = config.Name;
            _attrName = config.Attr;
            _regex = config.Regex is { Length: > 0 } pattern ? Compile(pattern) : null;
            _rules = [.. (config.Rules ?? []).Select(r => (r.Value, Compile(r.Regex)))];
            _fallback = config.Fallback ?? "";
            _maxLength = config.MaxLength is > 0 and <= 512 ? config.MaxLength : 128;
            _maxValues = config.MaxValues > 0 ? config.MaxValues : 64;
        }

        public string Name { get; }

        public string Attr => _attrName;

        public bool Derive(ReadOnlySpan<RowAttr> sortedAttrs, out string value)
        {
            string attr = FindFirstAttrValue(sortedAttrs, _attrName);
            value = _regex is null ? attr : Capture(_regex, attr);
            if (_rules.Length > 0) value = Label(value);
            if (value.Length == 0) value = _fallback;
            if (value.Length == 0) return false;
            if (value.Length > _maxLength) value = value[.._maxLength];
            if (!_known.Contains(value))
            {
                if (_known.Count >= _maxValues)
                {
                    value = Other;
                }
                else
                {
                    _known.Add(value);
                }
            }
            return true;
        }

        private static Regex Compile(string pattern) =>
            new(pattern, RegexOptions.Compiled, TimeSpan.FromSeconds(1));

        /// <summary>The value of the first rule that matches, or empty when there is nothing to match or none does.</summary>
        private string Label(string input)
        {
            if (input.Length == 0) return "";
            foreach ((string label, Regex regex) in _rules)
            {
                if (regex.IsMatch(input)) return label;
            }
            return "";
        }

        private static string Capture(Regex regex, string input)
        {
            System.Text.RegularExpressions.Match m = regex.Match(input);
            if (!m.Success) return "";
            System.Text.RegularExpressions.Group named = m.Groups["value"];
            if (named.Success) return named.Value;
            if (m.Groups.Count > 1) return m.Groups[1].Value;
            return m.Value;
        }

        private static string FindFirstAttrValue(ReadOnlySpan<RowAttr> sortedAttrs, string name)
        {
            int lo = 0, hi = sortedAttrs.Length - 1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                int cmp = string.CompareOrdinal(sortedAttrs[mid].Key, name);
                if (cmp == 0) return sortedAttrs[mid].FirstValue;
                if (cmp < 0) lo = mid + 1;
                else hi = mid - 1;
            }
            return "";
        }
    }
}

/// <summary>Writes the category rows to the categories' own fbmdr reporters.</summary>
internal static class CategoryReport
{
    public static ReportStats Write(string fbmdrConfig, RowContext row, IReadOnlyList<CategoryRow> rows, string? fbmdrLicensePath = null)
    {
        byte[] run = row.ToJson();
        var buffer = new ArrayBufferWriter<byte>();
        var options = new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        foreach (CategoryRow r in rows)
        {
            using (var w = new Utf8JsonWriter(buffer, options))
            {
                w.WriteStartObject();
                w.WritePropertyName("run"u8);
                w.WriteRawValue(run, skipInputValidation: true);
                w.WriteString("name"u8, r.Name);
                w.WriteString("value"u8, r.Value);
                w.WriteString("day"u8, r.Day);
                w.WriteNumber("matched"u8, r.Matched);
                if (r.FirstTs is { } f) w.WriteNumber("first_ts"u8, f);
                else w.WriteNull("first_ts"u8);
                if (r.LastTs is { } l) w.WriteNumber("last_ts"u8, l);
                else w.WriteNull("last_ts"u8);
                w.WriteEndObject();
            }
            buffer.Write("\n"u8);
        }
        using FbmdrContext context = FbmdrContexts.Create(fbmdrConfig, fbmdrLicensePath);
        return context.ReportBuffer(buffer.WrittenSpan);
    }
}
