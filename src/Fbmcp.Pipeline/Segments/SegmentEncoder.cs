// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Fbmcp.Config.Model;
using Fbmcp.Native.Fbmp;

namespace Fbmcp.Pipeline.Segments;

/// <summary>A finished segment: its metadata and its columns, not yet compressed.</summary>
internal sealed record EncodedSegment(byte[] Meta, byte[] Columns, int Rows);

/// <summary>
/// Encodes fbmp's records into segments (fbmcp-c docs/segment-format.md): up to 1,000 rows of one file and one UTC day as
/// columns, read straight from fbmp's batches with no string per row and no JSON (docs/performance/segment-encoding.md). An
/// attribute whose text lies inside the raw line is stored as an offset and a length. Alongside the columns it
/// keeps what fbmcp-c stores without decompressing: the time range, each attribute's value set (the skip index,
/// 3.3) and per-minute counts and numbers (the rollups, 2.5). Not thread-safe.
/// </summary>
internal sealed class SegmentEncoder
{
    public const int MaxRows = 1000;
    public const int MaxValueSet = 32;
    private const byte TagNull = 0, TagSlice = 1, TagString = 2, TagJson = 3;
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
        _sets = new List<byte[]?>?[_attrs.Length];
        _first = new int[_attrs.Length];
        _last = new int[_attrs.Length];
        _count = new int[_attrs.Length];
        for (int a = 0; a < _attrs.Length; a++)
        {
            _attrCols[a] = new ByteWriter(16 * 1024);
            _sets[a] = [];
        }
    }

    public IReadOnlyList<string> Attributes => _attrs;

    public int Count { get; private set; }

    /// <summary>Called with every segment as it is finished.</summary>
    public Action<EncodedSegment>? OnSegment { get; set; }

    /// <summary>
    /// Adds record <paramref name="i"/> of <paramref name="batch"/>, closing the segment first when it must.
    /// <paramref name="extra"/> holds derived values for the last attributes (the category names): a null slot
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
            ByteWriter col = _attrCols[a];
            if (a >= extraStart)
            {
                string? derived = extra[a - extraStart];
                if (derived is null)
                {
                    col.Byte(TagNull);
                    if (_sets[a] is { } extraNullSet) Track(a, extraNullSet, default, isNull: true);
                }
                else
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(derived);
                    col.Byte(TagString);
                    col.Str(bytes);
                    if (_sets[a] is { } extraSet) Track(a, extraSet, bytes, isNull: false);
                }
                continue;
            }
            if (_count[a] == 0)
            {
                col.Byte(TagNull);
                if (_sets[a] is { } nullSet) Track(a, nullSet, default, isNull: true);
                continue;
            }
            if (_duplicates == DuplicateAttributes.Array && _count[a] > 1)
            {
                ReadOnlySpan<byte> array = JsonArray(in batch, begin, n, _attrKeys[a]);
                col.Byte(TagJson);
                col.Str(array);
                _sets[a] = null; // JSON values are never named by a tag.
                continue;
            }
            ReadOnlySpan<byte> value = batch.AttrValue(_duplicates == DuplicateAttributes.Last ? _last[a] : _first[a]);
            nint off = value.IsEmpty ? -1 : Unsafe.ByteOffset(ref MemoryMarshal.GetReference(raw), ref MemoryMarshal.GetReference(value));
            if (off < 0 || off + value.Length > raw.Length)
            {
                off = value.IsEmpty ? -1 : raw.IndexOf(value);
            }
            if (off >= 0)
            {
                col.Byte(TagSlice);
                col.Var((ulong)off);
                col.Var((ulong)value.Length);
            }
            else
            {
                col.Byte(TagString);
                col.Str(value);
            }
            if (_sets[a] is { } set) Track(a, set, value, isNull: false);
            if (hasTime && value.Length > 0 && value.Length < 64 && LooksNumeric(value[0]) && TryNumber(value, out double number))
            {
                var nkey = (a, minute);
                ref NumberAcc acc = ref CollectionsMarshal.GetValueRefOrAddDefault(_numbers, nkey, out bool exists);
                if (!exists) acc = new NumberAcc { Min = number, Max = number, FirstTs = ts, FirstPos = pos, First = number, LastTs = ts, LastPos = pos, Last = number };
                acc.Add(number, ts, pos);
            }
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
        var columns = new ByteWriter(_raw.Length + _ts.Length + _line.Length + _flags.Length + _rawLens.Length + _bits.Length + 64
            + _attrCols.Sum(c => c.Length));
        columns.Var((ulong)n);
        columns.Bytes(_bits.Span);
        columns.Bytes(_ts.Span);
        columns.Bytes(_line.Span);
        columns.Bytes(_flags.Span);
        columns.Bytes(_rawLens.Span);
        columns.Bytes(_raw.Span);
        foreach (ByteWriter c in _attrCols) columns.Bytes(c.Span);
        byte[] meta = WriteMeta(_source!, n);
        Reset();
        OnSegment?.Invoke(new EncodedSegment(meta, columns.Span.ToArray(), n));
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

    private static bool LooksNumeric(byte b) => b is (byte)'-' or (byte)' ' or (byte)'\t' or >= (byte)'0' and <= (byte)'9';

    /// <summary>fbmcp-c's rule for a numeric attribute: optional spaces and minus, digits, decimals, exponent.</summary>
    internal static bool TryNumber(ReadOnlySpan<byte> s, out double value)
    {
        value = 0;
        int i = 0, n = s.Length;
        while (i < n && IsSpace(s[i])) i++;
        while (n > i && IsSpace(s[n - 1])) n--;
        int start = i;
        if (i < n && s[i] == '-') i++;
        int digits = i;
        while (i < n && s[i] is >= (byte)'0' and <= (byte)'9') i++;
        if (i == digits) return false;
        if (i < n && s[i] == '.')
        {
            int f = ++i;
            while (i < n && s[i] is >= (byte)'0' and <= (byte)'9') i++;
            if (i == f) return false;
        }
        if (i < n && (s[i] == 'e' || s[i] == 'E'))
        {
            i++;
            if (i < n && (s[i] == '+' || s[i] == '-')) i++;
            int e = i;
            while (i < n && s[i] is >= (byte)'0' and <= (byte)'9') i++;
            if (i == e) return false;
        }
        return i == n && double.TryParse(s[start..n], NumberStyles.Float, CultureInfo.InvariantCulture, out value);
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
}
