// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;

namespace Fbmcp.Pipeline.Segments;

/// <summary>A growing byte buffer with LEB128 varints: the segment format's integer encoding (fbmcp-c docs/segment-format.md).</summary>
internal sealed class ByteWriter(int capacity = 4096)
{
    private byte[] _buf = new byte[Math.Max(16, capacity)];

    public int Length { get; private set; }

    public ReadOnlySpan<byte> Span => _buf.AsSpan(0, Length);

    public int Capacity => _buf.Length;

    public void Clear() => Length = 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Ensure(int more)
    {
        if (Length + more > _buf.Length) Array.Resize(ref _buf, Math.Max(_buf.Length * 2, Length + more));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Byte(byte b)
    {
        Ensure(1);
        _buf[Length++] = b;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Var(ulong v)
    {
        Ensure(10);
        byte[] b = _buf;
        int i = Length;
        while (v >= 0x80)
        {
            b[i++] = (byte)(v | 0x80);
            v >>= 7;
        }
        b[i++] = (byte)v;
        Length = i;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Zig(long v) => Var((ulong)((v << 1) ^ (v >> 63)));

    public void U32(uint v)
    {
        Ensure(4);
        BinaryPrimitives.WriteUInt32LittleEndian(_buf.AsSpan(Length), v);
        Length += 4;
    }

    public int ReserveU32()
    {
        Ensure(4);
        int at = Length;
        Length += 4;
        return at;
    }

    public void PatchU32(int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(_buf.AsSpan(at), v);

    public void F64(double v)
    {
        Ensure(8);
        BinaryPrimitives.WriteDoubleLittleEndian(_buf.AsSpan(Length), v);
        Length += 8;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Bytes(ReadOnlySpan<byte> s)
    {
        Ensure(s.Length);
        s.CopyTo(_buf.AsSpan(Length));
        Length += s.Length;
    }

    public void Str(ReadOnlySpan<byte> s)
    {
        Var((ulong)s.Length);
        Bytes(s);
    }

    public void Str(string s)
    {
        int n = Encoding.UTF8.GetByteCount(s);
        Var((ulong)n);
        Ensure(n);
        Encoding.UTF8.GetBytes(s, _buf.AsSpan(Length));
        Length += n;
    }

    /// <summary>Room for <paramref name="size"/> bytes at the end, committed with <see cref="Advance"/>.</summary>
    public Span<byte> GetSpan(int size)
    {
        Ensure(size);
        return _buf.AsSpan(Length, size);
    }

    public void Advance(int n) => Length += n;
}
