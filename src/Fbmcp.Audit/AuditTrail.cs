// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Fbmcp.Audit;

/// <summary>
/// The append-only audit trail (docs/features/audit-trail.md). Layout of the audit folder:
/// <list type="bullet">
/// <item><c>&lt;yyyy-MM-dd&gt;.ndjson</c>: one file per UTC day, one entry per line, chained across files.</item>
/// <item><c>head.json</c>: the last entry's seq and hash, signed. It shows when lines were cut off the end.</item>
/// <item><c>runs/&lt;runId&gt;.files.ndjson</c>: the per-file results of a run; its hash is in the main trail.</item>
/// <item><c>.lock</c>: held while an entry is appended, so several processes can share the folder.</item>
/// </list>
/// Every append is flushed to the disk before it returns. If the trail looks tampered with,
/// appends fail (<see cref="AuditException"/>) instead of extending a broken chain.
/// </summary>
public sealed class AuditTrail
{
    internal const string HeadFile = "head.json";
    internal const string LockFile = ".lock";
    internal const string RunsFolder = "runs";
    internal const string DayPattern = "????-??-??.ndjson";

    private readonly byte[]? _key;
    private readonly TimeProvider _time;
    private readonly object _gate = new();

    /// <param name="hmacKey">The signing key, or null for an unsigned trail (audit.allowUnsigned).</param>
    public AuditTrail(string directory, byte[]? hmacKey, string actor, string host, TimeProvider? time = null)
    {
        Directory = Path.GetFullPath(directory);
        _key = hmacKey is { Length: > 0 } ? hmacKey : null;
        Actor = actor;
        Host = host;
        _time = time ?? TimeProvider.System;
        PrivateDirectory.Create(Directory);
    }

    public string Directory { get; }
    public string Actor { get; }
    public string Host { get; }
    public bool IsSigned => _key is not null;

    /// <summary>The key from a config value (the resolved <c>audit.hmacKey</c>).</summary>
    public static byte[]? KeyFrom(string? value) => string.IsNullOrEmpty(value) ? null : Encoding.UTF8.GetBytes(value);

    /// <summary>Appends one entry and returns it. Thread-safe and safe across processes.</summary>
    public AuditEntry Append(string type, JsonObject data, string? runId = null, string? actor = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(type);
        ArgumentNullException.ThrowIfNull(data);
        lock (_gate)
        {
            using FileStream lockFile = AcquireLock();
            (long seq, string hash) = ReadTail();
            DateTimeOffset now = _time.GetUtcNow();
            AuditEntry entry = new AuditEntry
            {
                Seq = seq + 1,
                Time = now,
                Type = type,
                RunId = runId,
                Actor = actor ?? Actor,
                Host = Host,
                Data = (JsonObject)data.DeepClone(),
                PrevHash = hash,
            }.Seal(_key);

            string file = Path.Combine(Directory, DayFileName(now));
            try
            {
                using (var fs = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.Read))
                {
                    byte[] line = Encoding.UTF8.GetBytes(entry.ToLine() + "\n");
                    fs.Write(line);
                    fs.Flush(flushToDisk: true);
                }
                WriteHead(entry);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new AuditException($"Cannot write the audit trail in '{Directory}': {ex.Message}", ex);
            }
            return entry;
        }
    }

    /// <summary>Opens the per-file list of a run. Close it to get the hash for the main trail.</summary>
    public RunFileWriter OpenRunFile(string runId)
    {
        if (runId.Length == 0 || runId.Any(c => !char.IsAsciiLetterOrDigit(c)))
        {
            throw new ArgumentException("A run id has letters and digits only.", nameof(runId));
        }
        string dir = Path.Combine(Directory, RunsFolder);
        PrivateDirectory.Create(dir);
        return new RunFileWriter(Path.Combine(dir, runId + ".files.ndjson"), Path.Combine(RunsFolder, runId + ".files.ndjson"));
    }

    internal static string DayFileName(DateTimeOffset time) =>
        time.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".ndjson";

    /// <summary>The day files, oldest first.</summary>
    internal static IReadOnlyList<string> DayFiles(string directory) =>
        System.IO.Directory.Exists(directory)
            ? [.. System.IO.Directory.EnumerateFiles(directory, DayPattern).Order(StringComparer.Ordinal)]
            : [];

    /// <summary>
    /// The seq and hash to chain the next entry to. The last line on disk is the truth;
    /// head.json must not be ahead of it (that means lines were removed from the end).
    /// </summary>
    private (long Seq, string Hash) ReadTail()
    {
        AuditEntry? last = null;
        IReadOnlyList<string> files = DayFiles(Directory);
        for (int i = files.Count - 1; i >= 0 && last is null; i--)
        {
            string? line = LastLine(files[i]);
            if (line is not null)
            {
                try
                {
                    last = AuditEntry.Parse(line);
                }
                catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException or InvalidOperationException)
                {
                    throw new AuditException($"The last line of '{files[i]}' is not an audit entry; run 'fbmcp audit verify'.", ex);
                }
            }
        }

        Head? head = ReadHead();
        if (head is not null)
        {
            if (_key is not null && head.Mac is not null && !HeadMacOk(head))
            {
                throw new AuditException($"'{HeadFile}' does not carry a valid signature; run 'fbmcp audit verify'.");
            }
            if (last is null || head.Seq > last.Seq)
            {
                throw new AuditException(
                    $"The audit trail ends at seq {last?.Seq ?? 0}, but {HeadFile} says {head.Seq}: entries were removed. Run 'fbmcp audit verify'.");
            }
            if (head.Seq == last.Seq && head.Hash != last.Hash)
            {
                throw new AuditException($"The last audit entry does not match {HeadFile}; run 'fbmcp audit verify'.");
            }
        }
        return last is null ? (0, AuditEntry.Genesis) : (last.Seq, last.Hash);
    }

    /// <summary>The last non-empty line of a file, read from its end.</summary>
    internal static string? LastLine(string file)
    {
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        long end = fs.Length;
        if (end == 0) return null;
        var bytes = new List<byte>();
        var one = new byte[1];
        long pos = end - 1;
        // Skip trailing newlines.
        while (pos >= 0)
        {
            fs.Position = pos;
            fs.ReadExactly(one);
            if (one[0] != (byte)'\n' && one[0] != (byte)'\r') break;
            pos--;
        }
        long lineEnd = pos;
        while (pos >= 0)
        {
            fs.Position = pos;
            fs.ReadExactly(one);
            if (one[0] == (byte)'\n') break;
            pos--;
        }
        if (lineEnd < 0) return null;
        int length = (int)(lineEnd - pos);
        var buffer = new byte[length];
        fs.Position = pos + 1;
        fs.ReadExactly(buffer);
        return Encoding.UTF8.GetString(buffer);
    }

    private FileStream AcquireLock()
    {
        string path = Path.Combine(Directory, LockFile);
        DateTime giveUp = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < giveUp)
            {
                Thread.Sleep(Random.Shared.Next(5, 25));
            }
            catch (IOException ex)
            {
                throw new AuditException($"Another process holds the audit lock '{path}' for more than 30 seconds.", ex);
            }
        }
    }

    internal sealed record Head(long Seq, string Hash, string? Mac);

    private Head? ReadHead()
    {
        Head? head = ReadHead(Directory, out string? error);
        return error is null ? head : throw new AuditException($"{error}; run 'fbmcp audit verify'.");
    }

    internal static Head? ReadHead(string directory, out string? error)
    {
        error = null;
        string path = Path.Combine(directory, HeadFile);
        if (!File.Exists(path)) return null;
        try
        {
            var o = (JsonObject)JsonNode.Parse(File.ReadAllText(path))!;
            return new Head(o["seq"]!.GetValue<long>(), o["hash"]!.GetValue<string>(), o["mac"]?.GetValue<string>());
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or NullReferenceException or InvalidCastException)
        {
            error = $"{HeadFile} is damaged: {ex.Message}";
            return null;
        }
    }

    private bool HeadMacOk(Head head) => HeadMacOk(head, _key!);

    internal static bool HeadMacOk(Head head, byte[] key) =>
        head.Mac is not null && CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(head.Mac), HMACSHA256.HashData(key, HeadBytes(head.Seq, head.Hash)));

    private static byte[] HeadBytes(long seq, string hash) =>
        Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"head:{seq}:{hash}"));

    private void WriteHead(AuditEntry entry)
    {
        var o = new JsonObject { ["seq"] = entry.Seq, ["hash"] = entry.Hash, ["time"] = entry.Body()["time"]!.DeepClone() };
        if (_key is not null)
        {
            o["mac"] = Convert.ToHexStringLower(HMACSHA256.HashData(_key, HeadBytes(entry.Seq, entry.Hash)));
        }
        string path = Path.Combine(Directory, HeadFile);
        string temp = path + ".tmp";
        using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(Encoding.UTF8.GetBytes(o.ToJsonString() + "\n"));
            fs.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }
}

/// <summary>
/// The per-file results of one run, one JSON object per line. They can be many, so they live
/// outside the main trail; <see cref="Close"/> returns the hash the main trail records.
/// </summary>
public sealed class RunFileWriter : IDisposable
{
    private readonly FileStream _file;
    private readonly IncrementalHash _sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly object _gate = new();
    private bool _closed;

    internal RunFileWriter(string path, string relativePath)
    {
        RelativePath = relativePath.Replace('\\', '/');
        _file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
    }

    /// <summary>The path relative to the audit folder, as recorded in the main trail.</summary>
    public string RelativePath { get; }

    public long Lines { get; private set; }

    /// <summary>Appends one line. Thread-safe.</summary>
    public void Append(JsonObject line)
    {
        ArgumentNullException.ThrowIfNull(line);
        byte[] bytes = Encoding.UTF8.GetBytes(AuditEntry.Sort(line)!.ToJsonString() + "\n");
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            _file.Write(bytes);
            _sha.AppendData(bytes);
            Lines++;
        }
    }

    /// <summary>Flushes to the disk and returns the file's SHA-256.</summary>
    public string Close()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            _closed = true;
            _file.Flush(flushToDisk: true);
            _file.Dispose();
            string hash = Convert.ToHexStringLower(_sha.GetHashAndReset());
            _sha.Dispose();
            return hash;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _file.Dispose();
            _sha.Dispose();
        }
    }
}
