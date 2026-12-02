// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Globalization;
using System.IO.Hashing;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Fbmcp.Pipeline;

internal struct RowAttr
{
    public string Key;
    public string Value;
    public string FirstValue;
    public List<string>? Values;
}

internal readonly struct FileSimHashBase
{
    public readonly bool HasAny;
    public readonly int[]? Counters;

    public FileSimHashBase(string file, string terminal)
    {
        int slash = Math.Max(file.LastIndexOf('/'), file.LastIndexOf('\\'));
        ReadOnlySpan<char> name = slash < 0 ? file.AsSpan() : file.AsSpan(slash + 1);
        if (terminal.Length == 0 && name.Length == 0)
        {
            HasAny = false;
            Counters = null;
            return;
        }
        int[] counters = new int[64];
        Span<byte> utf8Buf = stackalloc byte[512];
        bool any = false;
        if (terminal.Length > 0)
        {
            RowHashes.AddTwo(counters, ref any, "t:"u8, terminal.ToLowerInvariant().AsSpan(), 2, utf8Buf);
        }
        if (name.Length > 0)
        {
            RowHashes.AddTwo(counters, ref any, "f:"u8, name.ToString().ToLowerInvariant().AsSpan(), 1, utf8Buf);
        }
        HasAny = any;
        Counters = counters;
    }
}

/// <summary>
/// The two hashes of every detail row (docs/plan.md, 10.3): <c>row_hash</c>, an exact SHA-256 of the
/// event's details, and <c>row_simhash</c>, a 64-bit similarity fingerprint. The rules are fbmcp-c's
/// spec (its docs/plan.md, 1.3, version 1); fbmcp-c checks <c>row_hash</c> on every row it receives.
/// Both sides implement them on their own and test against the same vectors
/// (tests/Fbmcp.Pipeline.Tests/TestData/row-hash-vectors.json).
/// </summary>
internal static class RowHashes
{
    /// <summary>Raised whenever a rule changes, so old and new hashes are never compared.</summary>
    public const int Version = 1;

    internal static readonly JsonWriterOptions Canonical = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        SkipValidation = true,
    };

    /// <summary>
    /// Computes both row_hash (as 64 lowercase ASCII hex bytes into <paramref name="rowHashHexUtf8"/>)
    /// and row_simhash directly from already-sorted deduplicated attributes and their canonical JSON,
    /// without parsing JSON or allocating per-row buffers.
    /// </summary>
    public static long ComputeBoth(
        ReadOnlySpan<byte> canonicalAttrsJson, ReadOnlySpan<RowAttr> sortedAttrs,
        in FileSimHashBase fileBase, string? date, string file, string inner, long line, string raw,
        string terminal, string? time, long? ts,
        ArrayBufferWriter<byte> scratch, Utf8JsonWriter hashWriter,
        Span<byte> rowHashHexUtf8,
        Dictionary<string, int[]>? rawSimCache = null)
    {
        scratch.ResetWrittenCount();
        hashWriter.Reset(scratch);
        // The keys below are already in ordinal order, and canonicalAttrsJson has ordinal-sorted keys.
        hashWriter.WriteStartObject();
        hashWriter.WritePropertyName("attrs"u8);
        hashWriter.WriteRawValue(canonicalAttrsJson, skipInputValidation: true);
        WriteNullable(hashWriter, "date"u8, date);
        hashWriter.WriteString("file"u8, file);
        hashWriter.WriteString("inner"u8, inner);
        hashWriter.WriteNumber("line"u8, line);
        hashWriter.WriteString("raw"u8, raw);
        hashWriter.WriteString("terminal"u8, terminal);
        WriteNullable(hashWriter, "time"u8, time);
        if (ts is { } t) hashWriter.WriteNumber("ts"u8, t);
        else hashWriter.WriteNull("ts"u8);
        hashWriter.WriteEndObject();
        hashWriter.Flush();

        Span<byte> sha = stackalloc byte[32];
        SHA256.TryHashData(scratch.WrittenSpan, sha, out _);
        WriteHexLowerUtf8(sha, rowHashHexUtf8);
        return SimHashFromSortedAttrs(sortedAttrs, in fileBase, raw, rawSimCache);
    }

    private static void WriteHexLowerUtf8(ReadOnlySpan<byte> bytes, Span<byte> dest)
    {
        ReadOnlySpan<byte> hex = "0123456789abcdef"u8;
        for (int i = 0; i < bytes.Length; i++)
        {
            byte b = bytes[i];
            dest[i * 2] = hex[b >> 4];
            dest[i * 2 + 1] = hex[b & 0xF];
        }
    }

    internal static void AddHash(Span<int> counters, ref bool any, ReadOnlySpan<byte> bytes, int weight)
    {
        any = true;
        ulong h = XxHash64.HashToUInt64(bytes);
        for (int i = 0; i < 64; i++)
        {
            counters[i] += ((h >> i) & 1) == 1 ? weight : -weight;
        }
    }

    internal static void AddTwo(Span<int> counters, ref bool any, ReadOnlySpan<byte> prefix, ReadOnlySpan<char> a, int weight, Span<byte> buf)
    {
        int maxBytes = prefix.Length + Encoding.UTF8.GetMaxByteCount(a.Length);
        if (maxBytes <= buf.Length)
        {
            prefix.CopyTo(buf);
            int n = Encoding.UTF8.GetBytes(a, buf[prefix.Length..]);
            AddHash(counters, ref any, buf[..(prefix.Length + n)], weight);
        }
        else
        {
            byte[] rented = ArrayPool<byte>.Shared.Rent(maxBytes);
            try
            {
                prefix.CopyTo(rented);
                int n = Encoding.UTF8.GetBytes(a, rented.AsSpan(prefix.Length));
                AddHash(counters, ref any, rented.AsSpan(0, prefix.Length + n), weight);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static void AddThree(Span<int> counters, ref bool any, ReadOnlySpan<byte> prefix, ReadOnlySpan<char> a, byte sep, ReadOnlySpan<char> b, int weight, Span<byte> buf)
    {
        int maxBytes = prefix.Length + 1 + Encoding.UTF8.GetMaxByteCount(a.Length + b.Length);
        if (maxBytes <= buf.Length)
        {
            prefix.CopyTo(buf);
            int pos = prefix.Length;
            pos += Encoding.UTF8.GetBytes(a, buf[pos..]);
            buf[pos++] = sep;
            pos += Encoding.UTF8.GetBytes(b, buf[pos..]);
            AddHash(counters, ref any, buf[..pos], weight);
        }
        else
        {
            byte[] rented = ArrayPool<byte>.Shared.Rent(maxBytes);
            try
            {
                prefix.CopyTo(rented);
                int pos = prefix.Length;
                pos += Encoding.UTF8.GetBytes(a, rented.AsSpan(pos));
                rented[pos++] = sep;
                pos += Encoding.UTF8.GetBytes(b, rented.AsSpan(pos));
                AddHash(counters, ref any, rented.AsSpan(0, pos), weight);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static void AddMaskedAttr(
        Span<int> counters, ref bool any, ReadOnlySpan<char> key, ReadOnlySpan<char> value,
        Span<char> stackMask, Span<byte> utf8Buf)
    {
        if (value.IsEmpty)
        {
            AddThree(counters, ref any, "a:"u8, key, (byte)'=', ReadOnlySpan<char>.Empty, 2, utf8Buf);
            return;
        }
        var masked = new MaskCharBuffer(stackMask);
        try
        {
            MaskInto(value, ref masked);
            AddThree(counters, ref any, "a:"u8, key, (byte)'=', masked.WrittenSpan, 2, utf8Buf);
        }
        finally
        {
            masked.Dispose();
        }
    }

    private static long SimHashFromSortedAttrs(
        ReadOnlySpan<RowAttr> sortedAttrs, in FileSimHashBase fileBase, string raw,
        Dictionary<string, int[]>? rawSimCache)
    {
        Span<int> counters = stackalloc int[64];
        Span<byte> utf8Buf = stackalloc byte[512];
        bool any = false;

        // Mask raw into a stack buffer first, then key rawSimCache on the masked template via
        // ReadOnlySpan<char> alternate lookup so repeating log templates with different timestamps,
        // sequence numbers, or hex IDs reuse the exact 64-bit counter contribution with zero allocations.
        if (raw.Length > 0)
        {
            Span<char> stackMask = stackalloc char[1024];
            var masked = new MaskCharBuffer(stackMask);
            try
            {
                MaskInto(raw.AsSpan(), ref masked);
                ReadOnlySpan<char> maskedRaw = masked.WrittenSpan;
                if (rawSimCache is not null &&
                    rawSimCache.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(maskedRaw, out int[]? cachedCounters))
                {
                    if (cachedCounters.Length == 64)
                    {
                        any = true;
                        for (int i = 0; i < 64; i++)
                        {
                            counters[i] += cachedCounters[i];
                        }
                    }
                }
                else
                {
                    bool rawAny = false;
                    AddRawTokens(counters, ref rawAny, maskedRaw, utf8Buf);
                    if (rawAny)
                    {
                        any = true;
                    }
                    if (rawSimCache is not null && rawSimCache.Count < 1024)
                    {
                        rawSimCache[maskedRaw.ToString()] = rawAny ? counters.ToArray() : [];
                    }
                }
            }
            finally
            {
                masked.Dispose();
            }
        }

        if (sortedAttrs.Length > 0)
        {
            Span<char> attrMask = stackalloc char[512];
            for (int i = 0; i < sortedAttrs.Length; i++)
            {
                ref readonly RowAttr attr = ref sortedAttrs[i];
                if (attr.Values is { } list)
                {
                    for (int j = 0; j < list.Count; j++)
                    {
                        AddMaskedAttr(counters, ref any, attr.Key.AsSpan(), list[j].AsSpan(), attrMask, utf8Buf);
                    }
                }
                else
                {
                    AddMaskedAttr(counters, ref any, attr.Key.AsSpan(), attr.Value.AsSpan(), attrMask, utf8Buf);
                }
            }
        }

        if (fileBase.HasAny)
        {
            any = true;
            int[] baseCounters = fileBase.Counters!;
            for (int i = 0; i < 64; i++)
            {
                counters[i] += baseCounters[i];
            }
        }
        return FinishSimHash(counters, any);
    }

    private static long FinishSimHash(ReadOnlySpan<int> counters, bool any)
    {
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
        Span<int> counters = stackalloc int[64];
        Span<byte> utf8Buf = stackalloc byte[512];
        bool any = false;

        if (raw.Length > 0)
        {
            Span<char> stackMask = stackalloc char[1024];
            var masked = new MaskCharBuffer(stackMask);
            try
            {
                MaskInto(raw.AsSpan(), ref masked);
                AddRawTokens(counters, ref any, masked.WrittenSpan, utf8Buf);
            }
            finally
            {
                masked.Dispose();
            }
        }
        Span<char> attrMask = stackalloc char[512];
        using (JsonDocument attrs = JsonDocument.Parse(attrsJson.ToArray()))
        {
            foreach (JsonProperty p in attrs.RootElement.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                IEnumerable<JsonElement> values = p.Value.ValueKind == JsonValueKind.Array ? p.Value.EnumerateArray() : [p.Value];
                foreach (JsonElement v in values)
                {
                    string text = v.ValueKind == JsonValueKind.String ? v.GetString()! : v.ValueKind == JsonValueKind.Null ? "" : v.GetRawText();
                    AddMaskedAttr(counters, ref any, p.Name.AsSpan(), text.AsSpan(), attrMask, utf8Buf);
                }
            }
        }
        if (terminal.Length > 0)
        {
            AddTwo(counters, ref any, "t:"u8, terminal.ToLowerInvariant().AsSpan(), 2, utf8Buf);
        }
        int slash = Math.Max(file.LastIndexOf('/'), file.LastIndexOf('\\'));
        ReadOnlySpan<char> name = slash < 0 ? file.AsSpan() : file.AsSpan(slash + 1);
        if (name.Length > 0)
        {
            AddTwo(counters, ref any, "f:"u8, name.ToString().ToLowerInvariant().AsSpan(), 1, utf8Buf);
        }
        return FinishSimHash(counters, any);
    }

    /// <summary>Replaces what changes between occurrences of one log statement with placeholders, then lowercases.</summary>
    internal static string Mask(string text)
    {
        if (text.Length == 0)
        {
            return "";
        }
        Span<char> stackBuf = stackalloc char[1024];
        var buf = new MaskCharBuffer(stackBuf);
        try
        {
            MaskInto(text.AsSpan(), ref buf);
            return buf.WrittenSpan.ToString();
        }
        finally
        {
            buf.Dispose();
        }
    }

    /// <summary>Extracts tokens matching <c>&lt;(?:ts|guid|ip|hex|num)&gt;|[\p{L}\p{N}]+</c> for tests.</summary>
    internal static List<string> Tokenize(ReadOnlySpan<char> masked)
    {
        var tokens = new List<string>();
        int i = 0;
        int len = masked.Length;
        while (i < len)
        {
            char c = masked[i];
            if (c == '<')
            {
                int tokLen = MatchPlaceholder(masked, i);
                if (tokLen > 0)
                {
                    tokens.Add(masked.Slice(i, tokLen).ToString());
                    i += tokLen;
                    continue;
                }
                i++;
                continue;
            }
            if (IsTokenChar(c))
            {
                int start = i;
                i++;
                while (i < len && IsTokenChar(masked[i]))
                {
                    i++;
                }
                tokens.Add(masked.Slice(start, i - start).ToString());
                continue;
            }
            i++;
        }
        return tokens;
    }

    /// <summary>
    /// Single-pass tokenizer matching <c>&lt;(?:ts|guid|ip|hex|num)&gt;|[\p{L}\p{N}]+</c>, hashing
    /// unigrams (<c>w:</c>) and bigrams (<c>b:</c>) directly into UTF-8 stack buffers.
    /// </summary>
    private static void AddRawTokens(Span<int> counters, ref bool any, ReadOnlySpan<char> masked, Span<byte> utf8Buf)
    {
        int prevStart = -1, prevLen = 0;
        int i = 0;
        int len = masked.Length;
        while (i < len)
        {
            char c = masked[i];
            if (c == '<')
            {
                int tokLen = MatchPlaceholder(masked, i);
                if (tokLen > 0)
                {
                    ReadOnlySpan<char> cur = masked.Slice(i, tokLen);
                    AddTwo(counters, ref any, "w:"u8, cur, 1, utf8Buf);
                    if (prevStart >= 0)
                    {
                        AddThree(counters, ref any, "b:"u8, masked.Slice(prevStart, prevLen), (byte)' ', cur, 1, utf8Buf);
                    }
                    prevStart = i;
                    prevLen = tokLen;
                    i += tokLen;
                    continue;
                }
                i++;
                continue;
            }
            if (IsTokenChar(c))
            {
                int start = i;
                i++;
                while (i < len && IsTokenChar(masked[i]))
                {
                    i++;
                }
                int tokLen = i - start;
                ReadOnlySpan<char> cur = masked.Slice(start, tokLen);
                AddTwo(counters, ref any, "w:"u8, cur, 1, utf8Buf);
                if (prevStart >= 0)
                {
                    AddThree(counters, ref any, "b:"u8, masked.Slice(prevStart, prevLen), (byte)' ', cur, 1, utf8Buf);
                }
                prevStart = start;
                prevLen = tokLen;
                continue;
            }
            i++;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MatchPlaceholder(ReadOnlySpan<char> s, int i)
    {
        int rem = s.Length - i;
        if (rem < 4) return 0;
        char c1 = s[i + 1];
        if (c1 == 't')
        {
            return s[i + 2] == 's' && s[i + 3] == '>' ? 4 : 0;
        }
        if (c1 == 'i')
        {
            return s[i + 2] == 'p' && s[i + 3] == '>' ? 4 : 0;
        }
        if (rem >= 5)
        {
            if (c1 == 'n')
            {
                return s[i + 2] == 'u' && s[i + 3] == 'm' && s[i + 4] == '>' ? 5 : 0;
            }
            if (c1 == 'h')
            {
                return s[i + 2] == 'e' && s[i + 3] == 'x' && s[i + 4] == '>' ? 5 : 0;
            }
            if (rem >= 6 && c1 == 'g')
            {
                return s[i + 2] == 'u' && s[i + 3] == 'i' && s[i + 4] == 'd' && s[i + 5] == '>' ? 6 : 0;
            }
        }
        return 0;
    }

    /// <summary>
    /// Single-pass scanner equivalent to applying the 8 masking regexes in exact precedence order
    /// (DateTime, Date, Time, Guid, IPv4, IPv6, Hex, Number) followed by <c>ToLowerInvariant()</c>.
    /// </summary>
    private static void MaskInto(ReadOnlySpan<char> s, ref MaskCharBuffer buf)
    {
        int len = s.Length;
        int i = 0;
        // Pass number (1..8) that produced the immediately preceding output token, or 0 for a literal.
        // Used so lookbehind checks for pass k see '>' only when an earlier pass (< k) replaced s[i - 1].
        int prevPass = 0;
        Span<char> pair = stackalloc char[2];

        while (i < len)
        {
            char c = s[i];

            if (IsDigit(c))
            {
                if (TryMatchDateTime(s, i, out int end))
                {
                    buf.Append("<ts>");
                    prevPass = 1;
                    i = end;
                    continue;
                }
                if (TryMatchDate(s, i, out end))
                {
                    buf.Append("<ts>");
                    prevPass = 2;
                    i = end;
                    continue;
                }
                if (TryMatchTime(s, i, out end))
                {
                    buf.Append("<ts>");
                    prevPass = 3;
                    i = end;
                    continue;
                }
                if (TryMatchGuid(s, i, out end))
                {
                    buf.Append("<guid>");
                    prevPass = 4;
                    i = end;
                    continue;
                }
                if (TryMatchIPv4(s, i, PrevCharForPass(s, i, prevPass, 5), out end))
                {
                    buf.Append("<ip>");
                    prevPass = 5;
                    i = end;
                    continue;
                }
                if (TryMatchIPv6(s, i, PrevCharForPass(s, i, prevPass, 6), out end))
                {
                    buf.Append("<ip>");
                    prevPass = 6;
                    i = end;
                    continue;
                }
                if (TryMatchHex(s, i, PrevCharForPass(s, i, prevPass, 7), out end))
                {
                    buf.Append("<hex>");
                    prevPass = 7;
                    i = end;
                    continue;
                }
                TryMatchNumber(s, i, out end);
                buf.Append("<num>");
                prevPass = 8;
                i = end;
                continue;
            }

            if (IsHexLetter(c))
            {
                if (TryMatchGuid(s, i, out int end))
                {
                    buf.Append("<guid>");
                    prevPass = 4;
                    i = end;
                    continue;
                }
                if (TryMatchIPv6(s, i, PrevCharForPass(s, i, prevPass, 6), out end))
                {
                    buf.Append("<ip>");
                    prevPass = 6;
                    i = end;
                    continue;
                }
                if (TryMatchHexBare(s, i, PrevCharForPass(s, i, prevPass, 7), out end))
                {
                    buf.Append("<hex>");
                    prevPass = 7;
                    i = end;
                    continue;
                }
                buf.Append((char)(c | 0x20));
                prevPass = 0;
                i++;
                continue;
            }

            if (c < 128)
            {
                buf.Append((uint)(c - 'A') <= ('Z' - 'A') ? (char)(c | 0x20) : c);
                prevPass = 0;
                i++;
            }
            else if (char.IsHighSurrogate(c) && i + 1 < len && char.IsLowSurrogate(s[i + 1]))
            {
                s.Slice(i, 2).ToLowerInvariant(pair);
                buf.Append(pair);
                prevPass = 0;
                i += 2;
            }
            else
            {
                buf.Append(char.ToLowerInvariant(c));
                prevPass = 0;
                i++;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static char PrevCharForPass(ReadOnlySpan<char> s, int i, int prevPass, int pass)
        => i == 0 ? '\0' : (prevPass > 0 && prevPass < pass ? '>' : s[i - 1]);

    // Pass 1: [0-9]{4}-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}:[0-9]{2}(?:[.,][0-9]+)?(?:Z|[+-][0-9]{2}:?[0-9]{2})?
    private static bool TryMatchDateTime(ReadOnlySpan<char> s, int i, out int end)
    {
        if (i + 19 <= s.Length &&
            s[i + 4] == '-' && s[i + 7] == '-' &&
            (s[i + 10] == 'T' || s[i + 10] == ' ') &&
            s[i + 13] == ':' && s[i + 16] == ':' &&
            IsDigit(s[i]) && IsDigit(s[i + 1]) && IsDigit(s[i + 2]) && IsDigit(s[i + 3]) &&
            IsDigit(s[i + 5]) && IsDigit(s[i + 6]) &&
            IsDigit(s[i + 8]) && IsDigit(s[i + 9]) &&
            IsDigit(s[i + 11]) && IsDigit(s[i + 12]) &&
            IsDigit(s[i + 14]) && IsDigit(s[i + 15]) &&
            IsDigit(s[i + 17]) && IsDigit(s[i + 18]))
        {
            int pos = i + 19;
            if (pos + 1 < s.Length && (s[pos] == '.' || s[pos] == ',') && IsDigit(s[pos + 1]))
            {
                pos += 2;
                while (pos < s.Length && IsDigit(s[pos])) pos++;
            }
            if (pos < s.Length)
            {
                char tz = s[pos];
                if (tz == 'Z')
                {
                    pos++;
                }
                else if ((tz == '+' || tz == '-') && pos + 5 <= s.Length && IsDigit(s[pos + 1]) && IsDigit(s[pos + 2]))
                {
                    if (pos + 6 <= s.Length && s[pos + 3] == ':' && IsDigit(s[pos + 4]) && IsDigit(s[pos + 5]))
                    {
                        pos += 6;
                    }
                    else if (IsDigit(s[pos + 3]) && IsDigit(s[pos + 4]))
                    {
                        pos += 5;
                    }
                }
            }
            end = pos;
            return true;
        }
        end = i;
        return false;
    }

    // Pass 2 raw: [0-9]{4}[-/][0-9]{2}[-/][0-9]{2}
    private static bool TryMatchDateRaw(ReadOnlySpan<char> s, int i, out int end)
    {
        if (i + 10 <= s.Length &&
            (s[i + 4] == '-' || s[i + 4] == '/') &&
            (s[i + 7] == '-' || s[i + 7] == '/') &&
            IsDigit(s[i]) && IsDigit(s[i + 1]) && IsDigit(s[i + 2]) && IsDigit(s[i + 3]) &&
            IsDigit(s[i + 5]) && IsDigit(s[i + 6]) &&
            IsDigit(s[i + 8]) && IsDigit(s[i + 9]))
        {
            end = i + 10;
            return true;
        }
        end = i;
        return false;
    }

    // Pass 2: DateRx, yielding if Pass 1 (DateTimeRx) steals the trailing two day digits.
    private static bool TryMatchDate(ReadOnlySpan<char> s, int i, out int end)
    {
        if (!TryMatchDateRaw(s, i, out end))
        {
            return false;
        }
        if (end + 2 < s.Length && IsDigit(s[end]) && IsDigit(s[end + 1]) && s[end + 2] == '-' &&
            TryMatchDateTime(s, i + 8, out _))
        {
            end = i;
            return false;
        }
        return true;
    }

    // Pass 3: [0-9]{1,2}:[0-9]{2}:[0-9]{2}(?:[.,][0-9]+)?
    private static bool TryMatchTime(ReadOnlySpan<char> s, int i, out int end)
    {
        if (i + 7 > s.Length || !IsDigit(s[i]))
        {
            end = i;
            return false;
        }
        int colon1;
        if (i + 8 <= s.Length && IsDigit(s[i + 1]) && s[i + 2] == ':')
        {
            colon1 = i + 2;
        }
        else if (s[i + 1] == ':')
        {
            colon1 = i + 1;
        }
        else
        {
            end = i;
            return false;
        }
        if (s[colon1 + 3] != ':' ||
            !IsDigit(s[colon1 + 1]) || !IsDigit(s[colon1 + 2]) ||
            !IsDigit(s[colon1 + 4]) || !IsDigit(s[colon1 + 5]))
        {
            end = i;
            return false;
        }

        int secStart = colon1 + 4;
        int baseEnd = colon1 + 6;
        // Pass 1/2 (Date/DateTime) runs before Time and could steal digits from the seconds field.
        if (baseEnd + 2 < s.Length && IsDigit(s[baseEnd]) &&
            (TryMatchDateRaw(s, secStart, out _) || TryMatchDateRaw(s, secStart + 1, out _)))
        {
            end = i;
            return false;
        }

        int pos = baseEnd;
        int dotPos = -1;
        if (pos + 1 < s.Length && (s[pos] == '.' || s[pos] == ',') && IsDigit(s[pos + 1]))
        {
            dotPos = pos;
            pos += 2;
            while (pos < s.Length && IsDigit(s[pos])) pos++;
        }

        // Pass 1/2 (Date/DateTime) could steal the trailing 4 digits of the fractional seconds.
        if (dotPos >= 0 && pos < s.Length && (s[pos] == '-' || s[pos] == '/') &&
            pos - (dotPos + 1) >= 4 && TryMatchDateRaw(s, pos - 4, out _))
        {
            int cut = pos - 4;
            pos = cut == dotPos + 1 ? baseEnd : cut;
        }

        end = pos;
        return true;
    }

    // Pass 4: [0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}
    private static bool TryMatchGuid(ReadOnlySpan<char> s, int i, out int end)
    {
        if (i + 36 > s.Length ||
            s[i + 8] != '-' || s[i + 13] != '-' || s[i + 18] != '-' || s[i + 23] != '-')
        {
            end = i;
            return false;
        }
        for (int k = 0; k < 36; k++)
        {
            if (k is 8 or 13 or 18 or 23) continue;
            if (!IsHex(s[i + k]))
            {
                end = i;
                return false;
            }
        }
        int pos = i + 36;
        // Pass 1-3 (DateTime/Date/Time) could overlap the trailing 12-hex segment.
        if (pos < s.Length)
        {
            char next = s[pos];
            if (IsDigit(next) || next == '-' || next == '/' || next == ':')
            {
                int dEnd = pos;
                while (dEnd < s.Length && dEnd - pos < 3 && IsDigit(s[dEnd])) dEnd++;
                if (dEnd < s.Length && (s[dEnd] == '-' || s[dEnd] == '/'))
                {
                    int p = dEnd - 4;
                    if (p >= i + 24 && p < pos && TryMatchDateRaw(s, p, out _))
                    {
                        end = i;
                        return false;
                    }
                }
                if (next == ':' && (TryMatchTime(s, pos - 2, out _) || TryMatchTime(s, pos - 1, out _)))
                {
                    end = i;
                    return false;
                }
                if (IsDigit(next) && pos + 1 < s.Length && s[pos + 1] == ':' && TryMatchTime(s, pos - 1, out _))
                {
                    end = i;
                    return false;
                }
            }
        }
        end = pos;
        return true;
    }

    // Pass 5: (?<![0-9.])(?:[0-9]{1,3}\.){3}[0-9]{1,3}(?![0-9.])
    private static bool TryMatchIPv4(ReadOnlySpan<char> s, int i, char prevChar, out int end)
    {
        if (IsDigitOrDot(prevChar))
        {
            end = i;
            return false;
        }
        int pos = i;
        for (int oct = 0; oct < 3; oct++)
        {
            int start = pos;
            while (pos < s.Length && pos - start < 3 && IsDigit(s[pos])) pos++;
            if (pos == start || pos >= s.Length || s[pos] != '.')
            {
                end = i;
                return false;
            }
            pos++;
        }
        if (pos >= s.Length || !IsDigit(s[pos]))
        {
            end = i;
            return false;
        }
        int d = 0;
        while (pos + d < s.Length && d < 4 && IsDigit(s[pos + d])) d++;
        int after = pos + d;
        if (d <= 3 && (after == s.Length ||
            (s[after] != '.' && s[after] != '-' && s[after] != '/' && s[after] != ':' && !IsHexLetter(s[after]))))
        {
            end = after;
            return true;
        }

        // Slow path: a Pass 1-4 match starting inside or at octet 4 may consume or truncate octet 4.
        int limit = Math.Min(pos + d, pos + 3);
        if (TryMatchPass1To4(s, pos))
        {
            end = i;
            return false;
        }
        for (int p = pos + 1; p < limit; p++)
        {
            if (TryMatchPass1To4(s, p))
            {
                end = p;
                return true;
            }
        }
        if (d <= 3 && (after == s.Length || !IsDigitOrDot(s[after])))
        {
            end = after;
            return true;
        }
        end = i;
        return false;
    }

    // Pass 6: (?<![0-9A-Fa-f:])(?:[0-9A-Fa-f]{1,4}:){2,7}[0-9A-Fa-f]{1,4}(?![0-9A-Fa-f:])
    private static bool TryMatchIPv6(ReadOnlySpan<char> s, int i, char prevChar, out int end)
    {
        if (IsHexOrColon(prevChar))
        {
            end = i;
            return false;
        }
        // Quick rejection: require at least "[1..4 hex]:[1..4 hex]:" before scanning further.
        int p0 = i;
        while (p0 < s.Length && p0 - i < 4 && IsHex(s[p0])) p0++;
        if (p0 == i || p0 >= s.Length || s[p0] != ':')
        {
            end = i;
            return false;
        }
        int g1 = p0 + 1;
        int p1 = g1;
        while (p1 < s.Length && p1 - g1 < 4 && IsHex(s[p1])) p1++;
        if (p1 == g1 || p1 >= s.Length || s[p1] != ':')
        {
            end = i;
            return false;
        }

        int clusterEnd = p1 + 1;
        int scanLimit = Math.Min(s.Length, i + 40);
        while (clusterEnd < scanLimit && IsHexOrColon(s[clusterEnd])) clusterEnd++;

        // A Pass 1-5 match starting inside the hex/colon cluster replaces from p onward with '<...>',
        // so check whether the prefix s[i..p] forms a complete IPv6 address.
        for (int p = i + 1; p < clusterEnd; p++)
        {
            if (TryMatchPass1To5(s, p, s[p - 1]))
            {
                if (TryMatchIPv6Pure(s[..p], i, out int cutEnd) && cutEnd == p)
                {
                    end = p;
                    return true;
                }
                end = i;
                return false;
            }
        }
        return TryMatchIPv6Pure(s, i, out end);
    }

    private static bool TryMatchIPv6Pure(ReadOnlySpan<char> s, int i, out int end)
    {
        int pos = i;
        int groups = 0;
        while (groups < 8)
        {
            int start = pos;
            while (pos < s.Length && pos - start < 4 && IsHex(s[pos])) pos++;
            if (pos == start)
            {
                end = i;
                return false;
            }
            groups++;
            if (pos < s.Length && s[pos] == ':')
            {
                if (groups == 8)
                {
                    end = i;
                    return false;
                }
                pos++;
                continue;
            }
            break;
        }
        if (groups >= 3 && (pos == s.Length || !IsHexOrColon(s[pos])))
        {
            end = pos;
            return true;
        }
        end = i;
        return false;
    }

    // Pass 7: 0[xX][0-9A-Fa-f]+|(?<![0-9A-Za-z])[0-9A-Fa-f]{8,}(?![0-9A-Za-z])
    private static bool TryMatchHex(ReadOnlySpan<char> s, int i, char prevChar, out int end)
    {
        if (s[i] == '0' && i + 2 < s.Length && (s[i + 1] == 'x' || s[i + 1] == 'X') && IsHex(s[i + 2]))
        {
            int hStart = i + 2;
            int hEnd = hStart + 1;
            while (hEnd < s.Length && IsHex(s[hEnd])) hEnd++;
            if (hEnd == s.Length || (s[hEnd] != '-' && s[hEnd] != '/' && s[hEnd] != ':' && s[hEnd] != '.'))
            {
                end = hEnd;
                return true;
            }
            for (int p = hStart; p < hEnd; p++)
            {
                if (TryMatchPass1To6(s, p, s[p - 1]))
                {
                    if (p > hStart)
                    {
                        end = p;
                        return true;
                    }
                    end = i;
                    return false;
                }
            }
            end = hEnd;
            return true;
        }
        return TryMatchHexBare(s, i, prevChar, out end);
    }

    private static bool TryMatchHexBare(ReadOnlySpan<char> s, int i, char prevChar, out int end)
    {
        if (IsAsciiAlnum(prevChar))
        {
            end = i;
            return false;
        }
        int hEnd = i + 1;
        while (hEnd < s.Length && IsHex(s[hEnd])) hEnd++;
        if (hEnd - i < 8)
        {
            end = i;
            return false;
        }
        if (hEnd == s.Length)
        {
            end = hEnd;
            return true;
        }
        char after = s[hEnd];
        if (IsAsciiAlnum(after))
        {
            end = i;
            return false;
        }
        if (after != '-' && after != '/' && after != ':' && after != '.')
        {
            end = hEnd;
            return true;
        }
        for (int p = i + 1; p < hEnd; p++)
        {
            if (TryMatchPass1To6(s, p, s[p - 1]))
            {
                if (p - i >= 8)
                {
                    end = p;
                    return true;
                }
                end = i;
                return false;
            }
        }
        end = hEnd;
        return true;
    }

    // Pass 8: [0-9]+(?:\.[0-9]+)?
    private static void TryMatchNumber(ReadOnlySpan<char> s, int i, out int end)
    {
        int d1End = i + 1;
        while (d1End < s.Length && IsDigit(s[d1End])) d1End++;
        int numEnd = d1End;
        bool hasDot = d1End + 1 < s.Length && s[d1End] == '.' && IsDigit(s[d1End + 1]);
        if (hasDot)
        {
            numEnd = d1End + 2;
            while (numEnd < s.Length && IsDigit(s[numEnd])) numEnd++;
        }

        char after = numEnd < s.Length ? s[numEnd] : '\0';
        bool trailingSpecial = after == '.' || after == '-' || after == '/' || after == ':' ||
            after == 'x' || after == 'X' || IsHexLetter(after);
        if (!trailingSpecial && (!hasDot || numEnd - (d1End + 1) < 8))
        {
            end = numEnd;
            return;
        }

        for (int p = i + 1; p < numEnd; p++)
        {
            if (p == d1End) continue;
            if (TryMatchPass1To7(s, p, s[p - 1]))
            {
                end = hasDot && p == d1End + 1 ? d1End : p;
                return;
            }
        }
        end = numEnd;
    }

    private static bool TryMatchPass1To4(ReadOnlySpan<char> s, int p)
    {
        char c = s[p];
        if (IsDigit(c))
        {
            return TryMatchDateTime(s, p, out _) ||
                TryMatchDate(s, p, out _) ||
                TryMatchTime(s, p, out _) ||
                TryMatchGuid(s, p, out _);
        }
        return IsHexLetter(c) && TryMatchGuid(s, p, out _);
    }

    private static bool TryMatchPass1To5(ReadOnlySpan<char> s, int p, char prevChar)
    {
        char c = s[p];
        if (IsDigit(c))
        {
            return TryMatchDateTime(s, p, out _) ||
                TryMatchDate(s, p, out _) ||
                TryMatchTime(s, p, out _) ||
                TryMatchGuid(s, p, out _) ||
                TryMatchIPv4(s, p, prevChar, out _);
        }
        return IsHexLetter(c) && TryMatchGuid(s, p, out _);
    }

    private static bool TryMatchPass1To6(ReadOnlySpan<char> s, int p, char prevChar)
    {
        char c = s[p];
        if (IsDigit(c))
        {
            return TryMatchDateTime(s, p, out _) ||
                TryMatchDate(s, p, out _) ||
                TryMatchTime(s, p, out _) ||
                TryMatchGuid(s, p, out _) ||
                TryMatchIPv4(s, p, prevChar, out _) ||
                TryMatchIPv6(s, p, prevChar, out _);
        }
        if (IsHexLetter(c))
        {
            return TryMatchGuid(s, p, out _) ||
                TryMatchIPv6(s, p, prevChar, out _);
        }
        return false;
    }

    private static bool TryMatchPass1To7(ReadOnlySpan<char> s, int p, char prevChar)
    {
        char c = s[p];
        if (IsDigit(c))
        {
            return TryMatchDateTime(s, p, out _) ||
                TryMatchDate(s, p, out _) ||
                TryMatchTime(s, p, out _) ||
                TryMatchGuid(s, p, out _) ||
                TryMatchIPv4(s, p, prevChar, out _) ||
                TryMatchIPv6(s, p, prevChar, out _) ||
                TryMatchHex(s, p, prevChar, out _);
        }
        if (IsHexLetter(c))
        {
            return TryMatchGuid(s, p, out _) ||
                TryMatchIPv6(s, p, prevChar, out _) ||
                TryMatchHexBare(s, p, prevChar, out _);
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsDigit(char c) => (uint)(c - '0') <= 9;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsHexLetter(char c) => (uint)((c | 0x20) - 'a') <= 5;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsHex(char c) => (uint)(c - '0') <= 9 || (uint)((c | 0x20) - 'a') <= 5;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAsciiAlnum(char c) => (uint)(c - '0') <= 9 || (uint)((c | 0x20) - 'a') <= 25;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsDigitOrDot(char c) => (uint)(c - '0') <= 9 || c == '.';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsHexOrColon(char c) => IsHex(c) || c == ':';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsTokenChar(char c)
    {
        if (c < 128)
        {
            return (uint)(c - 'a') <= 25 || (uint)(c - '0') <= 9 || (uint)(c - 'A') <= 25;
        }
        UnicodeCategory cat = CharUnicodeInfo.GetUnicodeCategory(c);
        return (uint)cat <= (uint)UnicodeCategory.OtherLetter ||
            (uint)(cat - UnicodeCategory.DecimalDigitNumber) <= 2;
    }

    private ref struct MaskCharBuffer(Span<char> initial)
    {
        private Span<char> _buf = initial;
        private char[]? _rented;
        private int _pos;

        public readonly ReadOnlySpan<char> WrittenSpan => _buf[.._pos];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Append(char c)
        {
            if ((uint)_pos >= (uint)_buf.Length)
            {
                Grow(1);
            }
            _buf[_pos++] = c;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Append(scoped ReadOnlySpan<char> s)
        {
            if (_pos + s.Length > _buf.Length)
            {
                Grow(s.Length);
            }
            s.CopyTo(_buf[_pos..]);
            _pos += s.Length;
        }

        private void Grow(int needed)
        {
            int newCap = Math.Max(_buf.Length * 2, _pos + needed);
            char[] next = ArrayPool<char>.Shared.Rent(newCap);
            _buf[.._pos].CopyTo(next);
            if (_rented is not null)
            {
                ArrayPool<char>.Shared.Return(_rented);
            }
            _rented = next;
            _buf = next;
        }

        public void Dispose()
        {
            if (_rented is not null)
            {
                ArrayPool<char>.Shared.Return(_rented);
                _rented = null;
            }
        }
    }
}
