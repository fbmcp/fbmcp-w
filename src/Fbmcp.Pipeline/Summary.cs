// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;
using Fbmcp.Config.Native;
using Fbmcp.Native.Fbmp;
using Fbmdr;

namespace Fbmcp.Pipeline;

/// <summary>
/// Counts the reported records per group (docs/plan.md, 10.4) while they stream to fbmdr.
/// Not thread-safe: the report sink calls it under its own lock.
/// </summary>
internal sealed class SummaryAggregator
{
    private readonly IReadOnlyList<string> _keys;
    private readonly byte[][] _attrKeys;
    private readonly Dictionary<string, Group> _groups = new(StringComparer.Ordinal);

    public SummaryAggregator(IReadOnlyList<string> groupBy)
    {
        _keys = groupBy;
        _attrKeys = groupBy.Select(k => k.StartsWith("attrs.", StringComparison.Ordinal)
            ? System.Text.Encoding.UTF8.GetBytes(k["attrs.".Length..]) : []).ToArray();
    }

    /// <summary>True when every group key is known per archive or file, so groups without matches can be listed.</summary>
    public bool CanSeed => _keys.All(k => k is "terminal" or "archive" or "file");

    public void Add(FbmpRecord r, FileSource source)
    {
        var values = new string[_keys.Count];
        for (int i = 0; i < _keys.Count; i++)
        {
            values[i] = _keys[i] switch
            {
                "terminal" => source.Terminal,
                "archive" => source.Archive,
                "file" => source.Path,
                "day" => r.HasTime && NdjsonRecordWriter.ToDateTime(r.TimestampNs) is { } t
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

    /// <summary>Adds a group with no matches yet, for an archive (and file) that was analyzed.</summary>
    public void Seed(string terminal, string archive, string file)
    {
        if (!CanSeed) return;
        Get(_keys.Select(k => k switch { "terminal" => terminal, "archive" => archive, _ => file }).ToArray());
    }

    public IReadOnlyList<SummaryRow> Rows() =>
        [.. _groups.Values
            .OrderBy(g => string.Join('\u001f', g.Values), StringComparer.Ordinal)
            .Select(g => new SummaryRow
            {
                Group = _keys.Select((k, i) => (Column: ReportColumns.GroupColumn(k), Value: g.Values[i]))
                    .ToDictionary(x => x.Column, x => x.Value, StringComparer.Ordinal),
                Matched = g.Matched,
                FirstTs = g.FirstTs,
                LastTs = g.LastTs,
            })];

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

    private sealed class Group(string[] values)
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
    public static ReportStats Write(string fbmdrConfig, RowContext row, IReadOnlyList<SummaryRow> rows)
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
        using FbmdrContext context = FbmdrContext.FromConfig(fbmdrConfig);
        return context.ReportBuffer(buffer.WrittenSpan);
    }
}
