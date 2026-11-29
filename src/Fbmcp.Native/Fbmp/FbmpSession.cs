// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers;

namespace Fbmcp.Native.Fbmp;

/// <summary>Session options. Every field of <c>fbmp_options</c>; defaults are fbmp's own.</summary>
public sealed record FbmpSessionOptions
{
    public bool CopyStrings { get; init; }
    public bool LineNumbers { get; init; } = true;
    public bool Multiline { get; init; } = true;
    public bool KeepMalformed { get; init; }
    public bool AssumeSorted { get; init; }

    /// <summary>0 means the current year.</summary>
    public int DefaultYear { get; init; }

    /// <summary>0 means no limit.</summary>
    public ulong MaxRecords { get; init; }

    public FbmpEncoding Encoding { get; init; }
}

/// <summary>
/// A parser, a compiled filter and options. Build it once and reuse it for any number of
/// inputs and streams, from any number of threads.
/// </summary>
public sealed unsafe class FbmpSession : IDisposable
{
    internal FbmpSessionHandle Handle { get; }

    // Kept so the context outlives the session.
    private readonly FbmpContext _context;

    /// <param name="parser">A parser name: lines, pattern, jsonl, syslog, logfmt, csv, or a plugin's.</param>
    /// <param name="settings">The parser's settings, as key/value pairs (for example "pattern").</param>
    public FbmpSession(
        FbmpContext context,
        string parser,
        IReadOnlyDictionary<string, string>? settings = null,
        FbmpFilter? filter = null,
        FbmpSessionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrEmpty(parser);
        _context = context;

        using var arena = new Utf8Arena();
        var pairs = new List<string>();
        foreach (var (key, value) in settings ?? new Dictionary<string, string>())
        {
            pairs.Add(key);
            pairs.Add(value);
        }
        byte** config = arena.StrArray(pairs, out _);

        FbmpOptionsNative native;
        FbmpNative.fbmp_options_init(&native);
        if (options is not null)
        {
            native.CopyStrings = options.CopyStrings ? 1 : 0;
            native.LineNumbers = options.LineNumbers ? 1 : 0;
            native.Multiline = options.Multiline ? 1 : 0;
            native.KeepMalformed = options.KeepMalformed ? 1 : 0;
            native.AssumeSorted = options.AssumeSorted ? 1 : 0;
            native.DefaultYear = options.DefaultYear;
            native.MaxRecords = options.MaxRecords;
            native.Encoding = (int)options.Encoding;
        }

        nint filterRaw = 0;
        if (filter is not null)
        {
            ObjectDisposedException.ThrowIf(filter.Handle.IsClosed, filter);
            filterRaw = filter.Handle.DangerousGetHandle();
        }

        int status = FbmpNative.fbmp_session_create(
            context.Handle.DangerousGetHandle(), arena.Str(parser), config, (nuint)(pairs.Count / 2),
            filterRaw, &native, out nint session);
        GC.KeepAlive(filter);
        if (status != 0)
        {
            throw new FbmpException((FbmpStatus)status, $"Cannot create a '{parser}' session");
        }
        Handle = HandleExtensions.Wrap<FbmpSessionHandle>(session);
    }

    /// <summary>True if a parser type of that name is registered.</summary>
    public static bool ParserExists(string name)
    {
        using var arena = new Utf8Arena();
        return FbmpNative.fbmp_parser_exists(arena.Str(name)) != 0;
    }

    public FbmpResults ParseFile(string path, ulong sourceId = 0)
    {
        using var arena = new Utf8Arena();
        return Wrap(FbmpNative.fbmp_session_parse_file(Raw, arena.Str(path), sourceId), "parse_file");
    }

    /// <summary>Parses several files; each file's input index is its position in the list.</summary>
    public FbmpResults ParseFiles(IReadOnlyList<string> paths)
    {
        using var arena = new Utf8Arena();
        byte** p = arena.StrArray(paths, out nuint count);
        return Wrap(FbmpNative.fbmp_session_parse_files(Raw, p, count), "parse_files");
    }

    /// <summary>Parses bytes in memory. The memory stays pinned while the results live.</summary>
    public FbmpResults ParseMemory(string name, ReadOnlyMemory<byte> data, ulong sourceId = 0)
    {
        using var arena = new Utf8Arena();
        MemoryHandle pin = data.Pin();
        try
        {
            nint r = FbmpNative.fbmp_session_parse_memory(Raw, arena.Str(name), pin.Pointer, (nuint)data.Length, sourceId);
            return Wrap(r, "parse_memory", pin);
        }
        catch
        {
            pin.Dispose();
            throw;
        }
    }

    /// <summary>Parses byte ranges of a file (for example stored files in an archive), read in place.</summary>
    public FbmpResults ParseRanges(string archivePath, IReadOnlyList<(ulong Offset, ulong Length)> ranges, ulong sourceId = 0)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        using var arena = new Utf8Arena();
        var offsets = new ulong[ranges.Count];
        var lengths = new ulong[ranges.Count];
        for (int i = 0; i < ranges.Count; i++)
        {
            (offsets[i], lengths[i]) = ranges[i];
        }
        fixed (ulong* o = offsets)
        fixed (ulong* l = lengths)
        {
            return Wrap(
                FbmpNative.fbmp_session_parse_ranges(Raw, arena.Str(archivePath), o, l, (nuint)ranges.Count, sourceId),
                "parse_ranges");
        }
    }

    /// <summary>Parses one compressed range of a file. A crc32 of 0 skips the check.</summary>
    public FbmpResults ParseCompressed(
        string archivePath, ulong offset, ulong length, FbmpCodec codec, ulong uncompressedSize, uint crc32, ulong sourceId = 0)
    {
        using var arena = new Utf8Arena();
        return Wrap(
            FbmpNative.fbmp_session_parse_compressed(
                Raw, arena.Str(archivePath), offset, length, (int)codec, uncompressedSize, crc32, sourceId),
            "parse_compressed");
    }

    /// <summary>Opens a stream: one input fed piece by piece, on one thread at a time.</summary>
    public FbmpStream OpenStream(string name, ulong sourceId = 0)
    {
        using var arena = new Utf8Arena();
        nint st = FbmpNative.fbmp_stream_open(Raw, arena.Str(name), sourceId);
        if (st == 0)
        {
            throw new FbmpException(FbmpStatus.OutOfMemory, "fbmp_stream_open failed");
        }
        return new FbmpStream(this, HandleExtensions.Wrap<FbmpStreamHandle>(st));
    }

    private nint Raw
    {
        get
        {
            ObjectDisposedException.ThrowIf(Handle.IsClosed, this);
            return Handle.DangerousGetHandle();
        }
    }

    internal FbmpResults Wrap(nint results, string what, MemoryHandle pin = default)
    {
        if (results == 0)
        {
            throw new FbmpException(FbmpStatus.InvalidArgument, $"fbmp_session_{what} returned no results");
        }
        return new FbmpResults(HandleExtensions.Wrap<FbmpResultsHandle>(results), this, pin);
    }

    public void Dispose()
    {
        Handle.Dispose();
        GC.KeepAlive(_context);
    }
}
