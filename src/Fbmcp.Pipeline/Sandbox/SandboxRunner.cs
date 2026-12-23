// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.IO.Compression;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;
using Fbmcp.Config.Validation;

namespace Fbmcp.Pipeline.Sandbox;

/// <summary>What to test in the sandbox.</summary>
public sealed record SandboxRequest
{
    /// <summary>The workflow config as the user wrote it (untrusted).</summary>
    public required JsonObject Workflow { get; init; }

    /// <summary>
    /// The run's private folder. The caller created it (owner-only) and deletes it afterwards; the sandbox writes
    /// nothing outside it. The input is in <c>input/</c> inside it.
    /// </summary>
    public required string WorkDir { get; init; }

    /// <summary>The input file's name in <c>&lt;WorkDir&gt;/input/</c>: no folders.</summary>
    public required string InputName { get; init; }

    /// <summary>The terminal name for <c>terminal.source: machineName</c>, supplied by the user.</summary>
    public string MachineName { get; init; } = "sandbox-terminal";

    /// <summary>At most this many lines, rows and rule rows in detail; the counters cover all.</summary>
    public int MaxDetail { get; init; } = 5000;

    /// <summary>The default of <see cref="MaxRecords"/>.</summary>
    public const int DefaultMaxRecords = 50_000;

    /// <summary>
    /// At most this many records (lines, or multi-line records) are read, over all files; fbmp stops there and the
    /// rest is not read (<see cref="SandboxLines.Limited"/>). 0: no limit.
    /// </summary>
    public int MaxRecords { get; init; } = DefaultMaxRecords;

    public string? FbmeLicensePath { get; init; }
    public string? FbmpLicensePath { get; init; }
    public string? FbmdrLicensePath { get; init; }
}

/// <summary>What the sandbox found. No input text leaves it except in <see cref="Lines"/>, <see cref="Rows"/> and
/// <see cref="RuleRows"/>, which go back to the user who sent it.</summary>
public sealed record SandboxResult
{
    /// <summary>ok, invalid (config errors; nothing ran) or failed (the run failed; see <see cref="Run"/>).</summary>
    public string Status { get; init; } = "ok";

    /// <summary>Config errors and warnings, with paths as the user wrote them.</summary>
    public IReadOnlyList<ConfigIssue> Issues { get; init; } = [];

    /// <summary>The hash of the config the user sent (not of the rewritten one the sandbox ran).</summary>
    public string? ConfigHash { get; init; }

    /// <summary>The production run result: archives, files, terminals, stats, summary, categories, rule counters.</summary>
    public RunResult? Run { get; init; }

    public SandboxLines? Lines { get; init; }

    /// <summary>The rows <c>report</c> would write, typed by the same columns (first <c>MaxDetail</c>).</summary>
    public IReadOnlyList<JsonObject> Rows { get; init; } = [];
    public long RowsTotal { get; init; }

    /// <summary>One row per rule flow, as <c>rules.rowReporters</c> would write it (first <c>MaxDetail</c>).</summary>
    public IReadOnlyList<JsonObject> RuleRows { get; init; } = [];
    public long RuleRowsTotal { get; init; }

    /// <summary>The run events, as the Runs page shows them.</summary>
    public IReadOnlyList<RunEvent> Events { get; init; } = [];
}

/// <summary>
/// Runs a workflow on one uploaded file or paste, through the production <see cref="WorkflowRunner"/>, without
/// leaving anything behind (docs/features/sandbox.md). What touches the outside world is swapped: every reporter
/// becomes a file in the run folder, inputs are confined to it, parse plugins are refused, the observer is in
/// memory, and fbmp runs an explain session so every line gets a verdict.
/// </summary>
public static partial class SandboxRunner
{
    private const string RowsFile = "rows.ndjson";
    private const string RuleRowsFile = "rule-rows.ndjson";

    /// <summary>Config sections the sandbox replaces; their issues are not the user's concern here.</summary>
    private static readonly string[] ReplacedPaths =
        ["report.reporters", "report.runtime", "summary.reporters", "categories.reporters", "rules.rowReporters",
         "rules.summaryReporters"];

    public static SandboxResult Run(SandboxRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        string dir = Path.GetFullPath(request.WorkDir);
        if (!Directory.Exists(dir))
        {
            throw new ArgumentException("The work folder does not exist.", nameof(request));
        }
        if (request.InputName.Length == 0 || request.InputName != Path.GetFileName(request.InputName)
            || request.InputName is "." or "..")
        {
            throw new ArgumentException("The input name must be a file name without folders.", nameof(request));
        }
        string inputDir = Path.Combine(dir, "input");
        string input = Path.Combine(inputDir, request.InputName);
        if (!File.Exists(input))
        {
            throw new ArgumentException("The input file is missing.", nameof(request));
        }
        string outDir = Path.Combine(dir, "out");
        string configDir = Path.Combine(dir, "config");
        Fbmcp.Audit.PrivateDirectory.Create(outDir);
        Fbmcp.Audit.PrivateDirectory.Create(configDir);

        List<ConfigIssue> refused = Refuse(request.Workflow);
        PreparedInput? prepared = PrepareInput(request.Workflow, inputDir, request.InputName, refused);
        if (refused.Count > 0 || prepared is null)
        {
            return new SandboxResult { Status = "invalid", Issues = refused };
        }

        // The file name must match the id; a bad id is reported by the validator.
        string id = request.Workflow["id"] is JsonValue v && v.TryGetValue(out string? s) && SafeId().IsMatch(s) ? s : "workflow";
        string configFile = Path.Combine(configDir, id + ".json");
        // No environment: a config must not read the server's variables (they would show in results).
        var options = new LoadOptions();

        LoadedConfig<WorkflowConfig> original = ConfigLoader.LoadWorkflow(configFile, options, request.Workflow);
        var issues = new List<ConfigIssue>();
        AddIssues(issues, original.Issues, configFile);
        AddIssues(issues, ConfigValidator.ValidateWorkflow(original), configFile);

        JsonObject rewritten = Rewrite(request.Workflow, outDir, prepared.Kind);
        string configuredKind = request.Workflow["extract"]?["kind"] is JsonValue kv && kv.TryGetValue(out string? kvs) ? kvs : "zip";
        if (prepared.Kind != configuredKind)
        {
            issues.Add(ConfigIssue.Warning("workflow", "extract.kind",
                $"this workflow reads '{configuredKind}'; the upload is '{prepared.Kind}', so the sandbox ran it as that. Everything after extraction is the workflow's own."));
        }
        if (WritesToDisk(request.Workflow))
        {
            issues.Add(ConfigIssue.Warning("workflow", "extract.strategy",
                "the sandbox never writes extracted files to disk, so it ran this config with strategy auto; the matches are the same"));
        }
        LoadedConfig<WorkflowConfig> run = ConfigLoader.LoadWorkflow(configFile, options, rewritten);
        AddIssues(issues, run.Issues, configFile);
        AddIssues(issues, NativeValidator.ValidateWorkflow(run, request.FbmeLicensePath, request.FbmpLicensePath), configFile);
        if (issues.Any(i => i.Severity == IssueSeverity.Error) || run.HasErrors)
        {
            return new SandboxResult { Status = "invalid", Issues = issues, ConfigHash = original.Hash };
        }

        var observer = new CollectingObserver();
        var explain = new ExplainCollector(request.MaxDetail, request.MaxRecords);
        RunResult result = WorkflowRunner.Run(new RunRequest
        {
            Workflow = run,
            Archives = [prepared.Path],
            WorkDir = Path.Combine(dir, "work"),
            AllowedInputRoots = [inputDir],
            Observer = observer,
            InstanceId = "sandbox",
            FbmeLicensePath = request.FbmeLicensePath,
            FbmpLicensePath = request.FbmpLicensePath,
            FbmdrLicensePath = request.FbmdrLicensePath,
            Sandbox = new SandboxHooks(explain, request.MachineName),
        }, cancellationToken);

        (List<JsonObject> rows, long rowsTotal) = ReadRows(Path.Combine(outDir, RowsFile), request.MaxDetail);
        (List<JsonObject> ruleRows, long ruleTotal) = ReadRows(Path.Combine(outDir, RuleRowsFile), request.MaxDetail);
        SandboxLines lines = explain.Result(
            (long)result.Files.Aggregate(0UL, (n, f) => n + f.RecordsSeen),
            result.Files.Count(f => f.ParseStatus == NotReadStatus));
        if (lines.Limited)
        {
            result = LimitReached(result);
        }
        return new SandboxResult
        {
            Status = result.Status == RunStatus.Failed ? "failed" : "ok",
            Issues = issues,
            ConfigHash = original.Hash,
            // The rewritten config's hash means nothing to the user.
            Run = result with { ConfigHash = original.Hash ?? "", RunDirectory = "" },
            Lines = lines,
            Rows = rows,
            RowsTotal = rowsTotal,
            RuleRows = ruleRows,
            RuleRowsTotal = ruleTotal,
            Events = observer.Events,
        };
    }

    /// <summary>fbmp's status of a file it did not read because the run stopped.</summary>
    private const string NotReadStatus = "Cancelled";

    /// <summary>
    /// The run after fbmp stopped at the record limit: files it did not read say so, and the run is not
    /// "partially succeeded" for that alone, since the sandbox chose to stop.
    /// </summary>
    private static RunResult LimitReached(RunResult run)
    {
        List<FileResult> files = [.. run.Files.Select(f => f.ParseStatus == NotReadStatus
            ? f with { ParseStatus = "NotRead", Error = f.Error ?? "not read: the sandbox's line limit was reached" }
            : f)];
        bool othersOk = files.All(f => f.Ok || f.ParseStatus == "NotRead");
        return run with
        {
            Files = files,
            Status = run.Status == RunStatus.PartiallySucceeded && othersOk && run.Archives.All(a => a.Status == "Ok")
                ? RunStatus.Succeeded : run.Status,
        };
    }

    /// <summary>
    /// The result as JSON for stdout, with the run folder taken out of every path (archives, files, terminals,
    /// warnings, events): the server's folders are not the user's business. <c>input/a.zip</c> stays, with '/'
    /// on every platform.
    /// </summary>
    public static string ToJson(SandboxResult result, string workDir)
    {
        ArgumentNullException.ThrowIfNull(result);
        string json = System.Text.Json.JsonSerializer.Serialize(result, SandboxJsonContext.Default.SandboxResult);
        string dir = Path.GetFullPath(workDir).TrimEnd('/', '\\');
        // The run folder as it appears inside a JSON string (also with '/', as fbme reports paths on Windows), then an
        // optional separator ('/' or an escaped '\'), then the rest of that JSON string. The rest loses the folder,
        // and on Windows its '\' become '/'.
        string forms = string.Join('|', new[] { dir, dir.Replace('\\', '/') }.Distinct()
            .Select(d => Regex.Escape(System.Text.Json.JsonSerializer.Serialize(d, SandboxJsonContext.Default.String)[1..^1])));
        var inRunFolder = new Regex("(?:" + forms + @")(?:/|\\\\)?((?:[^""\\]|\\.)*)", RegexOptions.CultureInvariant);
        return inRunFolder.Replace(json, m => Path.DirectorySeparatorChar == '\\'
            ? m.Groups[1].Value.Replace(@"\\", "/", StringComparison.Ordinal)
            : m.Groups[1].Value);
    }

    /// <summary>What the sandbox refuses to run, before anything else.</summary>
    internal static List<ConfigIssue> Refuse(JsonObject workflow)
    {
        var refused = new List<ConfigIssue>();
        if (workflow["parse"]?["plugins"] is JsonArray { Count: > 0 })
        {
            refused.Add(ConfigIssue.Error("workflow", "parse.plugins",
                "this workflow uses parse plugins, which the sandbox cannot run"));
        }
        return refused;
    }

    /// <summary>
    /// The config the sandbox runs. Every reporter the user wrote is dropped, not checked: the row and rule-row
    /// reports go to NDJSON files in <paramref name="outDir"/>, the summary, categories and rule summary reports
    /// are off (their values are in the run result), and fbmdr gets no runtime section (no plugin folders).
    /// The folder strategy becomes auto: it would write every extracted byte to disk, and fbme's output limits
    /// cannot be set from here, so a small zip bomb could fill the server's disk before the run's time limit.
    /// Auto reads the same files, in memory, under the sandbox's memory cap.
    /// <paramref name="kind"/> is the <c>extract.kind</c> the upload itself needs (see <see cref="PrepareInput"/>).
    /// </summary>
    internal static JsonObject Rewrite(JsonObject workflow, string outDir, string kind)
    {
        var copy = (JsonObject)workflow.DeepClone();
        var extract = copy["extract"] as JsonObject;
        if (extract is not null)
        {
            if (WritesToDisk(copy))
            {
                extract["strategy"] = "auto";
            }
            // The upload decides how it is read, not the config: format and innerFormat would override the kind.
            extract["kind"] = kind;
            extract.Remove("format");
            extract.Remove("innerFormat");
        }
        else
        {
            copy["extract"] = new JsonObject { ["kind"] = kind };
        }
        var report = copy["report"] as JsonObject ?? [];
        report.Remove("runtime");
        report["reporters"] = new JsonArray(FileReporter(Path.Combine(outDir, RowsFile)));
        copy["report"] = report;

        if (copy["summary"] is JsonObject summary) summary["reporters"] = new JsonArray();
        if (copy["categories"] is JsonObject categories) categories["reporters"] = new JsonArray();
        if (copy["rules"] is JsonObject rules)
        {
            rules["rowReporters"] = new JsonArray(FileReporter(Path.Combine(outDir, RuleRowsFile)));
            rules["summaryReporters"] = new JsonArray();
            // Every rule writes its flows here, so the sandbox can show them.
            if (rules["entries"] is JsonArray entries)
            {
                foreach (JsonObject rule in entries.OfType<JsonObject>())
                {
                    rule["rows"] = true;
                }
            }
        }
        return copy;
    }

    /// <summary>What the sandbox runs: the file to hand fbme, and the <c>extract.kind</c> it must be read with.</summary>
    internal sealed record PreparedInput(string Path, string Kind);

    /// <summary>
    /// The input to run, whatever was uploaded or pasted. The sandbox reads the file itself instead of trusting the
    /// workflow's <c>extract.kind</c>: a zip, a cab, a nested archive, an Excel workbook, a gzip of any of these, a
    /// plain file or pasted text all run against any workflow, and the kind the run needs comes back with the path.
    /// A plain file or a paste is put into a zip of its own, named after it (<c>app.log</c> → <c>app.log.zip</c>) in
    /// the folder the workflow looks in (<c>extract.folder</c>), so a workflow that reads archives sees its own
    /// folder and name patterns. Null, with an issue, when the input cannot be read at all.
    /// </summary>
    internal static PreparedInput? PrepareInput(JsonObject workflow, string inputDir, string name, List<ConfigIssue> issues)
    {
        string input = Path.Combine(inputDir, name);
        if (Gunzip(ref input, ref name, inputDir, issues) is false)
        {
            return null;
        }
        string configured = workflow["extract"]?["kind"] is JsonValue k && k.TryGetValue(out string? ks) ? ks : "zip";
        return Sniff(input) switch
        {
            InputFormat.Zip => new PreparedInput(input, ZipKind(input, configured)),
            InputFormat.Xlsx => new PreparedInput(input, "xlsx"),
            InputFormat.Cab => new PreparedInput(input, configured is "cab" or "cabWithZip" or "cabWithCab" ? configured : "cab"),
            _ => Plain(workflow, inputDir, name, input, configured),
        };
    }

    private enum InputFormat
    {
        Plain,
        Zip,
        Xlsx,
        Cab,
    }

    /// <summary>What the first bytes of the input say it is.</summary>
    private static InputFormat Sniff(string input)
    {
        Span<byte> head = stackalloc byte[4];
        int n;
        using (FileStream f = File.OpenRead(input))
        {
            n = f.ReadAtLeast(head, 4, throwOnEndOfStream: false);
        }
        if (n == 4 && head.SequenceEqual("MSCF"u8)) return InputFormat.Cab;
        if (n == 4 && head[0] == (byte)'P' && head[1] == (byte)'K' && head[2] is 3 or 5 or 7)
        {
            return IsWorkbook(input) ? InputFormat.Xlsx : InputFormat.Zip;
        }
        return InputFormat.Plain;
    }

    /// <summary>A zip is an Excel workbook when it holds the workbook part.</summary>
    private static bool IsWorkbook(string input)
    {
        try
        {
            using ZipArchive z = ZipFile.OpenRead(input);
            return z.Entries.Any(e => e.FullName.Equals("xl/workbook.xml", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            return false;
        }
    }

    /// <summary>A zip of cab files is read as a nested archive, whatever the workflow's own kind is.</summary>
    private static string ZipKind(string input, string configured)
    {
        if (configured is "zipWithCab" or "zip")
        {
            try
            {
                using ZipArchive z = ZipFile.OpenRead(input);
                bool cabs = z.Entries.Any(e => e.FullName.EndsWith(".cab", StringComparison.OrdinalIgnoreCase));
                return cabs ? "zipWithCab" : configured;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                return configured;
            }
        }
        return "zip";
    }

    /// <summary>
    /// A gzip is unpacked first, so a <c>.log.gz</c> or a <c>.zip.gz</c> runs as the file inside it. False when it
    /// cannot be unpacked.
    /// </summary>
    private static bool? Gunzip(ref string input, ref string name, string inputDir, List<ConfigIssue> issues)
    {
        Span<byte> head = stackalloc byte[2];
        using (FileStream f = File.OpenRead(input))
        {
            if (f.ReadAtLeast(head, 2, throwOnEndOfStream: false) < 2 || head[0] != 0x1F || head[1] != 0x8B)
            {
                return null;
            }
        }
        string stem = name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? name[..^3]
            : name.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase) ? name[..^4] + ".tar"
            : name + ".out";
        string dir = Path.Combine(inputDir, "unpacked");
        Directory.CreateDirectory(dir);
        string unpacked = Path.Combine(dir, stem);
        try
        {
            using (FileStream src = File.OpenRead(input))
            using (var gz = new GZipStream(src, CompressionMode.Decompress))
            using (FileStream dst = File.Create(unpacked))
            {
                gz.CopyTo(dst);
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            issues.Add(ConfigIssue.Error("input", "", "the gzip file could not be unpacked: upload the file itself"));
            return false;
        }
        if (new FileInfo(unpacked).Length == 0)
        {
            // A truncated member can unpack to nothing: read the upload as it is instead of an empty file.
            issues.Add(ConfigIssue.Warning("input", "", "the gzip file held nothing readable; it was read as it is"));
            return null;
        }
        input = unpacked;
        name = stem;
        return true;
    }

    /// <summary>
    /// A plain file or a paste: read as it is for a workflow that reads files or workbooks, else put into a zip of
    /// its own so the workflow's folder and name patterns still apply.
    /// </summary>
    private static PreparedInput Plain(JsonObject workflow, string inputDir, string name, string input, string configured)
    {
        if (configured is "file" or "xlsx")
        {
            return new PreparedInput(input, "file");
        }
        string folder = workflow["extract"]?["folder"] is JsonValue fv && fv.TryGetValue(out string? fs) ? fs.Trim('/', '\\') : "";
        if (folder.Split('/', '\\').Any(p => p is ".." or ".") || Path.IsPathRooted(folder))
        {
            folder = "";
        }
        // Named as the user named it when that is an archive name (a paste called ATM-0412_logs.zip tests an
        // archiveName pattern as production sees it); else <name>.zip. In a folder of its own, so the names never clash.
        bool archiveName = name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        string entry = archiveName ? EntryName(workflow, name[..^4]) : name;
        string wrappedDir = Path.Combine(inputDir, "wrapped");
        Directory.CreateDirectory(wrappedDir);
        string wrapped = Path.Combine(wrappedDir, archiveName ? name : name + ".zip");
        using (ZipArchive z = ZipFile.Open(wrapped, ZipArchiveMode.Create))
        {
            z.CreateEntryFromFile(input, folder.Length > 0 ? folder.Replace('\\', '/') + "/" + entry : entry, CompressionLevel.Optimal);
        }
        return new PreparedInput(wrapped, "zip");
    }

    /// <summary>The log's name inside a wrapped archive: the stem, with the first extension extract.match wants.</summary>
    private static string EntryName(JsonObject workflow, string stem)
    {
        string ext = workflow["extract"]?["match"]?["extensions"] is JsonArray exts
                     && exts.FirstOrDefault() is JsonValue e && e.TryGetValue(out string? x) && x.Length > 0
            ? (x.StartsWith('.') ? x : "." + x)
            : ".log";
        return stem + ext;
    }

    private static JsonObject FileReporter(string path) => new()
    {
        ["type"] = "json",
        ["layout"] = "ndjson",
        ["path"] = path,
    };

    private static bool WritesToDisk(JsonObject workflow) =>
        workflow["extract"] is JsonObject e && e["strategy"] is JsonValue v && v.TryGetValue(out string? s) && s == "folder";

    private static void AddIssues(List<ConfigIssue> into, IEnumerable<ConfigIssue> issues, string configFile)
    {
        foreach (ConfigIssue i in issues)
        {
            if (ReplacedPaths.Any(p => i.Path == p || i.Path.StartsWith(p + ".", StringComparison.Ordinal)
                                       || i.Path.StartsWith(p + "[", StringComparison.Ordinal)))
            {
                continue;
            }
            // The server's folders are not the user's business.
            ConfigIssue clean = i with
            {
                Source = "workflow",
                Message = i.Message.Replace(Path.GetDirectoryName(configFile)!, "", StringComparison.Ordinal),
            };
            if (!into.Any(x => x.Path == clean.Path && x.Message == clean.Message))
            {
                into.Add(clean);
            }
        }
    }

    private static (List<JsonObject> Rows, long Total) ReadRows(string path, int max)
    {
        var rows = new List<JsonObject>();
        long total = 0;
        if (!File.Exists(path))
        {
            return (rows, 0);
        }
        foreach (string line in File.ReadLines(path))
        {
            if (line.Length == 0)
            {
                continue;
            }
            total++;
            if (rows.Count < max && JsonNode.Parse(line) is JsonObject o)
            {
                rows.Add(o);
            }
        }
        return (rows, total);
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,63}$")]
    private static partial Regex SafeId();
}
