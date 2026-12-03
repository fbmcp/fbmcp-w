// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Reflection;
using System.Runtime.InteropServices;

namespace Fbmcp.Native;

/// <summary>
/// The system's libzstd, which compresses segments before they leave the agent (fbmcp-c docs/segment-format.md).
/// Loaded through <see cref="NativeLibraries"/>'s resolver; runtime packages ship only the versioned file name.
/// </summary>
public static unsafe partial class Zstd
{
    internal const string Library = "zstd";

    // The resolver is registered by NativeLibraries' static constructor.
    static Zstd() => _ = NativeLibraries.RuntimeIdentifier;

    private static readonly string[] Candidates =
        ["libzstd.so.1", "libzstd.so", "libzstd.1.dylib", "/opt/homebrew/lib/libzstd.1.dylib", "/usr/local/lib/libzstd.1.dylib", "libzstd.dll", "zstd.dll"];

    internal static nint Load(Assembly assembly, DllImportSearchPath? searchPath)
    {
        foreach (string candidate in Candidates)
        {
            if (NativeLibrary.TryLoad(candidate, assembly, searchPath, out nint handle)) return handle;
        }
        return 0;
    }

    [LibraryImport(Library, EntryPoint = "ZSTD_compressBound")]
    private static partial nuint CompressBound(nuint srcSize);

    [LibraryImport(Library, EntryPoint = "ZSTD_compress")]
    private static partial nuint CompressNative(byte* dst, nuint dstCapacity, byte* src, nuint srcSize, int level);

    [LibraryImport(Library, EntryPoint = "ZSTD_decompress")]
    private static partial nuint DecompressNative(byte* dst, nuint dstCapacity, byte* src, nuint srcSize);

    [LibraryImport(Library, EntryPoint = "ZSTD_isError")]
    private static partial uint IsError(nuint code);

    /// <summary>The most bytes <see cref="Compress"/> can write for <paramref name="size"/> input bytes.</summary>
    public static int Bound(int size) => checked((int)CompressBound((nuint)size));

    /// <summary>Compresses into <paramref name="destination"/> (at least <see cref="Bound"/> bytes); returns the bytes written.</summary>
    public static int Compress(ReadOnlySpan<byte> source, Span<byte> destination, int level = 1)
    {
        nuint n;
        fixed (byte* s = source)
        fixed (byte* d = destination)
        {
            n = CompressNative(d, (nuint)destination.Length, s, (nuint)source.Length, level);
        }
        if (IsError(n) != 0) throw new InvalidOperationException("zstd could not compress a segment.");
        return (int)n;
    }

    /// <summary>Decompresses into <paramref name="destination"/>, which must be exactly the original size.</summary>
    public static void Decompress(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        nuint n;
        fixed (byte* s = source)
        fixed (byte* d = destination)
        {
            n = DecompressNative(d, (nuint)destination.Length, s, (nuint)source.Length);
        }
        if (IsError(n) != 0 || n != (nuint)destination.Length) throw new InvalidDataException("A segment does not decompress to its stated size.");
    }
}
