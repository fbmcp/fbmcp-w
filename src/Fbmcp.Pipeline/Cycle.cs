// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.IO.Enumeration;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Fbmcp.Audit;
using Fbmcp.Config.Licensing;
using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;
using Fbmcp.Config.Store;
using Fbmcp.Config.Validation;

namespace Fbmcp.Pipeline;

/// <summary>Event types of a cycle. The cycle id stands in the run id's place.</summary>
public static class CycleEventTypes
{
    public const string CycleStarted = "cycle.started";
    public const string ArchiveBackedUp = "archive.backed_up";
    public const string ArchiveBackupFailed = "archive.backup.failed";
    public const string BackupPruned = "backup.pruned";
    public const string WorkflowSkipped = "cycle.workflow.skipped";
    public const string CycleFinished = "cycle.finished";
}

/// <summary>One workflow of a cycle: validated, with its history revision.</summary>
public sealed record CycleWorkflow(LoadedConfig<WorkflowConfig> Workflow, long? Revision);

/// <summary>What a cycle runs.</summary>
public sealed record CycleRequest
{
    public required string InstanceId { get; init; }

    /// <summary>The instance's backup folder, absolute.</summary>
    public required string BackupDir { get; init; }

    public BackupMode BackupMode { get; init; } = BackupMode.Copy;

    /// <summary>Day folders of the backup older than this many UTC days are deleted after the backups are made. Null: keep everything.</summary>
    public int? BackupRetentionDays { get; init; }

    /// <summary>Every workflow of the cycle, validated; they run one after another.</summary>
    public required IReadOnlyList<CycleWorkflow> Workflows { get; init; }

    public required IReadOnlyList<string> Archives { get; init; }

    /// <summary>The instance work folder: runs go to <c>runs/</c>, cycles to <c>cycles/</c>.</summary>
    public required string WorkDir { get; init; }

    public IReadOnlyList<string> AllowedInputRoots { get; init; } = [];

    /// <summary>Gets the events of the cycle and of each run. Must be thread-safe.</summary>
    public IRunObserver? Observer { get; init; }

    /// <summary>True when the archives come from cycle.inputDir: backed-up archives are remembered, so copy mode does not take them again.</summary>
    public bool FromInputDir { get; init; }

    public string? CycleId { get; init; }

    public string? FbmeLicensePath { get; init; }

    public string? FbmpLicensePath { get; init; }

    public string? FbmdrLicensePath { get; init; }

    /// <summary>In remote mode, the agent's credential for fbmcp-c (<see cref="RunRequest.Api"/>).</summary>
    public ApiCredential? Api { get; init; }
}

public sealed record CycleRunSummary
{
    public string RunId { get; init; } = "";
    public string WorkflowId { get; init; } = "";
    public long? Revision { get; init; }
    public RunStatus Status { get; init; }
    public long RowsOut { get; init; }
    public string RunFile { get; init; } = "";
    public string? Error { get; init; }
}

public sealed record BackupResult
{
    public string Archive { get; init; } = "";
    public string Sha256 { get; init; } = "";

    /// <summary>True when the archive failed in at least one workflow; it then goes to failed/.</summary>
    public bool AnalysisFailed { get; init; }

    /// <summary>Where the archive is now, or null when the backup failed.</summary>
    public string? Destination { get; init; }

    /// <summary>copied, moved or failed.</summary>
    public string Status { get; init; } = "";

    public string? Error { get; init; }
}

/// <summary>The outcome of a cycle. Also written to <c>cycles/&lt;cycleId&gt;/cycle.json</c>.</summary>
public sealed record CycleResult
{
    public string CycleId { get; init; } = "";
    public string InstanceId { get; init; } = "";
    public string BackupDir { get; init; } = "";
    public string BackupMode { get; init; } = "";
    public RunStatus Status { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset FinishedAt { get; init; }
    public IReadOnlyList<string> Archives { get; init; } = [];
    public IReadOnlyList<CycleRunSummary> Runs { get; init; } = [];
    public IReadOnlyList<BackupResult> Backups { get; init; } = [];
    public string CycleDirectory { get; init; } = "";
    public string? Error { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(CycleResult))]
public sealed partial class CycleJsonContext : JsonSerializerContext;

/// <summary>
/// Runs a cycle: every workflow on the archives, one run each with the same
/// cycle id, then each archive is copied or moved to the backup folder. The copy is checked against
/// the SHA-256 recorded when the archive was analyzed before a move deletes the original. Like a
/// run, a cycle never throws for bad inputs or library errors; only the audit trail can stop it.
/// </summary>
public static class CycleRunner
{
    public const string CycleFileName = "cycle.json";
    public const string ProcessedFileName = "processed.tsv";

    /// <summary>
    /// The inputs of a cycle that one workflow reads, by what each file is (<see cref="InputFiles"/>): archive kinds get
    /// archives of their outer type, <c>xlsx</c> gets workbooks that have a sheet its <c>extract.sheets</c> picks, and
    /// <c>file</c> gets every other file. For <c>file</c> and <c>xlsx</c>, <c>extract.match</c> (globs and extensions on
    /// the name) narrows it further. Programs and leftovers go to no workflow. So one input folder can hold anything.
    /// </summary>
    public static List<string> InputsFor(ExtractConfig extract, IReadOnlyList<string> inputs) =>
        InputsFor(extract, inputs, inputs.Distinct(StringComparer.Ordinal).ToDictionary(i => i, InputFiles.Classify, StringComparer.Ordinal));

    public static List<string> InputsFor(ExtractConfig extract, IReadOnlyList<string> inputs, IReadOnlyDictionary<string, InputType> types)
    {
        ArgumentNullException.ThrowIfNull(extract);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(types);
        InputType wanted = InputFiles.ReadBy(extract.Kind);
        IEnumerable<string> picked = inputs.Where(i => types.TryGetValue(i, out InputType t) && t == wanted);
        if (!extract.Kind.IsArchive()) picked = picked.Where(i => InputFiles.Matches(extract.Match, i));
        if (extract.Kind == ArchiveKind.Xlsx) picked = picked.Where(i => HasSheetFor(extract, i));
        return [.. picked];
    }

    private static bool HasSheetFor(ExtractConfig extract, string workbook)
    {
        try
        {
            using XlsxWorkbook book = XlsxWorkbook.Open(workbook);
            return book.Sheets.Any(s => Extraction.SheetSelected(extract, s.Name));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            // Unreadable: let the run read it and report the error, rather than skip it quietly.
            return true;
        }
    }

    public static CycleResult Run(CycleRequest request, Func<RunRequest, RunResult>? runOne = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        runOne ??= r => WorkflowRunner.Run(r, cancellationToken);
        string cycleId = request.CycleId ?? RunIds.New();
        string cyclesDir = Path.Combine(Path.GetFullPath(request.WorkDir), "cycles");
        string cycleDir = Path.Combine(cyclesDir, cycleId);
        PrivateDirectory.Create(cycleDir);
        DateTimeOffset started = DateTimeOffset.UtcNow;
        var archives = request.Archives.Select(Path.GetFullPath).Distinct(StringComparer.Ordinal).ToList();

        Emit(request, cycleId, CycleEventTypes.CycleStarted, new JsonObject
        {
            ["instanceId"] = request.InstanceId,
            ["workflows"] = new JsonArray(request.Workflows.Select(w => (JsonNode?)w.Workflow.Config!.Id).ToArray()),
            ["archives"] = new JsonArray(archives.Select(a => (JsonNode?)a).ToArray()),
            ["backupDir"] = request.BackupDir,
            ["backupMode"] = Name(request.BackupMode),
        });

        var runs = new List<RunResult>();
        Dictionary<string, InputType> types = archives.ToDictionary(a => a, InputFiles.Classify, StringComparer.Ordinal);
        foreach (CycleWorkflow w in request.Workflows)
        {
            if (cancellationToken.IsCancellationRequested) break;
            if (w.Workflow.Config!.Source is not null)
            {
                // A source has no archives: it is read on its own schedule (SourceScheduler).
                Emit(request, cycleId, CycleEventTypes.WorkflowSkipped, new JsonObject
                {
                    ["workflowId"] = w.Workflow.Config.Id,
                    ["reason"] = "the workflow reads a source, not archives",
                });
                continue;
            }
            List<string> inputs = InputsFor(w.Workflow.Config!.Extract, archives, types);
            if (inputs.Count == 0)
            {
                // No run at all: a run with nothing to read only adds an empty run to the history.
                Emit(request, cycleId, CycleEventTypes.WorkflowSkipped, new JsonObject
                {
                    ["workflowId"] = w.Workflow.Config.Id,
                    ["reason"] = "none of the cycle's inputs is one this workflow reads",
                });
                continue;
            }
            runs.Add(runOne(new RunRequest
            {
                Workflow = w.Workflow,
                Archives = inputs,
                Revision = w.Revision,
                WorkDir = request.WorkDir,
                AllowedInputRoots = request.AllowedInputRoots,
                Observer = request.Observer,
                InstanceId = request.InstanceId,
                CycleId = cycleId,
                BackupDir = request.BackupDir,
                FbmeLicensePath = request.FbmeLicensePath,
                FbmpLicensePath = request.FbmpLicensePath,
                FbmdrLicensePath = request.FbmdrLicensePath,
                Api = request.Api,
                ReportRun = true,
            }));
        }

        var backups = new List<BackupResult>();
        bool cancelled = cancellationToken.IsCancellationRequested || runs.Any(r => r.Status == RunStatus.Cancelled);
        if (!cancelled)
        {
            DateTimeOffset day = DateTimeOffset.UtcNow;
            foreach (string archive in archives)
            {
                BackupResult b = Backup(request, cycleId, day, archive, runs, cyclesDir);
                backups.Add(b);
                Emit(request, cycleId, b.Destination is null ? CycleEventTypes.ArchiveBackupFailed : CycleEventTypes.ArchiveBackedUp,
                    (JsonObject)JsonSerializer.SerializeToNode(b, CycleJsonContext.Default.BackupResult)!);
            }
            IReadOnlyList<string> pruned = BackupStore.Prune(request.BackupDir, request.BackupRetentionDays, day);
            if (pruned.Count > 0)
            {
                Emit(request, cycleId, CycleEventTypes.BackupPruned, new JsonObject
                {
                    ["retentionDays"] = request.BackupRetentionDays,
                    ["folders"] = new JsonArray([.. pruned.Select(f => (JsonNode?)Path.GetFileName(f))]),
                });
            }
        }

        RunStatus status =
            cancelled ? RunStatus.Cancelled
            : runs.Count > 0 && runs.All(r => r.Status == RunStatus.Failed) ? RunStatus.Failed
            : runs.Any(r => r.Status != RunStatus.Succeeded) || backups.Any(b => b.Destination is null) ? RunStatus.PartiallySucceeded
            : RunStatus.Succeeded;

        var result = new CycleResult
        {
            CycleId = cycleId,
            InstanceId = request.InstanceId,
            BackupDir = request.BackupDir,
            BackupMode = Name(request.BackupMode),
            Status = status,
            StartedAt = started,
            FinishedAt = DateTimeOffset.UtcNow,
            Archives = archives,
            Runs = runs.Select(r => new CycleRunSummary
            {
                RunId = r.RunId,
                WorkflowId = r.WorkflowId,
                Revision = r.Revision,
                Status = r.Status,
                RowsOut = (long)(r.Report?.RowsOut ?? 0),
                RunFile = Path.Combine(r.RunDirectory, WorkflowRunner.RunFileName),
                Error = r.Error,
            }).ToList(),
            Backups = backups,
            CycleDirectory = cycleDir,
            Error = cancelled ? "cancelled: nothing was backed up" : null,
        };
        string file = Path.Combine(cycleDir, CycleFileName);
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(result, CycleJsonContext.Default.CycleResult) + "\n");
        File.Move(file + ".tmp", file, overwrite: true);

        Emit(request, cycleId, CycleEventTypes.CycleFinished, new JsonObject
        {
            ["status"] = JsonSerializer.SerializeToNode(status, PipelineJsonContext.Default.RunStatus),
            ["runs"] = new JsonArray(result.Runs.Select(r => (JsonNode?)new JsonObject
            {
                ["runId"] = r.RunId,
                ["workflowId"] = r.WorkflowId,
                ["status"] = JsonSerializer.SerializeToNode(r.Status, PipelineJsonContext.Default.RunStatus),
            }).ToArray()),
            ["backedUp"] = backups.Count(b => b.Destination is not null),
            ["backupFailed"] = backups.Count(b => b.Destination is null),
            ["error"] = result.Error,
        });
        return result;
    }

    /// <summary>The archives in cycle.inputDir that are ready: matching, settled, and not backed up before.</summary>
    public static IReadOnlyList<string> Scan(string inputDir, CycleConfig cycle, string workDir, DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(cycle);
        if (!Directory.Exists(inputDir)) return [];
        DateTimeOffset settled = (now ?? DateTimeOffset.UtcNow) - TimeSpan.FromSeconds(cycle.SettleSec);
        HashSet<string> done = ReadProcessed(Path.Combine(Path.GetFullPath(workDir), "cycles"));
        var options = new EnumerationOptions { RecurseSubdirectories = cycle.Recursive, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden };
        var found = new List<string>();
        foreach (string path in Directory.EnumerateFiles(inputDir, "*", options))
        {
            string name = Path.GetFileName(path);
            if (!cycle.Patterns.Any(p => FileSystemName.MatchesSimpleExpression(p, name, ignoreCase: true))) continue;
            var info = new FileInfo(path);
            if (info.LastWriteTimeUtc > settled.UtcDateTime) continue;
            // Programs and leftovers (an Excel lock file, .DS_Store) are never read, and so never backed up or moved.
            if (InputFiles.Skipped(InputFiles.Classify(path))) continue;
            if (done.Contains(Key(Path.GetFullPath(path), info))) continue;
            found.Add(Path.GetFullPath(path));
        }
        found.Sort(StringComparer.Ordinal);
        return found;
    }

    private static BackupResult Backup(CycleRequest request, string cycleId, DateTimeOffset day, string archive, List<RunResult> runs, string cyclesDir)
    {
        bool failed = runs.Any(r => r.Status == RunStatus.Failed
            || r.Archives.FirstOrDefault(a => a.Path == archive) is not { Status: "Ok" }
            || r.Files.Any(f => f.Archive == archive && !f.Ok));
        string? expected = runs.SelectMany(r => r.Archives).FirstOrDefault(a => a.Path == archive && a.Sha256.Length > 0)?.Sha256;
        var result = new BackupResult { Archive = archive, AnalysisFailed = failed, Sha256 = expected ?? "" };
        string? partial = null;
        try
        {
            if (!File.Exists(archive))
            {
                return result with { Status = "failed", Error = "the archive is gone" };
            }
            var before = new FileInfo(archive);
            string key = Key(archive, before);
            expected ??= InputGuard.Sha256(archive);
            string dir = Path.Combine(request.BackupDir, failed ? "failed" : "",
                day.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), cycleId);
            Directory.CreateDirectory(dir);
            string destination = Unique(Path.Combine(dir, Path.GetFileName(archive)));
            partial = destination + ".partial";
            File.Copy(archive, partial, overwrite: true);
            string copied = InputGuard.Sha256(partial);
            if (copied != expected)
            {
                return result with { Sha256 = expected, Status = "failed", Error = "the archive changed after it was analyzed; it was left where it is" };
            }
            File.Move(partial, destination);
            partial = null;
            if (request.BackupMode == BackupMode.Move)
            {
                File.Delete(archive);
            }
            if (request.FromInputDir)
            {
                RecordProcessed(cyclesDir, key, expected);
            }
            return result with
            {
                Sha256 = expected,
                Destination = destination,
                Status = request.BackupMode == BackupMode.Move ? "moved" : "copied",
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return result with { Status = "failed", Error = ex.Message };
        }
        finally
        {
            if (partial is not null)
            {
                try
                {
                    File.Delete(partial);
                }
                catch (IOException)
                {
                    // A leftover .partial is visible and harmless.
                }
            }
        }
    }

    /// <summary>A free file name: "a.cab", else "a (2).cab", "a (3).cab", ...</summary>
    private static string Unique(string path)
    {
        if (!File.Exists(path) && !File.Exists(path + ".partial")) return path;
        string dir = Path.GetDirectoryName(path)!, stem = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
        for (int i = 2; ; i++)
        {
            string candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate) && !File.Exists(candidate + ".partial")) return candidate;
        }
    }

    private static string Key(string path, FileInfo info) =>
        string.Create(CultureInfo.InvariantCulture, $"{path}\t{info.Length}\t{info.LastWriteTimeUtc.Ticks}");

    private static HashSet<string> ReadProcessed(string cyclesDir)
    {
        string file = Path.Combine(cyclesDir, ProcessedFileName);
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (!File.Exists(file)) return set;
        using (FileLock.Acquire(file + ".lock", TimeSpan.FromSeconds(30)))
        {
            foreach (string line in File.ReadLines(file))
            {
                string[] parts = line.Split('\t');
                if (parts.Length >= 3) set.Add($"{parts[0]}\t{parts[1]}\t{parts[2]}");
            }
        }
        return set;
    }

    private static void RecordProcessed(string cyclesDir, string key, string sha)
    {
        Directory.CreateDirectory(cyclesDir);
        string file = Path.Combine(cyclesDir, ProcessedFileName);
        using (FileLock.Acquire(file + ".lock", TimeSpan.FromSeconds(30)))
        {
            File.AppendAllText(file, $"{key}\t{sha}\n");
        }
    }

    private static void Emit(CycleRequest request, string cycleId, string type, JsonObject data) =>
        request.Observer?.OnEvent(new RunEvent(type, cycleId, DateTimeOffset.UtcNow, data));

    private static string Name(BackupMode m) => m == BackupMode.Move ? "move" : "copy";
}

/// <summary>What <see cref="CycleService.Prepare"/> found: the workflows to run, or why not.</summary>
public sealed record CyclePlan
{
    public IReadOnlyList<CycleWorkflow> Workflows { get; init; } = [];
    public IReadOnlyList<ConfigIssue> Issues { get; init; } = [];
    public bool HasErrors => Issues.Any(i => i.Severity == IssueSeverity.Error);
}

/// <summary>The steps the CLI and the service share to start a cycle.</summary>
public static class CycleService
{
    /// <summary>
    /// Loads and validates every workflow in workflowsDir (with the native checks when given), and
    /// records each as a history revision. One invalid workflow stops the cycle before anything is read.
    /// </summary>
    public static CyclePlan Prepare(
        WorkflowStore store, LoadOptions options, AuditTrail trail, string actor, WorkflowPolicy? policy,
        Func<LoadedConfig<WorkflowConfig>, IReadOnlyList<ConfigIssue>>? nativeCheck)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(trail);
        var issues = new List<ConfigIssue>();
        var loaded = new List<LoadedConfig<WorkflowConfig>>();
        IReadOnlyList<string> ids = store.ListIds();
        if (ids.Count == 0)
        {
            issues.Add(ConfigIssue.Error(store.Directory, "", "no workflow files found; a cycle needs at least one"));
        }
        foreach (string id in ids)
        {
            LoadedConfig<WorkflowConfig> wf = store.Load(id, options);
            var own = ConfigValidator.ValidateWorkflow(wf, policy, nativeCheck);
            AuditEvents.ConfigValidated(trail, wf, own, actor);
            issues.AddRange(own);
            loaded.Add(wf);
        }
        if (nativeCheck is not null && !issues.Any(i => i.Severity == IssueSeverity.Error))
        {
            issues.AddRange(NativeValidator.ValidatePluginConflicts(loaded));
        }
        if (issues.Any(i => i.Severity == IssueSeverity.Error))
        {
            return new CyclePlan { Issues = issues };
        }
        var workflows = loaded.Select(wf => new CycleWorkflow(wf, store.Snapshot(wf.Config!.Id, RevisionOrigins.Local, actor).Revision)).ToList();
        return new CyclePlan { Workflows = workflows, Issues = issues };
    }

    /// <summary>A request for <paramref name="plan"/> on the instance's settings.</summary>
    public static CycleRequest Request(
        LoadedConfig<InstanceConfig> instance, CyclePlan plan, IReadOnlyList<string> archives, bool fromInputDir, IRunObserver? observer)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(plan);
        InstanceConfig r = instance.Resolved!;
        return new CycleRequest
        {
            InstanceId = r.InstanceId!,
            BackupDir = instance.ResolvePath(r.Backup.Dir),
            BackupMode = r.Backup.Mode,
            BackupRetentionDays = r.Backup.RetentionDays,
            Workflows = plan.Workflows,
            Archives = archives,
            WorkDir = instance.ResolvePath(r.Runtime.WorkDir),
            AllowedInputRoots = AllowedRoots(instance),
            Observer = observer,
            FromInputDir = fromInputDir,
            FbmeLicensePath = LicenseResolver.ResolveFbmeLicensePath(instance),
            FbmpLicensePath = LicenseResolver.ResolveFbmpLicensePath(instance),
            FbmdrLicensePath = LicenseResolver.ResolveFbmdrLicensePath(instance),
            Api = ApiCredential.From(instance),
        };
    }

    /// <summary>runtime.allowedInputRoots, plus cycle.inputDir when roots are set: its archives are always allowed.</summary>
    public static IReadOnlyList<string> AllowedRoots(LoadedConfig<InstanceConfig> instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        InstanceConfig r = instance.Resolved!;
        var roots = r.Runtime.AllowedInputRoots.Select(instance.ResolvePath).ToList();
        if (roots.Count > 0 && r.Cycle.InputDir is { Length: > 0 } input)
        {
            roots.Add(instance.ResolvePath(input));
        }
        return roots;
    }

    /// <summary>The archives of a scheduled cycle: cycle.inputDir's ready archives. Empty without an input folder.</summary>
    public static IReadOnlyList<string> ScanInput(LoadedConfig<InstanceConfig> instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        InstanceConfig r = instance.Resolved!;
        return r.Cycle.InputDir is { Length: > 0 } input
            ? CycleRunner.Scan(instance.ResolvePath(input), r.Cycle, instance.ResolvePath(r.Runtime.WorkDir))
            : [];
    }
}

/// <summary>
/// Starts a cycle every cycle.intervalSec in <c>fbmcp serve</c>, on the archives that are ready in
/// cycle.inputDir. Nothing is recorded while the folder is empty. If the audit trail cannot be
/// written, <see cref="AuditException"/> stops the loop (fail closed).
/// </summary>
public sealed class CycleScheduler
{
    public const string Actor = "schedule";

    private readonly LoadedConfig<InstanceConfig> _instance;
    private readonly IReadOnlyDictionary<string, string> _environment;
    private readonly AuditTrail _trail;
    private readonly Func<LoadedConfig<WorkflowConfig>, IReadOnlyList<ConfigIssue>>? _nativeCheck;
    private readonly TextWriter? _log;

    public CycleScheduler(
        LoadedConfig<InstanceConfig> instance, IReadOnlyDictionary<string, string> environment, AuditTrail trail,
        Func<LoadedConfig<WorkflowConfig>, IReadOnlyList<ConfigIssue>>? nativeCheck, TextWriter? log)
    {
        ArgumentNullException.ThrowIfNull(instance);
        _instance = instance;
        _environment = environment;
        _trail = trail;
        _nativeCheck = nativeCheck;
        _log = log;
    }

    /// <summary>Catches up with the latest configs before a cycle that has archives, for an agent.</summary>
    public Func<CancellationToken, Task>? Refresh { get; set; }

    public TimeSpan Interval => TimeSpan.FromSeconds(_instance.Resolved!.Cycle.IntervalSec);

    /// <summary>True when the instance config asks for scheduled cycles.</summary>
    public static bool Enabled(InstanceConfig instance) =>
        instance?.Cycle.IntervalSec > 0 && !string.IsNullOrEmpty(instance.Cycle.InputDir);

    /// <summary>Runs one cycle if archives are ready. Returns its result, or null when there was nothing to do or the workflows are invalid.</summary>
    public CycleResult? RunOnce(CancellationToken ct)
    {
        IReadOnlyList<string> archives = CycleService.ScanInput(_instance);
        if (archives.Count == 0) return null;
        var store = new WorkflowStore(_instance.ResolvePath(_instance.Resolved!.WorkflowsDir));
        AuditEvents.RecordRevisions(store, _trail);
        CyclePlan plan = CycleService.Prepare(store, new LoadOptions { Environment = _environment }, _trail, Actor, WorkflowPolicy.From(_instance), _nativeCheck);
        if (plan.HasErrors)
        {
            Log($"cycle skipped: {archives.Count} archive(s) wait, but the workflows have errors: " +
                string.Join("; ", plan.Issues.Where(i => i.Severity == IssueSeverity.Error).Select(i => i.ToString())));
            return null;
        }
        using var observer = new AuditObserver(_trail, Actor);
        CycleResult result = CycleRunner.Run(CycleService.Request(_instance, plan, archives, fromInputDir: true, observer), cancellationToken: ct);
        Log($"cycle {result.CycleId}: {JsonSerializer.SerializeToNode(result.Status, PipelineJsonContext.Default.RunStatus)}, " +
            $"{result.Archives.Count} archive(s), {result.Backups.Count(b => b.Destination is not null)} backed up");
        return result;
    }

    /// <summary>Runs a cycle at once and then every interval, until <paramref name="ct"/> is cancelled. Takes a slot of <paramref name="slots"/> per cycle.</summary>
    public async Task RunAsync(SemaphoreSlim? slots, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            do
            {
                if (slots is not null) await slots.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (Refresh is not null && CycleService.ScanInput(_instance).Count > 0) await Refresh(ct).ConfigureAwait(false);
                    await Task.Run(() => RunOnce(ct), CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    slots?.Release();
                }
            }
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping.
        }
    }

    private void Log(string message) =>
        _log?.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{DateTimeOffset.UtcNow:yyyy-MM-ddTHH:mm:ssZ} {message}"));
}
