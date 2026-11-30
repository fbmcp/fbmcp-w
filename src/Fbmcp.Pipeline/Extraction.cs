// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using Fbmcp.Config.Model;
using Fbmcp.Config.Native;
using Fbmcp.Native.Fbme;
using Fbmcp.Native.Fbmp;

namespace Fbmcp.Pipeline;

/// <summary>Identifies a file across fbme requests: its archive, its inner archive, its path.</summary>
internal readonly record struct FileKey(string Archive, string InnerArchive, string Path)
{
    public static FileKey Of(FbmeFileRecord f) => new(f.SourceFile, f.InnerArchive, f.Path);

    public FileSource Source => new(Archive, InnerArchive, Path);
}

/// <summary>
/// Extracts and parses the run's archives with one of the strategies (docs/plan.md, 2.1),
/// and hands every file's records to the report sink as soon as the file is parsed.
/// </summary>
internal sealed class Extraction
{
    private readonly WorkflowConfig _workflow;
    private readonly FbmeContext _fbme;
    private readonly FbmeCancelToken _cancel;
    private readonly FbmpSession _session;
    private readonly ReportSink _sink;
    private readonly Action<FileResult> _onFile;
    private readonly CancellationToken _ct;
    private readonly string _runDir;
    private readonly Func<string, string> _terminalOf;
    private long _nextSourceId;

    public Extraction(
        WorkflowConfig workflow, FbmeContext fbme, FbmeCancelToken cancel, FbmpSession session,
        ReportSink sink, Action<FileResult> onFile, string runDir, CancellationToken ct, Func<string, string>? terminalOf = null)
    {
        _terminalOf = terminalOf ?? (_ => "");
        _workflow = workflow;
        _fbme = fbme;
        _cancel = cancel;
        _session = session;
        _sink = sink;
        _onFile = onFile;
        _runDir = runDir;
        _ct = ct;
    }

    private ExtractConfig Extract => _workflow.Extract;

    private bool Stopping => _ct.IsCancellationRequested || !_sink.Accepting;

    /// <summary>Runs the configured strategy. Returns fbme's archive records (one per archive).</summary>
    public IReadOnlyList<FbmeFileRecord> Run(IReadOnlyList<string> archives) => Extract.Strategy switch
    {
        ExtractStrategy.Auto => InPlace(archives, fallBackToCallback: true),
        ExtractStrategy.Locations => InPlace(archives, fallBackToCallback: false),
        ExtractStrategy.Callback => Callback(archives, only: null),
        ExtractStrategy.Folder => Folder(archives),
        _ => throw new ArgumentOutOfRangeException(nameof(archives)),
    };

    /// <summary>
    /// The route fbmp can read a located file by, or None if fbme must decode it. Stored files
    /// with a CRC are loaded and checked (Compressed with the stored codec) unless
    /// <paramref name="skipCrcCheck"/>; only then are they read zero-copy (Ranges), unchecked.
    /// </summary>
    internal static FileRoute InPlaceRoute(FbmeFileRecord f, bool skipCrcCheck) => f.LocationKind switch
    {
        FbmeLocationKind.PhysicalRaw when !skipCrcCheck && f.Crc32 != 0 && f.Ranges.Count == 1 => FileRoute.Compressed,
        FbmeLocationKind.PhysicalRaw or FbmeLocationKind.PhysicalExtents when f.Ranges.Count > 0 || f.UncompressedSize == 0 => FileRoute.Ranges,
        FbmeLocationKind.PhysicalCompressed when f.Method == FbmeMethod.Deflate && f.Ranges.Count == 1 => FileRoute.Compressed,
        _ => FileRoute.None,
    };

    private List<FbmeFileRecord> InPlace(IReadOnlyList<string> archives, bool fallBackToCallback)
    {
        FbmeRequest request = NativeMapping.ToFbmeRequest(Extract, archives, FbmeOutputMode.Locations);
        using FbmeManifest m = _fbme.Extract(request, cancel: _cancel);
        var decodeLater = new HashSet<FileKey>();

        foreach (FbmeFileRecord f in m.Files)
        {
            if (Stopping)
            {
                _onFile(Failed(f, FileRoute.None, "not parsed: the run stopped"));
                continue;
            }
            if (!f.Ok)
            {
                _onFile(Failed(f, FileRoute.None, null));
                continue;
            }
            FileRoute route = InPlaceRoute(f, Extract.Callback.SkipCrcCheck);
            if (route == FileRoute.None)
            {
                if (fallBackToCallback)
                {
                    decodeLater.Add(FileKey.Of(f));
                }
                else
                {
                    _onFile(Failed(f, FileRoute.None,
                        $"{f.Method} data in a {f.LocationKind} location cannot be read in place; use strategy auto or callback"));
                }
                continue;
            }

            ulong id = NextId();
            using FbmpResults results = route == FileRoute.Ranges
                ? _session.ParseRanges(f.SourceFile, f.Ranges.Select(r => (r.Offset, r.Length)).ToList(), id)
                : _session.ParseCompressed(f.SourceFile, f.Ranges[0].Offset, f.Ranges[0].Length,
                    f.LocationKind == FbmeLocationKind.PhysicalRaw ? FbmpCodec.Stored : FbmpCodec.Deflate,
                    f.UncompressedSize, Extract.Callback.SkipCrcCheck ? 0 : f.Crc32, id);
            string? sha = _workflow.Audit.HashFiles ? HashInPlace(f, route) : null;
            Report(f, route, results, sha);
        }

        List<FbmeFileRecord> archiveRecords = m.Records.Where(r => r.Type == FbmeRecordType.Archive).ToList();
        if (decodeLater.Count > 0 && !Stopping)
        {
            var withFiles = archives.Where(a => decodeLater.Any(k => k.Archive == a)).ToList();
            Callback(withFiles, decodeLater);
        }
        return archiveRecords;
    }

    private List<FbmeFileRecord> Callback(IReadOnlyList<string> archives, HashSet<FileKey>? only)
    {
        FbmeRequest request = NativeMapping.ToFbmeRequest(Extract, archives, FbmeOutputMode.Callback);
        var streams = new ConcurrentDictionary<FileKey, StreamState>();
        try
        {
            using FbmeManifest m = _fbme.Extract(request, (in FbmeChunk c) => OnChunk(in c, only, streams), _cancel);

            foreach (FbmeFileRecord f in m.Files)
            {
                FileKey key = FileKey.Of(f);
                if (only is not null && !only.Contains(key))
                {
                    continue; // Parsed in place already.
                }
                if (streams.TryGetValue(key, out StreamState? state) && state.Reported)
                {
                    continue;
                }
                state?.Stream.Abort();
                _onFile(Failed(f, FileRoute.Stream,
                    !f.Ok ? null
                    : Stopping ? "not parsed: the run stopped"
                    : "fbme did not deliver the whole file"));
            }
            return m.Records.Where(r => r.Type == FbmeRecordType.Archive).ToList();
        }
        finally
        {
            foreach (StreamState s in streams.Values)
            {
                s.Dispose();
            }
        }
    }

    private FbmeCallbackAction OnChunk(in FbmeChunk c, HashSet<FileKey>? only, ConcurrentDictionary<FileKey, StreamState> streams)
    {
        if (Stopping)
        {
            return FbmeCallbackAction.StopAll;
        }
        var key = new FileKey(c.SourceFile, c.InnerArchive, c.Path);
        if (only is not null && !only.Contains(key))
        {
            return FbmeCallbackAction.SkipRestOfFile;
        }

        StreamState state = streams.GetOrAdd(key, k => new StreamState(_session.OpenStream(k.Path, NextId())));
        lock (state)
        {
            if (state.Reported)
            {
                return FbmeCallbackAction.SkipRestOfFile;
            }
            state.Sha.AppendData(c.Data);
            FbmpAction action = state.Stream.Feed(c.Data, c.Offset, c.Last);

            // fbmp may stop reading early (max records, sorted input past the range): the file is done then too.
            if (c.Last || action != FbmpAction.Continue)
            {
                state.Reported = true;
                FbmeFileRecord record = c.GetRecord();
                using FbmpResults results = state.Stream.Finish();
                string? sha = c.Last ? Convert.ToHexStringLower(state.Sha.GetHashAndReset()) : null;
                if (!Report(record, FileRoute.Stream, results, sha))
                {
                    return FbmeCallbackAction.StopAll;
                }
            }
            return action switch
            {
                FbmpAction.Continue => FbmeCallbackAction.Continue,
                FbmpAction.SkipRestOfInput => FbmeCallbackAction.SkipRestOfFile,
                FbmpAction.StopGroup => FbmeCallbackAction.StopArchive,
                _ => FbmeCallbackAction.StopAll,
            };
        }
    }

    private List<FbmeFileRecord> Folder(IReadOnlyList<string> archives)
    {
        string outDir = Path.Combine(_runDir, "extracted");
        try
        {
            FbmeRequest request = NativeMapping.ToFbmeRequest(Extract, archives, FbmeOutputMode.Folder, outDir);
            using FbmeManifest m = _fbme.Extract(request, cancel: _cancel);
            foreach (FbmeFileRecord f in m.Files)
            {
                if (Stopping)
                {
                    _onFile(Failed(f, FileRoute.None, "not parsed: the run stopped"));
                    continue;
                }
                if (!f.Ok || f.DiskPath.Length == 0)
                {
                    _onFile(Failed(f, FileRoute.File, f.Ok ? "fbme did not write the file" : null));
                    continue;
                }
                string sha = InputGuard.Sha256(f.DiskPath);
                using FbmpResults results = _session.ParseFile(f.DiskPath, NextId());
                Report(f, FileRoute.File, results, sha);
            }
            return m.Records.Where(r => r.Type == FbmeRecordType.Archive).ToList();
        }
        finally
        {
            // Extracted files are not kept (Q12); their hashes are in the results.
            if (Directory.Exists(outDir))
            {
                Directory.Delete(outDir, recursive: true);
            }
        }
    }

    /// <summary>Sends a parsed file to the report and records its result. False if the report stopped.</summary>
    private bool Report(FbmeFileRecord f, FileRoute route, FbmpResults results, string? sha)
    {
        // fbmp reports a bad input (for example a CRC mismatch) in the input's status, while the
        // overall status can stay Ok, so both are checked.
        IReadOnlyList<FbmpInputStats> inputs = results.Inputs;
        FbmpInputStats? input = inputs.Count > 0 ? inputs[0] : null;
        FbmpStatus status = results.Status != FbmpStatus.Ok ? results.Status : input?.Status ?? FbmpStatus.Ok;
        bool written = status == FbmpStatus.Ok && _sink.Write(results, FileKey.Of(f).Source with { Terminal = _terminalOf(f.SourceFile) });
        _onFile(new FileResult
        {
            Archive = f.SourceFile,
            InnerArchive = f.InnerArchive,
            Path = f.Path,
            Size = f.UncompressedSize,
            Crc32 = f.Crc32,
            Method = f.Method.ToString(),
            Route = route,
            Sha256 = sha,
            ExtractStatus = f.Status.ToString(),
            ParseStatus = status.ToString(),
            Bytes = input?.Bytes ?? 0,
            RecordsSeen = input?.Seen ?? 0,
            RecordsMatched = input?.Matched ?? 0,
            RecordsMalformed = input?.Malformed ?? 0,
            BytesSkipped = input?.BytesSkipped ?? 0,
            Error = status != FbmpStatus.Ok ? $"fbmp: {status}"
                : !written ? "not reported: the report stopped"
                : null,
        });
        return written;
    }

    private static FileResult Failed(FbmeFileRecord f, FileRoute route, string? error) => new()
    {
        Archive = f.SourceFile,
        InnerArchive = f.InnerArchive,
        Path = f.Path,
        Size = f.UncompressedSize,
        Crc32 = f.Crc32,
        Method = f.Method.ToString(),
        Route = route,
        ExtractStatus = f.Status.ToString(),
        Error = error ?? $"fbme: {f.Status}",
    };

    private ulong NextId() => (ulong)Interlocked.Increment(ref _nextSourceId);

    /// <summary>SHA-256 of a file read in place, for audit.hashFiles. Reads the bytes a second time.</summary>
    internal static string HashInPlace(FbmeFileRecord f, FileRoute route)
    {
        using FileStream fs = File.OpenRead(f.SourceFile);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 16];
        if (route == FileRoute.Ranges)
        {
            foreach (FbmeByteRange r in f.Ranges)
            {
                fs.Position = (long)r.Offset;
                ulong left = r.Length;
                while (left > 0)
                {
                    int n = fs.Read(buffer, 0, (int)Math.Min((ulong)buffer.Length, left));
                    if (n == 0) throw new EndOfStreamException($"{f.SourceFile}: range ends past the file");
                    sha.AppendData(buffer, 0, n);
                    left -= (ulong)n;
                }
            }
        }
        else if (f.LocationKind == FbmeLocationKind.PhysicalRaw)
        {
            return HashInPlace(f, FileRoute.Ranges);
        }
        else
        {
            fs.Position = (long)f.Ranges[0].Offset;
            using var deflate = new DeflateStream(new BoundedStream(fs, (long)f.Ranges[0].Length), CompressionMode.Decompress);
            int n;
            while ((n = deflate.Read(buffer, 0, buffer.Length)) > 0)
            {
                sha.AppendData(buffer, 0, n);
            }
        }
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    private sealed class StreamState(FbmpStream stream) : IDisposable
    {
        public FbmpStream Stream { get; } = stream;
        public IncrementalHash Sha { get; } = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public bool Reported { get; set; }

        public void Dispose()
        {
            Stream.Dispose();
            Sha.Dispose();
        }
    }

    /// <summary>Reads at most <c>length</c> bytes of the inner stream, from its current position.</summary>
    private sealed class BoundedStream(Stream inner, long length) : Stream
    {
        private long _left = length;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_left <= 0) return 0;
            int n = inner.Read(buffer, offset, (int)Math.Min(count, _left));
            _left -= n;
            return n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
