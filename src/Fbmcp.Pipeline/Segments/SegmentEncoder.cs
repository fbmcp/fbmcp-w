// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Fbmcp.Config.Model;
using Fbmp;

namespace Fbmcp.Pipeline.Segments;

internal sealed record Fc2AttrColumn(byte Kind, byte[] Bytes, double Min, double Max);

internal sealed record Fc2Columns(
    int Rows, bool HasTime, byte[] Time, byte[] Meta, byte[] Raw, Fc2AttrColumn[] Attrs);

/// <summary>A finished segment: its metadata and either FC2 columns (match segments) or legacy columns (rule segments).</summary>
internal sealed record EncodedSegment(byte[] Meta, byte[]? Columns, Fc2Columns? Fc2, int Rows);

/// <summary>
/// Encodes fbmp's records into segments (fbmcp-c docs/segment-format.md): up to 1,000 rows of one file and one UTC day as
/// columns compressed into FC2\0 per-column sections with dictionary-encoded dims, typed float64 columns, and numeric
/// zone maps. Alongside the columns it keeps the skip index (value sets) and per-minute rollups. Not thread-safe.
/// </summary>
internal sealed class SegmentEncoder
{
    public const int MaxRows = 1000;
    public const int MaxValueSet = 32;
    public const int MaxDictEntries = 512;
    public const byte TagNull = 0, TagSlice = 1, TagString = 2, TagJson = 3;
    public const byte ColStandard = 0, ColDictString = 1, ColFloat64 = 2, ColFloat64WithText = 3;
    private const long NsPerMinute = 60_000_000_000L;
    private const long NsPerDay = 86_400_000_000_000L;

    private readonly string[] _attrs;
    private readonly byte[][] _attrKeys;
    private readonly DuplicateAttributes _duplicates;
    private readonly ByteWriter _bits = new(128);
    private readonly ByteWriter _ts = new(8 * 1024);
    private readonly ByteWriter _line = new(4 * 1024);
    private readonly ByteWriter _flags = new(1024);
    private readonly ByteWriter _rawLens = new(2 * 1024);
    private readonly ByteWriter _raw = new(512 * 1024);
    private readonly ByteWriter[] _attrCols;
    private readonly AttrColumnAcc[] _colAcc;
    private readonly List<byte[]?>?[] _sets;
    private readonly Dictionary<long, int> _minutes = [];
    private readonly Dictionary<(int Attr, long Minute), NumberAcc> _numbers = [];
    private readonly int[] _first, _last, _count;
    private readonly System.Buffers.ArrayBufferWriter<byte> _json = new(256);
    private FileSource? _source;
    private byte _bitAcc;
    private long _prevTs, _prevLine, _day = long.MinValue, _tsMin = long.MaxValue, _tsMax = long.MinValue;
    private long _minute = long.MinValue;
    private int _minuteCount;
    private int _timed;

    public SegmentEncoder(IReadOnlyList<string> attributes, DuplicateAttributes duplicates)
    {
        _attrs = [.. attributes];
        _attrKeys = [.. _attrs.Select(Encoding.UTF8.GetBytes)];
        _duplicates = duplicates;
        _attrCols = new ByteWriter[_attrs.Length];
        _colAcc = new AttrColumnAcc[_attrs.Length];
        _sets = new List<byte[]?>?[_attrs.Length];
        _first = new int[_attrs.Length];
        _last = new int[_attrs.Length];
        _count = new int[_attrs.Length];
        for (int a = 0; a < _attrs.Length; a++)
        {
            _attrCols[a] = new ByteWriter(16 * 1024);
            _colAcc[a] = new AttrColumnAcc();
            _sets[a] = [];
        }
    }

    public IReadOnlyList<string> Attributes => _attrs;

    public int Count { get; private set; }

    /// <summary>Called with every segment as it is finished.</summary>
    public Action<EncodedSegment>? OnSegment { get; set; }

    /// <summary>
    /// Adds record <paramref name="i"/> of <paramref name="batch"/>, closing the segment first when it must.
    /// <paramref name="extra"/> holds derived values for the last attributes (derive + categories): a null slot
    /// stores no value, and the attribute's own value in the batch is not looked up.
    /// </summary>
    public void Add(in FbmpBatchView batch, int i, FileSource source, ReadOnlySpan<string?> extra = default)
    {
        bool hasTime = batch.HasTime(i);
        long ts = hasTime ? batch.TimestampNs(i) : 0;
        if (Count > 0 && (Count >= MaxRows || !ReferenceEquals(source, _source) || (hasTime && _day != long.MinValue && FloorDiv(ts, NsPerDay) != _day)))
        {
            Finish();
        }
        _source = source;
        int pos = Count++;
        if (hasTime) _bitAcc |= (byte)(1 << (pos & 7));
        if ((pos & 7) == 7)
        {
            _bits.Byte(_bitAcc);
            _bitAcc = 0;
        }
        long minute = 0;
        if (hasTime)
        {
            _ts.Zig(ts - _prevTs);
            _prevTs = ts;
            _day = FloorDiv(ts, NsPerDay);
            if (ts < _tsMin) _tsMin = ts;
            if (ts > _tsMax) _tsMax = ts;
            _timed++;
            minute = FloorDiv(ts, NsPerMinute);
            if (minute != _minute)
            {
                FlushMinute();
                _minute = minute;
            }
            _minuteCount++;
        }
        long line = (long)batch.LineNumber(i);
        _line.Zig(line - _prevLine);
        _prevLine = line;
        _flags.Byte(batch.Flags(i));
        ReadOnlySpan<byte> raw = batch.Raw(i);
        _rawLens.Var((ulong)raw.Length);
        _raw.Bytes(raw);

        if (_attrs.Length == 0) return;
        int extraStart = _attrs.Length - extra.Length;
        if (extraStart < 0) extraStart = 0;
        Array.Fill(_count, 0);
        int begin = batch.AttrBegin(i), n = batch.AttrCount(i);
        for (int k = 0; k < n; k++)
        {
            ReadOnlySpan<byte> key = batch.AttrKey(begin + k);
            for (int a = 0; a < extraStart; a++)
            {
                if (!key.SequenceEqual(_attrKeys[a])) continue;
                if (_count[a]++ == 0) _first[a] = begin + k;
                _last[a] = begin + k;
                break;
            }
        }
        for (int a = 0; a < _attrs.Length; a++)
        {
            if (a >= extraStart)
            {
                string? derived = extra[a - extraStart];
                if (derived is null)
                {
                    RecordAttr(a, TagNull, default, pos, hasTime, minute, ts);
                }
                else
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(derived);
                    RecordAttr(a, TagString, bytes, pos, hasTime, minute, ts);
                }
                continue;
            }
            if (_count[a] == 0)
            {
                RecordAttr(a, TagNull, default, pos, hasTime, minute, ts);
                continue;
            }
            if (_duplicates == DuplicateAttributes.Array && _count[a] > 1)
            {
                ReadOnlySpan<byte> array = JsonArray(in batch, begin, n, _attrKeys[a]);
                RecordAttr(a, TagJson, array, pos, hasTime, minute, ts);
                continue;
            }
            ReadOnlySpan<byte> value = batch.AttrValue(_duplicates == DuplicateAttributes.Last ? _last[a] : _first[a]);
            RecordAttr(a, TagString, value, pos, hasTime, minute, ts);
        }
    }

    private void RecordAttr(int a, byte tag, ReadOnlySpan<byte> value, int pos, bool hasTime, long minute, long ts)
    {
        ByteWriter col = _attrCols[a];
        AttrColumnAcc acc = _colAcc[a];
        if (tag == TagNull)
        {
            col.Byte(TagNull);
            if (_sets[a] is { } nullSet) Track(a, nullSet, default, isNull: true);
            return;
        }
        if (tag == TagJson)
        {
            col.Byte(TagJson);
            col.Str(value);
            acc.AddJson();
            _sets[a] = null;
            return;
        }

        col.Byte(TagString);
        col.Str(value);
        if (_sets[a] is { } set) Track(a, set, value, isNull: false);

        double number = 0;
        bool isNum = value.Length > 0 && value.Length < 64 && LooksNumeric(value[0]) && TryNumber(value, out number);
        if (isNum)
        {
            Span<byte> canonical = stackalloc byte[32];
            bool lossless = number.TryFormat(canonical, out int written, default, CultureInfo.InvariantCulture)
                && value.SequenceEqual(canonical[..written]);
            acc.AddNumeric(pos, number, lossless, value);
            if (hasTime)
            {
                var nkey = (a, minute);
                ref NumberAcc nacc = ref CollectionsMarshal.GetValueRefOrAddDefault(_numbers, nkey, out bool exists);
                if (!exists) nacc = new NumberAcc { Min = number, Max = number, FirstTs = ts, FirstPos = pos, First = number, LastTs = ts, LastPos = pos, Last = number };
                nacc.Add(number, ts, pos);
            }
        }
        else
        {
            acc.AddString(pos, value);
        }
    }

    private ReadOnlySpan<byte> JsonArray(in FbmpBatchView batch, int begin, int n, byte[] key)
    {
        _json.Clear();
        using (var w = new System.Text.Json.Utf8JsonWriter(_json, new System.Text.Json.JsonWriterOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            w.WriteStartArray();
            for (int k = 0; k < n; k++)
            {
                if (batch.AttrKey(begin + k).SequenceEqual(key)) w.WriteStringValue(batch.AttrValue(begin + k));
            }
            w.WriteEndArray();
        }
        return _json.WrittenSpan;
    }

    private void Track(int a, List<byte[]?> set, ReadOnlySpan<byte> value, bool isNull)
    {
        for (int k = 0; k < set.Count; k++)
        {
            byte[]? known = set[k];
            if (isNull ? known is null : known is not null && value.SequenceEqual(known)) return;
        }
        if (set.Count >= MaxValueSet)
        {
            _sets[a] = null;
            return;
        }
        set.Add(isNull ? null : value.ToArray());
    }

    private void FlushMinute()
    {
        if (_minuteCount > 0)
        {
            _minutes[_minute] = _minutes.GetValueOrDefault(_minute) + _minuteCount;
            _minuteCount = 0;
        }
    }

    /// <summary>Closes the open segment, if any, and hands it to <see cref="OnSegment"/>.</summary>
    public void Finish()
    {
        if (Count == 0) return;
        FlushMinute();
        if ((Count & 7) != 0) _bits.Byte(_bitAcc);
        int n = Count;

        byte[] timeBytes = [];
        if (_timed > 0)
        {
            var tw = new ByteWriter(_bits.Length + _ts.Length);
            tw.Bytes(_bits.Span);
            tw.Bytes(_ts.Span);
            timeBytes = tw.Span.ToArray();
        }
        var mw = new ByteWriter(_line.Length + _flags.Length);
        mw.Bytes(_line.Span);
        mw.Bytes(_flags.Span);
        byte[] metaBytes = mw.Span.ToArray();

        var rw = new ByteWriter(_rawLens.Length + _raw.Length);
        rw.Bytes(_rawLens.Span);
        rw.Bytes(_raw.Span);
        byte[] rawBytes = rw.Span.ToArray();

        var attrCols = new Fc2AttrColumn[_attrs.Length];
        for (int a = 0; a < _attrs.Length; a++)
        {
            attrCols[a] = _colAcc[a].Build(n, _attrCols[a].Span);
        }

        byte[] meta = WriteMeta(_source!, n);
        var fc2 = new Fc2Columns(n, _timed > 0, timeBytes, metaBytes, rawBytes, attrCols);
        Reset();
        OnSegment?.Invoke(new EncodedSegment(meta, null, fc2, n));
    }

    private byte[] WriteMeta(FileSource source, int n)
    {
        var w = new ByteWriter(1024);
        w.Str(source.Terminal);
        w.Str(source.Archive);
        w.Str(source.InnerArchive);
        w.Str(source.Path);
        w.Var((ulong)n);
        w.Var((ulong)_timed);
        if (_timed > 0)
        {
            w.Zig(_tsMin);
            w.Zig(_tsMax);
        }
        w.Var((ulong)_attrs.Length);
        for (int a = 0; a < _attrs.Length; a++)
        {
            w.Str(_attrs[a]);
            if (_sets[a] is not { } set)
            {
                w.Byte(0);
                continue;
            }
            w.Byte(1);
            w.Var((ulong)set.Count);
            foreach (byte[]? v in set)
            {
                if (v is null)
                {
                    w.Byte(0);
                }
                else
                {
                    w.Byte(1);
                    w.Str(v);
                }
            }
        }
        w.Var((ulong)_minutes.Count);
        foreach (KeyValuePair<long, int> m in _minutes.OrderBy(m => m.Key))
        {
            w.Zig(m.Key);
            w.Var((ulong)m.Value);
        }
        w.Var((ulong)_numbers.Count);
        foreach (KeyValuePair<(int Attr, long Minute), NumberAcc> x in _numbers.OrderBy(x => x.Key.Attr).ThenBy(x => x.Key.Minute))
        {
            NumberAcc s = x.Value;
            w.Var((ulong)x.Key.Attr);
            w.Zig(x.Key.Minute);
            w.Var((ulong)s.Count);
            w.F64(s.Min);
            w.F64(s.Max);
            w.F64(s.Sum);
            w.Zig(s.FirstTs);
            w.Var((ulong)s.FirstPos);
            w.F64(s.First);
            w.Zig(s.LastTs);
            w.Var((ulong)s.LastPos);
            w.F64(s.Last);
        }
        return w.Span.ToArray();
    }

    private void Reset()
    {
        Count = 0;
        _bits.Clear();
        _bitAcc = 0;
        _ts.Clear();
        _line.Clear();
        _flags.Clear();
        _rawLens.Clear();
        _raw.Clear();
        _minutes.Clear();
        _numbers.Clear();
        for (int a = 0; a < _attrs.Length; a++)
        {
            _attrCols[a].Clear();
            _colAcc[a].Clear();
            _sets[a] = [];
        }
        _prevTs = 0;
        _prevLine = 0;
        _day = long.MinValue;
        _tsMin = long.MaxValue;
        _tsMax = long.MinValue;
        _minute = long.MinValue;
        _minuteCount = 0;
        _timed = 0;
    }

    internal static long FloorDiv(long a, long b) => a / b - (a % b != 0 && (a < 0) != (b < 0) ? 1 : 0);

    private static bool LooksNumeric(byte b) =>
        b is (byte)'-' or (byte)'+' or (byte)'$' or (byte)' ' or (byte)'\t' or (byte)'.'
            or 0xC2 or 0xE2 // UTF-8 lead bytes for £, ¥, €
            or >= (byte)'0' and <= (byte)'9';

    /// <summary>
    /// Parses numeric attributes: optional whitespace, sign (+/-), currency ($/£/€/¥),
    /// strict thousands separators (1,234.56), decimals, exponent, or trailing %.
    /// Rejects non-finite values and malformed commas like "1,2".
    /// </summary>
    internal static bool TryNumber(ReadOnlySpan<byte> s, out double value)
    {
        value = 0;
        int i = 0, n = s.Length;
        while (i < n && IsSpace(s[i])) i++;
        while (n > i && IsSpace(s[n - 1])) n--;
        if (i >= n) return false;

        bool neg = false, seenSign = false, seenCurrency = false, seenPercent = false;
        if (s[i] is (byte)'-' or (byte)'+')
        {
            seenSign = true;
            neg = s[i] == (byte)'-';
            i++;
        }
        if (TrySkipCurrency(s, ref i))
        {
            seenCurrency = true;
            if (!seenSign && i < n && s[i] is (byte)'-' or (byte)'+')
            {
                seenSign = true;
                neg = s[i] == (byte)'-';
                i++;
            }
            while (i < n && s[i] == (byte)' ') i++;
        }
        if (!seenCurrency && n > i && s[n - 1] == (byte)'%')
        {
            seenPercent = true;
            n--;
        }
        if (i >= n) return false;

        ReadOnlySpan<byte> core = s[i..n];
        if (core.Contains((byte)','))
        {
            // Strict thousands separator check: 1..3 digits, then (, + 3 digits)+, optional (. + 1+ digits).
            int p = 0;
            int lead = 0;
            while (p < core.Length && core[p] is >= (byte)'0' and <= (byte)'9') { p++; lead++; }
            if (lead is < 1 or > 3 || p >= core.Length || core[p] != (byte)',') return false;
            int groups = 0;
            while (p < core.Length && core[p] == (byte)',')
            {
                p++;
                for (int d = 0; d < 3; d++)
                {
                    if (p >= core.Length || core[p] is < (byte)'0' or > (byte)'9') return false;
                    p++;
                }
                groups++;
            }
            if (groups == 0) return false;
            if (p < core.Length)
            {
                if (core[p] != (byte)'.') return false;
                p++;
                int frac = 0;
                while (p < core.Length && core[p] is >= (byte)'0' and <= (byte)'9') { p++; frac++; }
                if (frac == 0) return false;
            }
            if (p != core.Length || core.Length > 64) return false;

            Span<byte> buf = stackalloc byte[65];
            int w = 0;
            if (neg) buf[w++] = (byte)'-';
            for (int k = 0; k < core.Length; k++)
            {
                if (core[k] != (byte)',') buf[w++] = core[k];
            }
            if (!double.TryParse(buf[..w], NumberStyles.Float, CultureInfo.InvariantCulture, out value) || !double.IsFinite(value))
                return false;
            if (value == 0) value = 0;
            return true;
        }

        // Strict float grammar without commas: [digits][.digits][eE[+-]?digits] with at least one digit.
        int q = 0;
        int digitsBefore = 0;
        while (q < core.Length && core[q] is >= (byte)'0' and <= (byte)'9') { q++; digitsBefore++; }
        int digitsAfter = 0;
        if (q < core.Length && core[q] == (byte)'.')
        {
            q++;
            while (q < core.Length && core[q] is >= (byte)'0' and <= (byte)'9') { q++; digitsAfter++; }
            if (digitsBefore == 0 && digitsAfter == 0) return false;
            if (digitsBefore > 0 && digitsAfter == 0) return false;
        }
        else if (digitsBefore == 0)
        {
            return false;
        }
        if (q < core.Length && (core[q] == (byte)'e' || core[q] == (byte)'E'))
        {
            q++;
            if (q < core.Length && core[q] is (byte)'+' or (byte)'-') q++;
            int expDigits = 0;
            while (q < core.Length && core[q] is >= (byte)'0' and <= (byte)'9') { q++; expDigits++; }
            if (expDigits == 0) return false;
        }
        if (q != core.Length) return false;

        if (!seenSign && !seenCurrency && !seenPercent)
        {
            if (!double.TryParse(core, NumberStyles.Float, CultureInfo.InvariantCulture, out value) || !double.IsFinite(value))
                return false;
        }
        else
        {
            if (core.Length > 64) return false;
            Span<byte> buf = stackalloc byte[65];
            int w = 0;
            if (neg) buf[w++] = (byte)'-';
            core.CopyTo(buf[w..]);
            w += core.Length;
            if (!double.TryParse(buf[..w], NumberStyles.Float, CultureInfo.InvariantCulture, out value) || !double.IsFinite(value))
                return false;
        }
        if (value == 0) value = 0;
        return true;
    }

    private static bool TrySkipCurrency(ReadOnlySpan<byte> s, ref int i)
    {
        if (i >= s.Length) return false;
        if (s[i] == (byte)'$') { i++; return true; }
        if (i + 1 < s.Length && s[i] == 0xC2 && (s[i + 1] == 0xA3 || s[i + 1] == 0xA5)) { i += 2; return true; } // £, ¥
        if (i + 2 < s.Length && s[i] == 0xE2 && s[i + 1] == 0x82 && s[i + 2] == 0xAC) { i += 3; return true; } // €
        return false;
    }

    private static bool IsSpace(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r' or (byte)'\f' or (byte)'\v';

    private struct NumberAcc
    {
        public int Count;
        public double Min, Max, Sum, First, Last;
        public long FirstTs, LastTs;
        public int FirstPos, LastPos;

        public void Add(double v, long ts, int pos)
        {
            Count++;
            Sum += v;
            if (v < Min) Min = v;
            if (v > Max) Max = v;
            if (ts < FirstTs) (FirstTs, FirstPos, First) = (ts, pos, v);
            if (ts >= LastTs) (LastTs, LastPos, Last) = (ts, pos, v);
        }
    }

    /// <summary>Per-attribute column accumulator deciding between Float64, Float64WithText, DictString, or Standard.</summary>
    private sealed class AttrColumnAcc
    {
        private readonly List<byte[]> _dict = [];
        private readonly Dictionary<int, List<int>> _dictBuckets = [];
        private readonly ushort[] _codes = new ushort[MaxRows];
        private readonly byte[] _numBits = new byte[(MaxRows + 7) / 8];
        private readonly double[] _numVals = new double[MaxRows];
        private int _nonNull;
        private int _numCount;
        private bool _allStrings = true;
        private bool _allNumeric = true;
        private bool _losslessFloat = true;
        private bool _dictOverflow;
        private double _min = double.MaxValue, _max = double.MinValue;

        public void AddJson()
        {
            _nonNull++;
            _allStrings = false;
            _allNumeric = false;
            _losslessFloat = false;
            _dictOverflow = true;
        }

        public void AddNumeric(int pos, double number, bool lossless, ReadOnlySpan<byte> bytes)
        {
            _nonNull++;
            if (_allNumeric)
            {
                _numBits[pos >> 3] |= (byte)(1 << (pos & 7));
                _numVals[_numCount++] = number;
                if (number < _min) _min = number;
                if (number > _max) _max = number;
                if (!lossless) _losslessFloat = false;
            }
            if (!_dictOverflow && _allStrings)
            {
                TrackDict(pos, bytes);
            }
        }

        public void AddString(int pos, ReadOnlySpan<byte> bytes)
        {
            _nonNull++;
            _allNumeric = false;
            _losslessFloat = false;
            if (!_dictOverflow && _allStrings)
            {
                TrackDict(pos, bytes);
            }
        }

        private void TrackDict(int pos, ReadOnlySpan<byte> bytes)
        {
            int h = HashBytes(bytes);
            if (_dictBuckets.TryGetValue(h, out List<int>? list))
            {
                for (int k = 0; k < list.Count; k++)
                {
                    int id = list[k];
                    if (bytes.SequenceEqual(_dict[id]))
                    {
                        _codes[pos] = (ushort)(id + 1);
                        return;
                    }
                }
            }
            if (_dict.Count >= MaxDictEntries)
            {
                _dictOverflow = true;
                return;
            }
            int newId = _dict.Count;
            _dict.Add(bytes.ToArray());
            if (list is null) _dictBuckets[h] = list = new List<int>(1);
            list.Add(newId);
            _codes[pos] = (ushort)(newId + 1);
        }

        public Fc2AttrColumn Build(int n, ReadOnlySpan<byte> standardBytes)
        {
            if (_allNumeric && _numCount > 0)
            {
                int bitLen = (n + 7) / 8;
                int numLen = bitLen + _numCount * 8;
                if (_losslessFloat)
                {
                    byte[] buf = new byte[numLen];
                    _numBits.AsSpan(0, bitLen).CopyTo(buf);
                    Span<byte> dst = buf.AsSpan(bitLen);
                    for (int i = 0; i < _numCount; i++)
                    {
                        BinaryPrimitives.WriteDoubleLittleEndian(dst.Slice(i * 8, 8), _numVals[i]);
                    }
                    return new Fc2AttrColumn(ColFloat64, buf, _min, _max);
                }
                else
                {
                    byte[] buf = new byte[4 + numLen + standardBytes.Length];
                    BinaryPrimitives.WriteUInt32LittleEndian(buf, (uint)numLen);
                    _numBits.AsSpan(0, bitLen).CopyTo(buf.AsSpan(4));
                    Span<byte> dst = buf.AsSpan(4 + bitLen);
                    for (int i = 0; i < _numCount; i++)
                    {
                        BinaryPrimitives.WriteDoubleLittleEndian(dst.Slice(i * 8, 8), _numVals[i]);
                    }
                    standardBytes.CopyTo(buf.AsSpan(4 + numLen));
                    return new Fc2AttrColumn(ColFloat64WithText, buf, _min, _max);
                }
            }

            if (_allStrings && !_dictOverflow)
            {
                int dictCount = _dict.Count;
                var w = new ByteWriter(64 + dictCount * 24 + n * (dictCount <= 255 ? 1 : 2));
                w.Var((ulong)dictCount);
                for (int d = 0; d < dictCount; d++)
                {
                    w.Str(_dict[d]);
                }
                if (dictCount <= 255)
                {
                    Span<byte> dst = w.GetSpan(n);
                    for (int i = 0; i < n; i++) dst[i] = (byte)_codes[i];
                    w.Advance(n);
                }
                else
                {
                    Span<byte> dst = w.GetSpan(n * 2);
                    for (int i = 0; i < n; i++) BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(i * 2, 2), _codes[i]);
                    w.Advance(n * 2);
                }
                return new Fc2AttrColumn(ColDictString, w.Span.ToArray(), 0, 0);
            }

            return new Fc2AttrColumn(ColStandard, standardBytes.ToArray(), 0, 0);
        }

        public void Clear()
        {
            _dict.Clear();
            _dictBuckets.Clear();
            Array.Clear(_codes);
            Array.Clear(_numBits);
            _nonNull = 0;
            _numCount = 0;
            _allStrings = true;
            _allNumeric = true;
            _losslessFloat = true;
            _dictOverflow = false;
            _min = double.MaxValue;
            _max = double.MinValue;
        }

        private static int HashBytes(ReadOnlySpan<byte> bytes)
        {
            var hc = new HashCode();
            hc.AddBytes(bytes);
            return hc.ToHashCode();
        }
    }
}

