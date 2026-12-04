// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;
using Fbmcp.Config.Native;
using Fbmp;
using Fbmdr;

namespace Fbmcp.Pipeline;

/// <summary>
/// Counts the reported records per group (docs/features/summaries.md) while they stream to fbmdr.
/// Not thread-safe: the report sink calls it under its own lock.
/// </summary>
internal sealed class SummaryAggregator
{
    private enum KeyKind : byte { Terminal, Archive, File, Day, Attr }

    private readonly IReadOnlyList<string> _keys;
    private readonly KeyKind[] _keyKinds;
    private readonly string[] _attrKeyNames;
    private readonly byte[][] _attrKeys;
    private readonly Dictionary<string, Group> _groups = new(StringComparer.Ordinal);

    public SummaryAggregator(IReadOnlyList<string> groupBy)
    {
        _keys = groupBy;
        _keyKinds = new KeyKind[groupBy.Count];
        _attrKeyNames = new string[groupBy.Count];
        _attrKeys = new byte[groupBy.Count][];
        for (int i = 0; i < groupBy.Count; i++)
        {
            string k = groupBy[i];
            switch (k)
            {
                case "terminal":
                    _keyKinds[i] = KeyKind.Terminal;
                    _attrKeyNames[i] = "";
                    _attrKeys[i] = [];
                    break;
                case "archive":
                    _keyKinds[i] = KeyKind.Archive;
                    _attrKeyNames[i] = "";
                    _attrKeys[i] = [];
                    break;
                case "file":
                    _keyKinds[i] = KeyKind.File;
                    _attrKeyNames[i] = "";
                    _attrKeys[i] = [];
                    break;
                case "day":
                    _keyKinds[i] = KeyKind.Day;
                    _attrKeyNames[i] = "";
                    _attrKeys[i] = [];
                    break;
                default:
                    _keyKinds[i] = KeyKind.Attr;
                    string name = k.StartsWith("attrs.", StringComparison.Ordinal) ? k["attrs.".Length..] : "";
                    _attrKeyNames[i] = name;
                    _attrKeys[i] = name.Length > 0 ? System.Text.Encoding.UTF8.GetBytes(name) : [];
                    break;
            }
        }
    }

    /// <summary>The attribute names the group keys use (<c>attrs.&lt;name&gt;</c>).</summary>
    public IReadOnlyList<string> AttrKeys => [.. _attrKeyNames.Where((n, i) => _keyKinds[i] == KeyKind.Attr && n.Length > 0).Distinct()];

    /// <summary>True when a group key is the day, so the day of each time is needed.</summary>
    public bool NeedsDay => _keyKinds.Contains(KeyKind.Day);

    /// <summary>Creates a per-chunk accumulator to be filled in parallel and merged via <see cref="Merge"/>.</summary>
    public LocalAccumulator CreateLocal() => new(this);

    /// <summary>Merges a chunk's counts into this aggregator and clears <paramref name="local"/> for reuse.</summary>
    public void Merge(LocalAccumulator local)
    {
        foreach ((string id, Group src) in local.Groups)
        {
            if (!_groups.TryGetValue(id, out Group? dst))
            {
                dst = new Group((string[])src.Values.Clone());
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
    /// True when every group key is known per archive or file, so groups without matches can be listed.
    /// <c>day</c> is only known from a matched record, so a group without matches gets an empty day.
    /// </summary>
    public bool CanSeed => _keys.All(k => k is "terminal" or "archive" or "file" or "day");

    public void Add(FbmpRecord r, FileSource source)
    {
        var values = new string[_keys.Count];
        for (int i = 0; i < _keys.Count; i++)
        {
            values[i] = _keyKinds[i] switch
            {
                KeyKind.Terminal => source.Terminal,
                KeyKind.Archive => source.Archive,
                KeyKind.File => source.Path,
                KeyKind.Day => r.HasTime && NdjsonRecordWriter.ToDateTime(r.TimestampNs) is { } t
                    ? t.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : "",
                _ => Attribute(r, _attrKeys[i]),
            };
        }
        Group g = Get(values);
        g.Matched++;
        if (r.HasTime)
        {
            g.FirstTs = g.FirstTs is { } f ? Math.Min(f, r.TimestampNs) : r.TimestampNs;
            g.LastTs = g.LastTs is { } l ? Math.Max(l, r.TimestampNs) : r.TimestampNs;
        }
    }

    /// <summary>Adds a record directly from already-decoded attributes and date (zero P/Invoke).</summary>
    public void Add(FileSource source, bool hasTime, long timestampNs, string? date, ReadOnlySpan<RowAttr> sortedAttrs)
    {
        var values = new string[_keys.Count];
        FillValues(values, source, date, sortedAttrs);
        Group g = Get(values);
        g.Matched++;
        if (hasTime)
        {
            g.FirstTs = g.FirstTs is { } f ? Math.Min(f, timestampNs) : timestampNs;
            g.LastTs = g.LastTs is { } l ? Math.Max(l, timestampNs) : timestampNs;
        }
    }

    private void FillValues(string[] values, FileSource source, string? date, ReadOnlySpan<RowAttr> sortedAttrs)
    {
        for (int i = 0; i < _keyKinds.Length; i++)
        {
            values[i] = _keyKinds[i] switch
            {
                KeyKind.Terminal => source.Terminal,
                KeyKind.Archive => source.Archive,
                KeyKind.File => source.Path,
                KeyKind.Day => date ?? "",
                _ => FindFirstAttrValue(sortedAttrs, _attrKeyNames[i]),
            };
        }
    }

    private static string FindFirstAttrValue(ReadOnlySpan<RowAttr> sortedAttrs, string key)
    {
        int lo = 0, hi = sortedAttrs.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            int cmp = string.CompareOrdinal(sortedAttrs[mid].Key, key);
            if (cmp == 0) return sortedAttrs[mid].FirstValue;
            if (cmp < 0) lo = mid + 1;
            else hi = mid - 1;
        }
        return "";
    }

    internal sealed class LocalAccumulator
    {
        private readonly SummaryAggregator _owner;
        private readonly string[] _scratch;
        private readonly Dictionary<string, Group> _groups = new(StringComparer.Ordinal);
        private Group? _lastGroup;

        public LocalAccumulator(SummaryAggregator owner)
        {
            _owner = owner;
            _scratch = new string[owner._keys.Count];
        }

        internal Dictionary<string, Group> Groups => _groups;

        public void Add(FileSource source, bool hasTime, long timestampNs, string? date, ReadOnlySpan<RowAttr> sortedAttrs)
        {
            _owner.FillValues(_scratch, source, date, sortedAttrs);
            Group? g = _lastGroup;
            if (g is not null)
            {
                bool same = true;
                for (int i = 0; i < _scratch.Length; i++)
                {
                    if (!string.Equals(g.Values[i], _scratch[i], StringComparison.Ordinal))
                    {
                        same = false;
                        break;
                    }
                }
                if (!same)
                {
                    g = null;
                }
            }
            if (g is null)
            {
                string id = _scratch.Length == 1 ? _scratch[0] : string.Join('\u001f', _scratch);
                if (!_groups.TryGetValue(id, out g))
                {
                    g = new Group((string[])_scratch.Clone());
                    _groups[id] = g;
                }
                _lastGroup = g;
            }
            g.Matched++;
            if (hasTime)
            {
                g.FirstTs = g.FirstTs is { } f ? Math.Min(f, timestampNs) : timestampNs;
                g.LastTs = g.LastTs is { } l ? Math.Max(l, timestampNs) : timestampNs;
            }
        }

        public void Clear()
        {
            _groups.Clear();
            _lastGroup = null;
        }
    }

    /// <summary>Adds a group with no matches yet, for an archive (and file) that was analyzed.</summary>
    public void Seed(string terminal, string archive, string file)
    {
        if (!CanSeed) return;
        Get(_keys.Select(k => k switch { "terminal" => terminal, "archive" => archive, "file" => file, _ => "" }).ToArray());
    }

    public IReadOnlyList<SummaryRow> Rows() =>
        [.. Listed()
            .OrderBy(g => string.Join('\u001f', g.Values), StringComparer.Ordinal)
            .Select(g => new SummaryRow
            {
                Group = _keys.Select((k, i) => (Column: ReportColumns.GroupColumn(k), Value: g.Values[i]))
                    .ToDictionary(x => x.Column, x => x.Value, StringComparer.Ordinal),
                Matched = g.Matched,
                FirstTs = g.FirstTs,
                LastTs = g.LastTs,
            })];

    /// <summary>
    /// The groups to report. With <c>day</c>, a seeded group (empty day, no matches) only says "checked,
    /// nothing found", so it is dropped when the same terminal, archive or file has a day with matches.
    /// </summary>
    private IEnumerable<Group> Listed()
    {
        int day = -1;
        for (int i = 0; i < _keys.Count; i++)
        {
            if (_keys[i] == "day") day = i;
        }
        if (day < 0) return _groups.Values;

        string WithoutDay(Group g) => string.Join('\u001f', g.Values.Where((_, i) => i != day));
        var matched = _groups.Values.Where(g => g.Matched > 0).Select(WithoutDay).ToHashSet(StringComparer.Ordinal);
        return _groups.Values.Where(g => g.Matched > 0 || !matched.Contains(WithoutDay(g)));
    }

    private Group Get(string[] values)
    {
        string id = string.Join('\u001f', values);
        if (!_groups.TryGetValue(id, out Group? g))
        {
            g = new Group(values);
            _groups[id] = g;
        }
        return g;
    }

    /// <summary>The attribute's first value, as the bridge writes it by default.</summary>
    private static string Attribute(FbmpRecord r, byte[] key)
    {
        int n = r.AttributeCount;
        for (int a = 0; a < n; a++)
        {
            FbmpKeyValue attr = r.GetAttribute(a);
            if (attr.Key.SequenceEqual(key))
            {
                return System.Text.Encoding.UTF8.GetString(attr.Value);
            }
        }
        return "";
    }

    internal sealed class Group(string[] values)
    {
        public string[] Values { get; } = values;
        public long Matched { get; set; }
        public long? FirstTs { get; set; }
        public long? LastTs { get; set; }
    }
}

/// <summary>Writes the summary rows to the summary's own fbmdr reporters.</summary>
internal static class SummaryReport
{
    public static ReportStats Write(string fbmdrConfig, RowContext row, IReadOnlyList<SummaryRow> rows, string? fbmdrLicensePath = null)
    {
        byte[] run = row.ToJson();
        var buffer = new ArrayBufferWriter<byte>();
        var options = new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        foreach (SummaryRow r in rows)
        {
            using (var w = new Utf8JsonWriter(buffer, options))
            {
                w.WriteStartObject();
                w.WritePropertyName("run"u8);
                w.WriteRawValue(run, skipInputValidation: true);
                w.WriteStartObject("group"u8);
                int i = 0;
                foreach (string value in r.Group.Values)
                {
                    w.WriteString($"g{i++}", value);
                }
                w.WriteEndObject();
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
