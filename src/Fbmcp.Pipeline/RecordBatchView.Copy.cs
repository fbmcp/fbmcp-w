// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Runtime.InteropServices;

namespace Fbmcp.Pipeline;

internal readonly unsafe partial struct RecordBatchView
{
    /// <summary>
    /// Copies the batch into <paramref name="into"/> and returns a view of the copy, valid until
    /// <paramref name="into"/> is reused or disposed. A streamed batch (fbma, fbmq) lives only for its callback; the
    /// copy lets it be written after the callback returned (<see cref="BatchRelay"/>).
    /// </summary>
    public RecordBatchView CopyTo(BatchCopy into)
    {
        int n = _count;
        // The attribute rows a record points at, and how far into the heap and the input its texts reach.
        nuint attrs = 0, heapEnd = 0, baseEnd = 0;
        void Reach(uint offset, uint length)
        {
            if (length == 0) return;
            nuint end = (nuint)(offset & ~OwnedBit) + length;
            if ((offset & OwnedBit) != 0)
            {
                if (end > heapEnd) heapEnd = end;
            }
            else if (end > baseEnd)
            {
                baseEnd = end;
            }
        }
        for (int i = 0; i < n; i++)
        {
            if (_raw != null) Reach(_raw[2 * i], _raw[2 * i + 1]);
            if (_attrBegin == null || _attrCount == null) continue;
            nuint begin = _attrBegin[i], end = begin + _attrCount[i];
            if (end > attrs) attrs = end;
            if (_attributes == null) continue;
            for (nuint a = begin; a < end; a++)
            {
                Reach(_attributes[4 * a], _attributes[4 * a + 1]);
                Reach(_attributes[4 * a + 2], _attributes[4 * a + 3]);
            }
        }

        nuint count = (nuint)n;
        nuint words = _probes == null ? 0 : (nuint)_probeWords;
        // Each column at an 8-byte boundary.
        static nuint Align(nuint size) => (size + 7) & ~(nuint)7;
        nuint total = Align(count * 8) + Align(count * 2) + Align(count) + Align(count * 8) + Align(count * 8)
                      + Align(count * 8) + Align(count * 4) + Align(count * 4) + Align(attrs * 16)
                      + Align(count * 8) + Align(count * words * 8) + Align(heapEnd) + Align(baseEnd);
        byte* at = into.Reserve(total);

        T* Take<T>(T* src, nuint items) where T : unmanaged
        {
            if (src == null) return null;
            nuint size = items * (nuint)sizeof(T);
            var dst = (T*)at;
            if (size > 0) NativeMemory.Copy(src, dst, size);
            at += Align(size);
            return dst;
        }
        long* timestamps = Take(_timestamps, count);
        ushort* timeFlags = Take(_timeFlags, count);
        byte* recordFlags = Take(_recordFlags, count);
        uint* raw = Take(_raw, count * 2);
        ulong* byteOffsets = Take(_byteOffsets, count);
        ulong* lineNumbers = Take(_lineNumbers, count);
        uint* attrBegin = Take(_attrBegin, count);
        uint* attrCount = Take(_attrCount, count);
        uint* attributes = Take(_attributes, attrs * 4);
        ulong* tags = Take(_tags, count);
        ulong* probes = Take(_probes, count * words);
        byte* heap = Take(_heap, heapEnd);
        byte* @base = Take(_base, baseEnd);
        into.Used = total;
        return new RecordBatchView(count, _inputIndex, timestamps, timeFlags, recordFlags, raw, byteOffsets, lineNumbers,
            attrBegin, attrCount, attributes, @base, heap, tags, probes, _probeWords);
    }
}

/// <summary>Native memory that holds one copied batch (<see cref="RecordBatchView.CopyTo"/>), reused batch after batch.</summary>
internal sealed unsafe class BatchCopy : IDisposable
{
    private byte* _block;
    private nuint _capacity;

    /// <summary>The bytes the current copy takes.</summary>
    public nuint Used { get; set; }

    /// <summary>Room for <paramref name="size"/> bytes; what was there before is gone.</summary>
    public byte* Reserve(nuint size)
    {
        if (size > _capacity || _block == null)
        {
            NativeMemory.Free(_block);
            _block = null;
            _capacity = Math.Max(size, 64);
            _block = (byte*)NativeMemory.Alloc(_capacity);
        }
        Used = 0;
        return _block;
    }

    public void Dispose()
    {
        NativeMemory.Free(_block);
        _block = null;
        _capacity = 0;
    }
}
