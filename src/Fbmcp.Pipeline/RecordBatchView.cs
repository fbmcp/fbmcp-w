// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using Fbma;
using Fbmp;
using Fbmq;

namespace Fbmcp.Pipeline;

/// <summary>
/// One columnar batch of records, whichever native library produced it: fbmp (files), fbma (APIs) or fbmq
/// (databases). They share one column layout, so the view holds the raw column pointers. Everything after parsing
/// (segments, the fbmdr bridge, summaries, categories, measures, rules and the sandbox) reads records only through
/// this view (docs/features/record-batches.md).
/// </summary>
/// <remarks>
/// A plain struct with inlined members, so reading a column costs the same as reading the native view.
/// Valid only while the owner of the native batch is alive and not disposed; a batch handed to a streaming
/// callback (fbma, fbmq) only during that call.
/// </remarks>
internal readonly unsafe partial struct RecordBatchView
{
    private const uint OwnedBit = 0x8000_0000u;

    private readonly int _count;
    private readonly uint _inputIndex;
    private readonly long* _timestamps;
    private readonly ushort* _timeFlags;
    private readonly byte* _recordFlags;
    private readonly uint* _raw;
    private readonly ulong* _byteOffsets;
    private readonly ulong* _lineNumbers;
    private readonly uint* _attrBegin;
    private readonly uint* _attrCount;
    private readonly uint* _attributes;
    private readonly byte* _base;
    private readonly byte* _heap;
    private readonly ulong* _tags;
    private readonly ulong* _probes;
    private readonly int _probeWords;

    private RecordBatchView(
        nuint count, uint inputIndex, long* timestamps, ushort* timeFlags, byte* recordFlags, uint* raw, ulong* byteOffsets,
        ulong* lineNumbers, uint* attrBegin, uint* attrCount, uint* attributes, byte* @base, byte* heap, ulong* tags,
        ulong* probes, int probeWords)
    {
        _count = checked((int)count);
        _inputIndex = inputIndex;
        _timestamps = timestamps;
        _timeFlags = timeFlags;
        _recordFlags = recordFlags;
        _raw = raw;
        _byteOffsets = byteOffsets;
        _lineNumbers = lineNumbers;
        _attrBegin = attrBegin;
        _attrCount = attrCount;
        _attributes = attributes;
        _base = @base;
        _heap = heap;
        _tags = tags;
        _probes = probes;
        _probeWords = probes == null ? 0 : probeWords;
    }

    /// <summary>A view of one fbmp batch.</summary>
    public static RecordBatchView Of(FbmpBatchView batch)
    {
        FbmpBatchColumns c = batch.Columns;
        return new(c.Count, c.InputIndex, c.TimestampsNs, c.TimeFlags, c.RecordFlags, c.Raw, c.ByteOffsets, c.LineNumbers,
            c.AttrBegin, c.AttrCount, c.Attributes, c.Base, c.Heap, c.Tags, c.Probes, c.ProbeWords);
    }

    /// <summary>A view of one fbma batch.</summary>
    public static RecordBatchView Of(FbmaBatchView batch)
    {
        FbmaBatchColumns c = batch.Columns;
        return new(c.Count, c.InputIndex, c.TimestampsNs, c.TimeFlags, c.RecordFlags, c.Raw, c.ByteOffsets, c.LineNumbers,
            c.AttrBegin, c.AttrCount, c.Attributes, c.Base, c.Heap, c.Tags, c.Probes, c.ProbeWords);
    }

    /// <summary>A view of one fbmq batch.</summary>
    public static RecordBatchView Of(FbmqBatchView batch)
    {
        FbmqBatchColumns c = batch.Columns;
        return new(c.Count, c.InputIndex, c.TimestampsNs, c.TimeFlags, c.RecordFlags, c.Raw, c.ByteOffsets, c.LineNumbers,
            c.AttrBegin, c.AttrCount, c.Attributes, c.Base, c.Heap, c.Tags, c.Probes, c.ProbeWords);
    }

    /// <summary>Every batch of <paramref name="results"/>, in order.</summary>
    public static RecordBatchView[] All(FbmpResults results)
    {
        int count = results.BatchCount;
        var batches = new RecordBatchView[count];
        for (int b = 0; b < count; b++)
        {
            batches[b] = Of(results.GetBatch(b));
        }
        return batches;
    }

    public int Count => _count;

    /// <summary>Which input of the request the batch belongs to.</summary>
    public uint InputIndex => _inputIndex;

    /// <summary>True when the session has match tags, so <see cref="TagMask"/> reads a column.</summary>
    public bool HasTags => _tags != null;

    /// <summary>Which filters record <paramref name="i"/> passed: bit 0 the filter, bit k tag k - 1. 1 without tags.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong TagMask(int i) => _tags == null ? 1UL : _tags[i];

    /// <summary>Explain sessions only: the probe words per record (0 otherwise).</summary>
    public int ProbeWords => _probeWords;

    /// <summary>Explain sessions only: did record <paramref name="i"/> pass probe <paramref name="k"/>?</summary>
    public bool ProbePassed(int i, int k)
    {
        if (_probes == null || k < 0 || k / 64 >= _probeWords || (uint)i >= (uint)_count)
        {
            return false;
        }
        return ((_probes[(long)i * _probeWords + k / 64] >> (k % 64)) & 1) != 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long TimestampNs(int i) => _timestamps[i];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort TimeFlags(int i) => _timeFlags[i];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasTime(int i) => (_timeFlags[i] & 1) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte Flags(int i) => _recordFlags[i];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong ByteOffset(int i) => _byteOffsets[i];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong LineNumber(int i) => _lineNumbers[i];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<byte> Raw(int i) => Resolve(_raw[2 * i], _raw[2 * i + 1]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int AttrBegin(int i) => (int)_attrBegin[i];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int AttrCount(int i) => (int)_attrCount[i];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<byte> AttrKey(int attrIdx) => Resolve(_attributes[4 * attrIdx], _attributes[4 * attrIdx + 1]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<byte> AttrValue(int attrIdx) => Resolve(_attributes[4 * attrIdx + 2], _attributes[4 * attrIdx + 3]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ReadOnlySpan<byte> Resolve(uint offset, uint length)
    {
        if (length == 0)
        {
            return default;
        }
        byte* buf = (offset & OwnedBit) != 0 ? _heap : _base;
        return buf == null ? default : new ReadOnlySpan<byte>(buf + (offset & ~OwnedBit), checked((int)length));
    }
}
