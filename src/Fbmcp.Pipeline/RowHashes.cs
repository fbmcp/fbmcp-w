// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.IO.Hashing;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Fbmcp.Pipeline;

/// <summary>
/// The two hashes of every detail row (docs/plan.md, 10.3): <c>row_hash</c>, an exact SHA-256 of the
/// event's details, and <c>row_simhash</c>, a 64-bit similarity fingerprint. The rules are fbmcp-c's
/// spec (its docs/plan.md, 1.3, version 1); fbmcp-c checks <c>row_hash</c> on every row it receives.
/// Both sides implement them on their own and test against the same vectors
/// (tests/Fbmcp.Pipeline.Tests/TestData/row-hash-vectors.json).
/// </summary>
internal static partial class RowHashes
{
    /// <summary>Raised whenever a rule changes, so old and new hashes are never compared.</summary>
    public const int Version = 1;

    private static readonly JsonWriterOptions Canonical = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// SHA-256 (lowercase hex) of the canonical JSON of
    /// <c>{attrs, date, file, inner, line, raw, terminal, time, ts}</c>: keys sorted by ordinal order at
    /// every level, no whitespace, relaxed escaping. <paramref name="attrsJson"/> is the attrs object as the
    /// bridge wrote it. The run columns and the archive name are left out on purpose.
    /// </summary>
    public static string RowHash(ReadOnlySpan<byte> attrsJson, string? date, string file, string inner, long line, string raw,
        string terminal, string? time, long? ts)
    {
        var buffer = new ArrayBufferWriter<byte>(256 + raw.Length * 2 + attrsJson.Length);
        using (var w = new Utf8JsonWriter(buffer, Canonical))
        using (JsonDocument attrs = JsonDocument.Parse(attrsJson.ToArray()))
        {
            // The keys below are already in ordinal order.
            w.WriteStartObject();
            w.WritePropertyName("attrs"u8);
            WriteSorted(w, attrs.RootElement);
            WriteNullable(w, "date"u8, date);
            w.WriteString("file"u8, file);
            w.WriteString("inner"u8, inner);
            w.WriteNumber("line"u8, line);
            w.WriteString("raw"u8, raw);
            w.WriteString("terminal"u8, terminal);
            WriteNullable(w, "time"u8, time);
            if (ts is { } t) w.WriteNumber("ts"u8, t);
            else w.WriteNull("ts"u8);
            w.WriteEndObject();
        }
        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }

    private static void WriteNullable(Utf8JsonWriter w, ReadOnlySpan<byte> name, string? value)
    {
        if (value is null) w.WriteNull(name);
        else w.WriteString(name, value);
    }

    private static void WriteSorted(Utf8JsonWriter w, JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                w.WriteStartObject();
                foreach (JsonProperty p in e.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    w.WritePropertyName(p.Name);
                    WriteSorted(w, p.Value);
                }
                w.WriteEndObject();
                break;
            case JsonValueKind.Array:
                w.WriteStartArray();
                foreach (JsonElement x in e.EnumerateArray())
                {
                    WriteSorted(w, x);
                }
                w.WriteEndArray();
                break;
            case JsonValueKind.String:
                w.WriteStringValue(e.GetString());
                break;
            default:
                e.WriteTo(w);
                break;
        }
    }

    /// <summary>
    /// SimHash of the event's features: masked words (weight 1) and word pairs (1) of the line, attributes
    /// (2), the terminal (2) and the file name (1), each hashed with XxHash64 (seed 0). Date and time are
    /// not features. 0 when there is none.
    /// </summary>
    public static long SimHash(ReadOnlySpan<byte> attrsJson, string file, string raw, string terminal)
    {
        long[] counters = new long[64];
        bool any = false;
        void Add(string feature, int weight)
        {
            any = true;
            ulong h = XxHash64.HashToUInt64(Encoding.UTF8.GetBytes(feature));
            for (int i = 0; i < 64; i++)
            {
                counters[i] += ((h >> i) & 1) == 1 ? weight : -weight;
            }
        }

        string? previous = null;
        foreach (Match m in Token().Matches(Mask(raw)))
        {
            Add("w:" + m.Value, 1);
            if (previous is not null)
            {
                Add("b:" + previous + " " + m.Value, 1);
            }
            previous = m.Value;
        }
        using (JsonDocument attrs = JsonDocument.Parse(attrsJson.ToArray()))
        {
            foreach (JsonProperty p in attrs.RootElement.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                IEnumerable<JsonElement> values = p.Value.ValueKind == JsonValueKind.Array ? p.Value.EnumerateArray() : [p.Value];
                foreach (JsonElement v in values)
                {
                    string text = v.ValueKind == JsonValueKind.String ? v.GetString()! : v.ValueKind == JsonValueKind.Null ? "" : v.GetRawText();
                    Add("a:" + p.Name + "=" + Mask(text), 2);
                }
            }
        }
        if (terminal.Length > 0)
        {
            Add("t:" + terminal.ToLowerInvariant(), 2);
        }
        int slash = Math.Max(file.LastIndexOf('/'), file.LastIndexOf('\\'));
        string name = slash < 0 ? file : file[(slash + 1)..];
        if (name.Length > 0)
        {
            Add("f:" + name.ToLowerInvariant(), 1);
        }
        if (!any)
        {
            return 0;
        }
        ulong result = 0;
        for (int i = 0; i < 64; i++)
        {
            if (counters[i] > 0)
            {
                result |= 1UL << i;
            }
        }
        return unchecked((long)result);
    }

    /// <summary>Replaces what changes between occurrences of one log statement with placeholders, then lowercases.</summary>
    internal static string Mask(string text)
    {
        string s = DateTimeRx().Replace(text, "<ts>");
        s = DateRx().Replace(s, "<ts>");
        s = TimeRx().Replace(s, "<ts>");
        s = GuidRx().Replace(s, "<guid>");
        s = IPv4Rx().Replace(s, "<ip>");
        s = IPv6Rx().Replace(s, "<ip>");
        s = HexRx().Replace(s, "<hex>");
        s = NumberRx().Replace(s, "<num>");
        return s.ToLowerInvariant();
    }

    [GeneratedRegex(@"[0-9]{4}-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}:[0-9]{2}(?:[.,][0-9]+)?(?:Z|[+-][0-9]{2}:?[0-9]{2})?", RegexOptions.CultureInvariant)]
    private static partial Regex DateTimeRx();

    [GeneratedRegex(@"[0-9]{4}[-/][0-9]{2}[-/][0-9]{2}", RegexOptions.CultureInvariant)]
    private static partial Regex DateRx();

    [GeneratedRegex(@"[0-9]{1,2}:[0-9]{2}:[0-9]{2}(?:[.,][0-9]+)?", RegexOptions.CultureInvariant)]
    private static partial Regex TimeRx();

    [GeneratedRegex(@"[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}", RegexOptions.CultureInvariant)]
    private static partial Regex GuidRx();

    [GeneratedRegex(@"(?<![0-9.])(?:[0-9]{1,3}\.){3}[0-9]{1,3}(?![0-9.])", RegexOptions.CultureInvariant)]
    private static partial Regex IPv4Rx();

    [GeneratedRegex(@"(?<![0-9A-Fa-f:])(?:[0-9A-Fa-f]{1,4}:){2,7}[0-9A-Fa-f]{1,4}(?![0-9A-Fa-f:])", RegexOptions.CultureInvariant)]
    private static partial Regex IPv6Rx();

    [GeneratedRegex(@"0[xX][0-9A-Fa-f]+|(?<![0-9A-Za-z])[0-9A-Fa-f]{8,}(?![0-9A-Za-z])", RegexOptions.CultureInvariant)]
    private static partial Regex HexRx();

    [GeneratedRegex(@"[0-9]+(?:\.[0-9]+)?", RegexOptions.CultureInvariant)]
    private static partial Regex NumberRx();

    [GeneratedRegex(@"<(?:ts|guid|ip|hex|num)>|[\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Token();
}
