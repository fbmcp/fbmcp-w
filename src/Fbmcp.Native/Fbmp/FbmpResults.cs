// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Collections;

namespace Fbmcp.Native.Fbmp;

/// <summary>Counters of one input.</summary>
public sealed record FbmpInputStats(
    FbmpStatus Status, ulong Bytes, ulong Seen, ulong Matched, ulong Malformed, ulong BytesSkipped);

/// <summary>
/// The records of a parse, in input order, plus per-input counters. Record text points into
/// native memory and is valid only until the results are disposed.
/// </summary>
public sealed unsafe class FbmpResults : IDisposable, IEnumerable<FbmpRecord>
{
    private readonly FbmpResultsHandle _handle;
    private readonly FbmpSession _session;
    private MemoryHandle _pin;

    internal FbmpResults(FbmpResultsHandle handle, FbmpSession session, MemoryHandle pin)
    {
        _handle = handle;
        _session = session;
        _pin = pin;
    }

    /// <summary>The overall status. Results are returned on errors too.</summary>
    public FbmpStatus Status => (FbmpStatus)FbmpNative.fbmp_results_status(Raw);

    public int Count => checked((int)FbmpNative.fbmp_results_count(Raw));

    public FbmpRecord this[int index]
    {
        get
        {
            if ((uint)index >= (uint)Count)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }
            FbmpRecordNative native;
            int status = FbmpNative.fbmp_results_get(Raw, (nuint)index, &native);
            if (status != 0)
            {
                throw new FbmpException((FbmpStatus)status, "fbmp_results_get failed");
            }
            return new FbmpRecord(this, index, native);
        }
    }

    /// <summary>Counters for every input, in input order.</summary>
    public IReadOnlyList<FbmpInputStats> Inputs
    {
        get
        {
            nint r = Raw;
            int n = checked((int)FbmpNative.fbmp_results_input_count(r));
            var list = new FbmpInputStats[n];
            for (int i = 0; i < n; i++)
            {
                nuint u = (nuint)i;
                list[i] = new FbmpInputStats(
                    (FbmpStatus)FbmpNative.fbmp_results_input_status(r, u),
                    FbmpNative.fbmp_results_input_bytes(r, u),
                    FbmpNative.fbmp_results_input_seen(r, u),
                    FbmpNative.fbmp_results_input_matched(r, u),
                    FbmpNative.fbmp_results_input_malformed(r, u),
                    FbmpNative.fbmp_results_input_bytes_skipped(r, u));
            }
            return list;
        }
    }

    internal nint Raw
    {
        get
        {
            ObjectDisposedException.ThrowIf(_handle.IsClosed, this);
            return _handle.DangerousGetHandle();
        }
    }

    public IEnumerator<FbmpRecord> GetEnumerator()
    {
        int n = Count;
        for (int i = 0; i < n; i++)
        {
            yield return this[i];
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public void Dispose()
    {
        _handle.Dispose();
        _pin.Dispose();
        _pin = default;
        GC.KeepAlive(_session);
    }
}

/// <summary>One key/value attribute of a record. Valid while its results live.</summary>
public readonly ref struct FbmpKeyValue
{
    internal FbmpKeyValue(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
    {
        Key = key;
        Value = value;
    }

    public ReadOnlySpan<byte> Key { get; }
    public ReadOnlySpan<byte> Value { get; }

    public string KeyString => System.Text.Encoding.UTF8.GetString(Key);
    public string ValueString => System.Text.Encoding.UTF8.GetString(Value);
}

/// <summary>A view of one record. Its text is valid while its results live.</summary>
public readonly unsafe struct FbmpRecord
{
    private readonly FbmpResults _results;
    private readonly int _index;
    private readonly FbmpRecordNative _native;

    internal FbmpRecord(FbmpResults results, int index, FbmpRecordNative native)
    {
        _results = results;
        _index = index;
        _native = native;
    }

    /// <summary>Nanoseconds since 1970 (UTC). Meaningful only when <see cref="HasTime"/>.</summary>
    public long TimestampNs => _native.TimestampNs;

    /// <summary>fbmp::TimeFlags. Bit 0: the record has a time.</summary>
    public ushort TimeFlags => _native.TimeFlags;

    public bool HasTime => (_native.TimeFlags & 1) != 0;

    /// <summary>fbmp::RecordFlags: malformed or truncated.</summary>
    public byte Flags => _native.Flags;

    public ulong ByteOffset => _native.ByteOffset;
    public ulong LineNumber => _native.LineNumber;
    public uint InputIndex => _native.InputIndex;
    public int AttributeCount => (int)_native.AttributeCount;

    /// <summary>The record as written.</summary>
    public ReadOnlySpan<byte> Raw
    {
        get
        {
            _ = _results.Raw; // Throws when the results were disposed.
            return _native.Raw.Span;
        }
    }

    public string RawString => System.Text.Encoding.UTF8.GetString(Raw);

    public FbmpKeyValue GetAttribute(int attribute)
    {
        if ((uint)attribute >= _native.AttributeCount)
        {
            throw new ArgumentOutOfRangeException(nameof(attribute));
        }
        FbmpStrNative key, value;
        int status = FbmpNative.fbmp_results_attribute(_results.Raw, (nuint)_index, (nuint)attribute, &key, &value);
        if (status != 0)
        {
            throw new FbmpException((FbmpStatus)status, "fbmp_results_attribute failed");
        }
        return new FbmpKeyValue(key.Span, value.Span);
    }

    /// <summary>The first value of attribute <paramref name="key"/>, or "" if the parser did not write it.</summary>
    public string GetString(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        Span<byte> want = stackalloc byte[System.Text.Encoding.UTF8.GetMaxByteCount(key.Length)];
        want = want[..System.Text.Encoding.UTF8.GetBytes(key, want)];
        for (int a = 0; a < AttributeCount; a++)
        {
            FbmpKeyValue attr = GetAttribute(a);
            if (attr.Key.SequenceEqual(want))
            {
                return attr.ValueString;
            }
        }
        return "";
    }
}
