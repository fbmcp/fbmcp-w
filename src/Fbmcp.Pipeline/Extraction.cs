// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Threading.Channels;
using Fbmcp.Config.Model;
using Fbmcp.Config.Native;
using Fbme;
using Fbmp;

namespace Fbmcp.Pipeline;

/// <summary>
/// fbme reports archive paths with forward slashes on every platform. fbmcp-w keeps them as
/// Path.GetFullPath gives them (backslashes on Windows), so the two compare equal.
/// </summary>
internal static class ArchivePath
{
    public static string Local(string fbmePath) =>
        System.IO.Path.DirectorySeparatorChar == '\\' ? fbmePath.Replace('/', '\\') : fbmePath;
}

/// <summary>Identifies a file across fbme requests: its archive, its inner archive, its path.</summary>
internal readonly record struct FileKey(string Archive, string InnerArchive, string Path)
{
    public static FileKey Of(FbmeFileRecord f) => new(ArchivePath.Local(f.SourceFile), f.InnerArchive, f.Path);

    public FileSource Source => new(Archive, InnerArchive, Path);
}

/// <summary>
/// Extracts and parses the run's archives with one of the strategies (docs/features/extraction.md),
/// and hands every file's records to the report sink as soon as the file is parsed.
/// </summary>
internal sealed class Extraction
{
    private readonly WorkflowConfig _workflow;
    private readonly FbmeContext? _fbme;
    private readonly FbmeCancelToken _cancel;
    private readonly FbmpSession _session;
    private readonly ReportSink _sink;
    private readonly Action<FileResult> _onFile;
    private readonly CancellationToken _ct;
    private readonly string _runDir;
    private readonly Func<string, string> _terminalOf;
    private long _nextSourceId;

    public Extraction(
        WorkflowConfig workflow, FbmeContext? fbme, FbmeCancelToken cancel, FbmpSession session,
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

    private FbmeContext Fbme => _fbme ?? throw new InvalidOperationException($"extract.kind {Extract.Kind} is not read by fbme");

    /// <summary>Runs the configured strategy. Returns fbme's archive records (one per archive).</summary>
    public IReadOnlyList<FbmeFileRecord> Run(IReadOnlyList<string> archives) => Extract.Kind switch
    {
        ArchiveKind.File => PlainFiles(archives),
        ArchiveKind.Xlsx => Workbooks(archives),
        _ => Extract.Strategy switch
        {
            ExtractStrategy.Auto => InPlace(archives, fallBackToCallback: true),
            ExtractStrategy.Locations => InPlace(archives, fallBackToCallback: false),
            ExtractStrategy.Callback => Callback(archives, only: null),
            ExtractStrategy.Folder => Folder(archives),
            _ => throw new ArgumentOutOfRangeException(nameof(archives)),
        },
    };

    /// <summary>
    /// The record a plain input stands for: no archive around it, so the input is its own archive
    /// and <paramref name="path"/> (the file name, or a workbook's sheet name) is the file in it.
    /// </summary>
    internal static FbmeFileRecord InputRecord(string input, string path, ulong size) => new()
    {
        Type = FbmeRecordType.File,
        SourceFile = input,
        Path = path,
        Name = path,
        UncompressedSize = size,
        CompressedSize = size,
        Method = FbmeMethod.Stored,
        Status = FbmeStatus.Ok,
    };

    /// <summary>extract.kind file: each input is one file, parsed from disk as it is (or streamed when skipRows > 0).</summary>
    private List<FbmeFileRecord> PlainFiles(IReadOnlyList<string> inputs)
    {
        int skipRows = _workflow.Extract.SkipRows;
        foreach (string input in inputs)
        {
            ulong fileLen = (ulong)new FileInfo(input).Length;
            FbmeFileRecord f = InputRecord(input, Path.GetFileName(input), fileLen);
            if (Stopping)
            {
                _onFile(Failed(f, FileRoute.None, "not parsed: the run stopped"));
                continue;
            }
            if (skipRows <= 0)
            {
                string? sha = _workflow.Audit.HashFiles ? InputGuard.Sha256(input) : null;
                using FbmpResults results = _session.ParseFile(input, NextId());
                Report(f, FileRoute.File, results, sha);
                continue;
            }
            StreamPlainFileSkipRows(input, f, skipRows);
        }
        return [];
    }

    private void StreamPlainFileSkipRows(string input, FbmeFileRecord f, int skipRows)
    {
        using FbmpStream stream = _session.OpenStream(Path.GetFileName(input), NextId());
        using var sha = _workflow.Audit.HashFiles ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        byte[] buf = new byte[256 * 1024];
        ulong offset = 0;
        int remainingSkip = skipRows;
        bool stopped = false;
        using (var fs = File.OpenRead(input))
        {
            int read;
            while (!stopped && (read = fs.Read(buf, 0, buf.Length)) > 0)
            {
                sha?.AppendData(buf.AsSpan(0, read));
                int start = 0;
                while (remainingSkip > 0 && start < read)
                {
                    int nl = Array.IndexOf(buf, (byte)'\n', start, read - start);
                    if (nl < 0)
                    {
                        start = read;
                        break;
                    }
                    start = nl + 1;
                    remainingSkip--;
                }
                if (start < read)
                {
                    ReadOnlySpan<byte> slice = buf.AsSpan(start, read - start);
                    FbmpAction action = stream.Feed(slice, offset, last: false);
                    offset += (ulong)slice.Length;
                    stopped = action != FbmpAction.Continue || Stopping;
                }
            }
        }
        if (!stopped) stream.Feed([], offset, last: true);
        using FbmpResults results = stream.Finish();
        Report(f, FileRoute.Stream, results, sha is not null ? Convert.ToHexStringLower(sha.GetHashAndReset()) : null);
    }

    /// <summary>
    /// extract.kind xlsx: each selected sheet of each workbook is written as CSV and streamed to
    /// fbmp. Every sheet is one file, named after the sheet.
    /// </summary>
    private List<FbmeFileRecord> Workbooks(IReadOnlyList<string> inputs)
    {
        foreach (string input in inputs)
        {
            XlsxWorkbook book;
            try
            {
                book = XlsxWorkbook.Open(input, _workflow.Parse.DecimalComma());
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or System.Xml.XmlException)
            {
                _onFile(Failed(InputRecord(input, Path.GetFileName(input), 0), FileRoute.None, $"xlsx: {ex.Message}"));
                continue;
            }
            using var bookScope = book;
            foreach (XlsxSheet sheet in book.Sheets.Where(s => SheetSelected(s.Name)))
            {
                if (Stopping)
                {
                    _onFile(Failed(InputRecord(input, sheet.Name, 0), FileRoute.None, "not parsed: the run stopped"));
                    continue;
                }
                using FbmpStream stream = _session.OpenStream(sheet.Name, NextId());
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                ulong offset = 0;
                bool stopped = false;
                string? error = null;
                try
                {
                    book.WriteCsv(sheet, chunk =>
                    {
                        if (stopped) return false;
                        if (_workflow.Audit.HashFiles) sha.AppendData(chunk.Span);
                        FbmpAction action = stream.Feed(chunk.Span, offset, last: false);
                        offset += (ulong)chunk.Length;
                        stopped = action != FbmpAction.Continue || Stopping;
                        return !stopped;
                    }, _workflow.Extract.SkipRows);
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or System.Xml.XmlException)
                {
                    error = $"xlsx: {ex.Message}";
                }
                if (error is not null)
                {
                    stream.Abort();
                    _onFile(Failed(InputRecord(input, sheet.Name, offset), FileRoute.Stream, error));
                    continue;
                }
                if (!stopped)
                {
                    stream.Feed([], offset, last: true);
                }
                using FbmpResults results = stream.Finish();
                Report(InputRecord(input, sheet.Name, offset), FileRoute.Stream, results,
                    _workflow.Audit.HashFiles ? Convert.ToHexStringLower(sha.GetHashAndReset()) : null);
            }
        }
        return [];
    }

    private bool SheetSelected(string name) => SheetSelected(Extract, name);

    /// <summary>True when <c>extract.sheets</c> picks the sheet <paramref name="name"/> (empty picks every sheet).</summary>
    internal static bool SheetSelected(ExtractConfig extract, string name) => extract.Sheets.Count == 0
        || extract.Sheets.Any(g => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(g, name, ignoreCase: true));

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
        const int maxBatchFiles = 64;
        const ulong maxBatchBytes = 64UL << 20;

        FbmeRequest request = NativeMapping.ToFbmeRequest(Extract, archives, FbmeOutputMode.Locations);
        using FbmeManifest m = Fbme.Extract(request, cancel: _cancel);
        var decodeLater = new HashSet<FileKey>();

        var pendingFiles = new List<(FbmeFileRecord Record, FileRoute Route)>(maxBatchFiles);
        var pendingInputs = new List<FbmpInputDesc>(maxBatchFiles);
        ulong pendingBytes = 0;
        string? pendingArchive = null;

        void FlushBatch()
        {
            if (pendingFiles.Count == 0)
            {
                return;
            }
            if (Stopping)
            {
                foreach ((FbmeFileRecord pf, _) in pendingFiles)
                {
                    _onFile(Failed(pf, FileRoute.None, "not parsed: the run stopped"));
                }
                pendingFiles.Clear();
                pendingInputs.Clear();
                pendingBytes = 0;
                pendingArchive = null;
                return;
            }

            using FbmpResults results = _session.ParseInputs(pendingInputs);
            int batchCount = results.BatchCount;
            var batchesByInput = new List<RecordBatchView>?[pendingFiles.Count];
            for (int b = 0; b < batchCount; b++)
            {
                RecordBatchView view = RecordBatchView.Of(results.GetBatch(b));
                int idx = (int)view.InputIndex;
                if ((uint)idx < (uint)batchesByInput.Length)
                {
                    (batchesByInput[idx] ??= []).Add(view);
                }
            }

            IReadOnlyList<FbmpInputStats> inputStats = results.Inputs;
            FbmpStatus overallStatus = results.Status;
            for (int i = 0; i < pendingFiles.Count; i++)
            {
                (FbmeFileRecord pf, FileRoute route) = pendingFiles[i];
                if (Stopping)
                {
                    _onFile(Failed(pf, FileRoute.None, "not parsed: the run stopped"));
                    continue;
                }
                string? sha = _workflow.Audit.HashFiles ? HashInPlace(pf, route) : null;
                FbmpInputStats? input = i < inputStats.Count ? inputStats[i] : null;
                IReadOnlyList<RecordBatchView> fileBatches = (IReadOnlyList<RecordBatchView>?)batchesByInput[i] ?? [];
                ReportInput(pf, route, results, overallStatus, fileBatches, input, sha);
            }

            pendingFiles.Clear();
            pendingInputs.Clear();
            pendingBytes = 0;
            pendingArchive = null;
        }

        foreach (FbmeFileRecord f in m.Files)
        {
            if (Stopping)
            {
                FlushBatch();
                _onFile(Failed(f, FileRoute.None, "not parsed: the run stopped"));
                continue;
            }
            if (!f.Ok)
            {
                FlushBatch();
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
                    FlushBatch();
                    _onFile(Failed(f, FileRoute.None,
                        $"{f.Method} data in a {f.LocationKind} location cannot be read in place; use strategy auto or callback"));
                }
                continue;
            }

            // Flush at archive boundaries or when the bounded batch limit is reached so memory stays
            // bounded while fbmp reuses MappingCache and parallelizes small inner files across P-cores.
            if (pendingFiles.Count > 0 &&
                (pendingArchive != f.SourceFile ||
                 pendingFiles.Count >= maxBatchFiles ||
                 pendingBytes + f.UncompressedSize > maxBatchBytes))
            {
                FlushBatch();
                if (Stopping)
                {
                    _onFile(Failed(f, FileRoute.None, "not parsed: the run stopped"));
                    continue;
                }
            }

            ulong id = NextId();
            FbmpInputDesc desc = route == FileRoute.Ranges
                ? FbmpInputDesc.FromRanges(f.SourceFile, f.Ranges.Select(r => (r.Offset, r.Length)).ToList(), id)
                : FbmpInputDesc.Compressed(
                    f.SourceFile, f.Ranges[0].Offset, f.Ranges[0].Length,
                    f.LocationKind == FbmeLocationKind.PhysicalRaw ? FbmpCodec.Stored : FbmpCodec.Deflate,
                    f.UncompressedSize, Extract.Callback.SkipCrcCheck ? 0 : f.Crc32, id);

            pendingFiles.Add((f, route));
            pendingInputs.Add(desc);
            pendingBytes += f.UncompressedSize;
            pendingArchive = f.SourceFile;

            if (pendingFiles.Count >= maxBatchFiles || pendingBytes >= maxBatchBytes)
            {
                FlushBatch();
            }
        }

        FlushBatch();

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
            using var reportQueue = new CallbackReportQueue(this, _ct);
            using FbmeManifest m = Fbme.Extract(request, (in FbmeChunk c) => OnChunk(in c, only, streams, reportQueue), _cancel);

            // Drain all queued reports before checking missing files or returning, so every file's
            // _onFile callback and ReportSink.Write complete before ReportSink.Complete().
            reportQueue.CompleteAndWait();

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
                    : Stopping || reportQueue.IsStopped ? "not parsed: the run stopped"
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

    private FbmeCallbackAction OnChunk(
        in FbmeChunk c, HashSet<FileKey>? only, ConcurrentDictionary<FileKey, StreamState> streams,
        CallbackReportQueue reportQueue)
    {
        if (Stopping || reportQueue.IsStopped)
        {
            return FbmeCallbackAction.StopAll;
        }
        var key = new FileKey(ArchivePath.Local(c.SourceFile), c.InnerArchive, c.Path);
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
            // Hashing every decoded byte cost 6.7 µs per stored row; only audit.hashFiles asks for it.
            if (_workflow.Audit.HashFiles) state.Sha.AppendData(c.Data);
            FbmpAction action = state.Stream.Feed(c.Data, c.Offset, c.Last);

            // fbmp may stop reading early (max records, sorted input past the range): the file is done then too.
            if (c.Last || action != FbmpAction.Continue)
            {
                state.Reported = true;
                FbmeFileRecord record = c.GetRecord();
                FbmpResults results = state.Stream.Finish();
                string? sha = c.Last && _workflow.Audit.HashFiles ? Convert.ToHexStringLower(state.Sha.GetHashAndReset()) : null;
                if (!reportQueue.TryEnqueue(record, results, sha))
                {
                    state.Reported = false;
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
            using FbmeManifest m = Fbme.Extract(request, cancel: _cancel);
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
            // Extracted files are not kept; their hashes are in the results.
            if (Directory.Exists(outDir))
            {
                Directory.Delete(outDir, recursive: true);
            }
        }
    }

    /// <summary>Sends a parsed file to the report and records its result. False if the report stopped.</summary>
    private bool Report(FbmeFileRecord f, FileRoute route, FbmpResults results, string? sha)
    {
        IReadOnlyList<FbmpInputStats> inputs = results.Inputs;
        FbmpInputStats? input = inputs.Count > 0 ? inputs[0] : null;
        return ReportInput(f, route, results, results.Status, batches: null, input, sha);
    }

    /// <summary>Sends one input's parsed batches to the report and records its result. False if the report stopped.</summary>
    private bool ReportInput(
        FbmeFileRecord f, FileRoute route, FbmpResults results, FbmpStatus overallStatus,
        IReadOnlyList<RecordBatchView>? batches, FbmpInputStats? input, string? sha)
    {
        // fbmp reports a bad input (for example a CRC mismatch) in the input's status, while the
        // overall status can stay Ok, so both are checked.
        FbmpStatus status = overallStatus != FbmpStatus.Ok ? overallStatus : input?.Status ?? FbmpStatus.Ok;
        FileSource source = FileKey.Of(f).Source with { Terminal = _terminalOf(ArchivePath.Local(f.SourceFile)) };
        bool written = status == FbmpStatus.Ok && _sink.Write(results, batches ?? RecordBatchView.All(results), source);
        _onFile(new FileResult
        {
            Archive = ArchivePath.Local(f.SourceFile),
            InnerArchive = f.InnerArchive,
            Path = f.Path,
            Size = f.UncompressedSize,
            Crc32 = f.Crc32,
            Method = f.Method.ToString(),
            Route = route,
            Sha256 = sha,
            ExtractStatus = f.Status.ToString(),
            ExtractStatusDetail = f.Ok ? null : f.StatusDetail,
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

    internal static FileResult Failed(FbmeFileRecord f, FileRoute route, string? error) => new()
    {
        Archive = ArchivePath.Local(f.SourceFile),
        InnerArchive = f.InnerArchive,
        Path = f.Path,
        Size = f.UncompressedSize,
        Crc32 = f.Crc32,
        Method = f.Method.ToString(),
        Route = route,
        ExtractStatus = f.Status.ToString(),
        ExtractStatusDetail = f.Ok ? null : f.StatusDetail,
        Error = error ?? FbmeError(f),
    };

    /// <summary>fbme's status with its detail, and what the detail means where fbme documents it.</summary>
    internal static string FbmeError(FbmeFileRecord f)
    {
        string? meaning = f.Status == FbmeStatus.LimitExceeded ? f.StatusDetail switch
        {
            0 => "too many entries in the archive",
            1 => "the file's data overlaps another file's",
            2 => "the file is too big to deliver whole; set extract.callback.chunked or raise extract.context.memoryBudgetMb",
            3 => "the compression ratio is too high",
            4 => "the request's total output limit was reached",
            5 => "the inner archive is too big to decode into memory; raise extract.context.memoryBudgetMb",
            _ => null,
        } : null;
        return meaning is null
            ? $"fbme: {f.Status} (detail {f.StatusDetail})"
            : $"fbme: {f.Status} (detail {f.StatusDetail}: {meaning})";
    }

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

    private readonly record struct PendingReport(FbmeFileRecord Record, FbmpResults Results, string? Sha);

    /// <summary>
    /// Bounded single-reader queue between <see cref="OnChunk"/> and <see cref="Report"/> so fbme+fbmp
    /// decode and parse the next file while NdjsonRecordWriter+fbmdr encode and stream the current one.
    /// Owns every enqueued <see cref="FbmpResults"/> and guarantees disposal on normal completion, stop, or error.
    /// </summary>
    private sealed class CallbackReportQueue : IDisposable
    {
        private readonly Extraction _owner;
        private readonly Channel<PendingReport> _channel = Channel.CreateBounded<PendingReport>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
        private readonly CancellationTokenSource _stopCts;
        private readonly Task _consumer;
        private bool _stopped;
        private bool _completed;

        public CallbackReportQueue(Extraction owner, CancellationToken ct)
        {
            _owner = owner;
            _stopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _consumer = Task.Run(ConsumeAsync, CancellationToken.None);
        }

        public bool IsStopped => Volatile.Read(ref _stopped) || _stopCts.IsCancellationRequested;

        public bool TryEnqueue(FbmeFileRecord record, FbmpResults results, string? sha)
        {
            var item = new PendingReport(record, results, sha);
            if (IsStopped)
            {
                results.Dispose();
                return false;
            }
            if (_channel.Writer.TryWrite(item))
            {
                return true;
            }
            try
            {
                _channel.Writer.WriteAsync(item, _stopCts.Token).AsTask().GetAwaiter().GetResult();
                return true;
            }
            catch (OperationCanceledException)
            {
                results.Dispose();
                return false;
            }
            catch (ChannelClosedException)
            {
                results.Dispose();
                return false;
            }
        }

        public void CompleteAndWait()
        {
            _completed = true;
            _channel.Writer.TryComplete();
            try
            {
                _consumer.GetAwaiter().GetResult();
            }
            finally
            {
                DrainAndDispose();
            }
        }

        public void Dispose()
        {
            if (!_completed)
            {
                _completed = true;
                _channel.Writer.TryComplete();
                try
                {
                    _consumer.GetAwaiter().GetResult();
                }
                catch
                {
                    // Unwinding after an extraction error: preserve the primary exception.
                }
            }
            DrainAndDispose();
            _stopCts.Dispose();
        }

        private async Task ConsumeAsync()
        {
            try
            {
                await foreach (PendingReport item in _channel.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    using FbmpResults results = item.Results;
                    if (_owner.Stopping || Volatile.Read(ref _stopped))
                    {
                        _owner._onFile(Failed(item.Record, FileRoute.Stream, "not reported: the report stopped"));
                        continue;
                    }
                    if (!_owner.Report(item.Record, FileRoute.Stream, results, item.Sha))
                    {
                        SignalStop();
                    }
                }
            }
            catch
            {
                SignalStop();
                DrainAndDispose();
                throw;
            }
        }

        private void SignalStop()
        {
            Volatile.Write(ref _stopped, true);
            try
            {
                _stopCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void DrainAndDispose()
        {
            while (_channel.Reader.TryRead(out PendingReport leftover))
            {
                leftover.Results.Dispose();
            }
        }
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
