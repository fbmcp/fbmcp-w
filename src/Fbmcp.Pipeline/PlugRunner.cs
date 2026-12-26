// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;

namespace Fbmcp.Pipeline;

/// <summary>What fbmcp-w writes to a plug's standard input: one JSON document (docs/features/plugs.md).</summary>
public sealed record PlugRequest
{
    public const int CurrentProtocol = 1;

    public int Protocol { get; init; } = CurrentProtocol;
    public string Workflow { get; init; } = "";
    public IReadOnlyDictionary<string, string> Settings { get; init; } = new Dictionary<string, string>();

    /// <summary>The cursor of the last run that succeeded, or null: fetch from the beginning.</summary>
    public string? Cursor { get; init; }

    /// <summary>Where the plug writes its files. Empty at the start and deleted after the run.</summary>
    public string OutDir { get; init; } = "";

    /// <summary>A folder kept between runs, for downloads a "more" run goes on with. It may be gone at any time.</summary>
    public string StateDir { get; init; } = "";

    public IReadOnlyList<string> AllowedHosts { get; init; } = [];
    public string? Proxy { get; init; }
    public string? ProxyAuthorization { get; init; }
}

/// <summary>What a plug writes to its standard output: one JSON document.</summary>
public sealed record PlugReply
{
    /// <summary>ready, more (run again at once), nothing (no new data) or failed.</summary>
    public string Status { get; init; } = "";

    /// <summary>The CSV files to report, in order, relative to the output folder.</summary>
    public IReadOnlyList<string> Files { get; init; } = [];

    /// <summary>The records in all files, checked against what fbmp reads.</summary>
    public long Rows { get; init; }

    /// <summary>The files as the website gave them, relative to the output folder: kept in the backup.</summary>
    public IReadOnlyList<string> Originals { get; init; } = [];

    /// <summary>The cursor for the next run. Required unless the plug failed.</summary>
    public string? Cursor { get; init; }

    /// <summary>Why it failed, or a note for the run.</summary>
    public string? Message { get; init; }

    public uint Requests { get; init; }
    public ulong Bytes { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PlugRequest))]
[JsonSerializable(typeof(PlugReply))]
internal sealed partial class PlugJsonContext : JsonSerializerContext;

/// <summary>An original file of a plug run and where the backup keeps it.</summary>
public sealed record OriginalFile
{
    public string Path { get; init; } = "";
    public string Sha256 { get; init; } = "";
    public long Size { get; init; }
}

/// <summary>
/// Starts a plug, a separate program that fetches data from one website or service, and checks what it hands back
/// (docs/features/plugs.md). The program comes from the instance's <c>runtime.plugs</c>, never from a workflow. It gets
/// no variable of this process's environment, so it cannot read the agent's token or audit key, and it is stopped with
/// its children when the run is cancelled or takes too long.
/// </summary>
internal static class PlugRunner
{
    /// <summary>fbmcp-c stores cursors of at most 4 MB; the mark of <see cref="PlugCursor"/> goes on top.</summary>
    public const int MaxCursorBytes = (4 * 1024 * 1024) - 64;

    private const int MaxReplyChars = 8 * 1024 * 1024;
    private const int MaxLogLines = 20;

    /// <summary>The only variables a plug inherits: where the system keeps its certificate authorities.</summary>
    private static readonly string[] Inherited = ["SSL_CERT_FILE", "SSL_CERT_DIR"];

    /// <summary>A plug's checked reply, with full paths.</summary>
    public sealed record Fetched(PlugReply Reply, IReadOnlyList<string> Files, IReadOnlyList<string> Originals)
    {
        public bool More => Reply.Status == "more";
    }

    /// <summary>Runs the plug to its end. Throws <see cref="InvalidOperationException"/> with the reason when it failed.</summary>
    public static Fetched Fetch(
        RuntimeConfig runtime, PlugSourceConfig plug, PlugSourceConfig written, string workflow, string? cursor,
        string outDir, string stateDir, CancellationToken ct)
    {
        PlugConfig program = runtime.Plugs.FirstOrDefault(p => p.Name == plug.Name)
            ?? throw new InvalidOperationException($"plug '{plug.Name}' is not listed in runtime.plugs of this instance");
        if (!File.Exists(program.Path)) throw new InvalidOperationException($"plug '{plug.Name}': the program does not exist: {program.Path}");
        Fbmcp.Audit.PrivateDirectory.Create(outDir);
        Fbmcp.Audit.PrivateDirectory.Create(stateDir);
        string temp = Path.Combine(outDir, ".tmp");
        Fbmcp.Audit.PrivateDirectory.Create(temp);

        var request = new PlugRequest
        {
            Workflow = workflow,
            Settings = plug.Settings,
            Cursor = cursor,
            OutDir = outDir,
            StateDir = stateDir,
            AllowedHosts = program.AllowedHosts,
            Proxy = runtime.HttpsProxy,
            ProxyAuthorization = runtime.HttpsProxyAuthorization,
        };
        // Values that came from the environment are secrets: a plug's message must not carry them into the run record.
        string[] secrets = [.. plug.Settings.Where(kv => written.Settings.TryGetValue(kv.Key, out string? w) && w != kv.Value)
            .Select(kv => kv.Value).Append(runtime.HttpsProxyAuthorization ?? "").Where(s => s.Length > 0)];
        string Clean(string s)
        {
            foreach (string secret in secrets) s = s.Replace(secret, "***", StringComparison.Ordinal);
            return s.Length <= 1000 ? s : s[..1000];
        }

        var start = new ProcessStartInfo(program.Path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = outDir,
        };
        start.Environment.Clear();
        foreach (string name in Inherited)
        {
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value) start.Environment[name] = value;
        }
        start.Environment["PATH"] = "/usr/bin:/bin";
        start.Environment["HOME"] = temp;
        start.Environment["TMPDIR"] = temp;
        if (OperatingSystem.IsWindows())
        {
            start.Environment["TEMP"] = temp;
            start.Environment["TMP"] = temp;
            if (Environment.GetEnvironmentVariable("SystemRoot") is { } root) start.Environment["SystemRoot"] = root;
        }

        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException($"plug '{plug.Name}' could not be started: {ex.Message}", ex);
        }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(program.TimeoutSec));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        using CancellationTokenRegistration kill = stop.Token.Register(() => Kill(process));

        var log = new Queue<string>();
        Task errors = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
            {
                lock (log)
                {
                    log.Enqueue(line.Length <= 500 ? line : line[..500]);
                    if (log.Count > MaxLogLines) log.Dequeue();
                }
            }
        }, CancellationToken.None);
        Task<string?> output = Task.Run(() => ReadAll(process), CancellationToken.None);
        try
        {
            process.StandardInput.Write(JsonSerializer.Serialize(request, PlugJsonContext.Default.PlugRequest));
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // It ended before it read its input: its exit code and log say why.
        }
        process.WaitForExit();
        string? text = output.GetAwaiter().GetResult();
        errors.GetAwaiter().GetResult();

        ct.ThrowIfCancellationRequested();
        if (limit.IsCancellationRequested)
            throw new InvalidOperationException($"plug '{plug.Name}' was stopped after {program.TimeoutSec.ToString(CultureInfo.InvariantCulture)} seconds (runtime.plugs timeoutSec)");
        string tail;
        lock (log)
        {
            tail = log.Count > 0 ? Clean(": " + string.Join(" | ", log.TakeLast(3))) : "";
        }
        if (text is null) throw new InvalidOperationException($"plug '{plug.Name}' wrote more than {MaxReplyChars} characters");
        PlugReply? reply = null;
        if (process.ExitCode == 0 || text.Length > 0)
        {
            try
            {
                // A field the plug left out is null here, whatever its default says.
                reply = JsonSerializer.Deserialize(text, PlugJsonContext.Default.PlugReply) is { } r
                    ? r with { Files = r.Files ?? [], Originals = r.Originals ?? [] }
                    : null;
            }
            catch (JsonException)
            {
                // Reported below.
            }
        }
        if (reply?.Status == "failed")
            throw new InvalidOperationException($"plug '{plug.Name}': {Clean(reply.Message is { Length: > 0 } m ? m : "failed without a reason")}");
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"plug '{plug.Name}' ended with exit code {process.ExitCode.ToString(CultureInfo.InvariantCulture)}{tail}");
        if (reply is null || reply.Status is not ("ready" or "more" or "nothing"))
            throw new InvalidOperationException($"plug '{plug.Name}' did not answer as docs/features/plugs.md says{tail}");
        if (string.IsNullOrEmpty(reply.Cursor))
            throw new InvalidOperationException($"plug '{plug.Name}' answered without a cursor");
        if (Encoding.UTF8.GetByteCount(reply.Cursor) > MaxCursorBytes)
            throw new InvalidOperationException($"plug '{plug.Name}' answered with a cursor larger than 4 MB");
        if (reply.Status == "more" && reply.Cursor == cursor)
            throw new InvalidOperationException($"plug '{plug.Name}' asked to run again without moving its cursor");
        if (reply.Status == "nothing" && (reply.Files.Count > 0 || reply.Rows != 0))
            throw new InvalidOperationException($"plug '{plug.Name}' answered 'nothing' but handed over files");
        return new Fetched(
            reply with { Message = reply.Message is { Length: > 0 } note ? Clean(note) : null },
            [.. reply.Files.Select(f => Inside(plug.Name, outDir, f))],
            [.. reply.Originals.Select(f => Inside(plug.Name, outDir, f))]);
    }

    /// <summary>
    /// Copies the originals to <c>&lt;backup&gt;/sources/&lt;workflow&gt;/&lt;day&gt;/&lt;runId&gt;/</c> and checks each copy.
    /// <c>backup.retentionDays</c> never touches this folder: a website may not offer the same file again. A file that an
    /// earlier run kept already, such as one that failed later on, is not copied again.
    /// </summary>
    public static IReadOnlyList<OriginalFile> KeepOriginals(IReadOnlyList<string> files, string backupDir, string workflow, string runId, DateTimeOffset day)
    {
        if (files.Count == 0) return [];
        if (backupDir.Length == 0) throw new InvalidOperationException("the plug's original files need a backup folder (backup.dir)");
        string all = Path.Combine(backupDir, "sources", workflow);
        string dir = Path.Combine(all, day.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), runId);
        var kept = new List<OriginalFile>();
        foreach (string file in files)
        {
            if (Kept(all, file) is { } earlier)
            {
                kept.Add(earlier);
                continue;
            }
            Fbmcp.Audit.PrivateDirectory.Create(dir);
            string to = Path.Combine(dir, Path.GetFileName(file));
            if (File.Exists(to)) throw new InvalidOperationException($"two original files are named {Path.GetFileName(file)}");
            string partial = to + ".partial";
            string sha;
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                using FileStream from = File.OpenRead(file);
                using FileStream copy = File.Create(partial);
                byte[] buffer = new byte[1024 * 1024];
                int n;
                while ((n = from.Read(buffer)) > 0)
                {
                    hash.AppendData(buffer, 0, n);
                    copy.Write(buffer, 0, n);
                }
                copy.Flush(flushToDisk: true);
                sha = Convert.ToHexStringLower(hash.GetHashAndReset());
            }
            if (InputGuard.Sha256(partial) != sha) throw new IOException($"the backup copy of {Path.GetFileName(file)} differs from the file");
            File.Move(partial, to);
            kept.Add(new OriginalFile { Path = to, Sha256 = sha, Size = new FileInfo(to).Length });
        }
        return kept;
    }

    /// <summary>The copy of a file with the same name and content that an earlier run made, or null.</summary>
    private static OriginalFile? Kept(string dir, string file)
    {
        if (!Directory.Exists(dir)) return null;
        long size = new FileInfo(file).Length;
        string? sha = null;
        foreach (string copy in Directory.EnumerateFiles(dir, Path.GetFileName(file), SearchOption.AllDirectories))
        {
            if (new FileInfo(copy).Length != size) continue;
            sha ??= InputGuard.Sha256(file);
            if (InputGuard.Sha256(copy) == sha) return new OriginalFile { Path = copy, Sha256 = sha, Size = size };
        }
        return null;
    }

    private static string? ReadAll(Process process)
    {
        var text = new StringBuilder();
        char[] buffer = new char[16 * 1024];
        bool tooLong = false;
        int n;
        while ((n = process.StandardOutput.Read(buffer, 0, buffer.Length)) > 0)
        {
            // Read on past the limit, so the plug never blocks on a full pipe.
            if (text.Length + n > MaxReplyChars) tooLong = true;
            if (!tooLong) text.Append(buffer, 0, n);
        }
        return tooLong ? null : text.ToString();
    }

    /// <summary>The full path of a file the plug named: a real file inside its output folder, links followed.</summary>
    private static string Inside(string plug, string outDir, string name)
    {
        string full = Path.GetFullPath(Path.Combine(outDir, name));
        if (Path.IsPathRooted(name) || !RealPaths.IsUnder(full, outDir) || !File.Exists(full))
            throw new InvalidOperationException($"plug '{plug}' named a file that is not in its output folder: {name}");
        return full;
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
        {
            // It ended by itself.
        }
    }
}

/// <summary>
/// A plug's cursor as it is stored: one mark, then the plug's own text. The mark says that the plug has more to fetch,
/// so a first load that a restart cut short goes on at once and not at the next scheduled read.
/// </summary>
internal static class PlugCursor
{
    private const string MoreMark = "more:";
    private const string DoneMark = "done:";

    public static string Pack(string cursor, bool more) => (more ? MoreMark : DoneMark) + cursor;

    public static (string? Cursor, bool More) Unpack(string? stored) =>
        stored is null ? (null, false)
        : stored.StartsWith(MoreMark, StringComparison.Ordinal) ? (stored[MoreMark.Length..], true)
        : stored.StartsWith(DoneMark, StringComparison.Ordinal) ? (stored[DoneMark.Length..], false)
        : (null, false);
}
