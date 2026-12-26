// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Serialization;
using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;

namespace Fbmcp.Pipeline;

/// <summary>What to run.</summary>
public sealed record RunRequest
{
    /// <summary>The loaded workflow. Its resolved copy is used to run; its hash identifies the config.</summary>
    public required LoadedConfig<WorkflowConfig> Workflow { get; init; }

    /// <summary>The archive paths.</summary>
    public required IReadOnlyList<string> Archives { get; init; }

    /// <summary>The workflow revision from the history, if it was recorded.</summary>
    public long? Revision { get; init; }

    /// <summary>The instance work folder. Each run gets <c>runs/&lt;runId&gt;/</c> inside it.</summary>
    public required string WorkDir { get; init; }

    /// <summary>Archives must be under one of these folders. Empty means no limit.</summary>
    public IReadOnlyList<string> AllowedInputRoots { get; init; } = [];

    /// <summary>Gets every run event. Called from several threads; it must be thread-safe.</summary>
    public IRunObserver? Observer { get; init; }

    /// <summary>A run id to use instead of a new one.</summary>
    public string? RunId { get; init; }

    /// <summary>The instance id, reported on every row (docs/features/bridge.md).</summary>
    public string InstanceId { get; init; } = "";

    /// <summary>The cycle this run belongs to; empty for a single run.</summary>
    public string CycleId { get; init; } = "";

    /// <summary>The instance's backup folder (absolute), reported on every row.</summary>
    public string BackupDir { get; init; } = "";

    /// <summary>
    /// In remote mode, the agent's credential for fbmcp-c. It is attached to the http reporters that send to fbmcp-c,
    /// so workflow configs never name the token (docs/features/workflow-policy.md).
    /// </summary>
    public ApiCredential? Api { get; init; }

    /// <summary>
    /// Send the finished run to fbmcp-c's <c>/ingest/runs</c> (docs/features/run-report.md). For runs that no work item
    /// started (cycles, <c>fbmcp run</c>): a work item's result goes through <c>run.result</c> instead.
    /// </summary>
    public bool ReportRun { get; init; }

    public string? FbmeLicensePath { get; init; }

    public string? FbmpLicensePath { get; init; }

    public string? FbmdrLicensePath { get; init; }

    public string? FbmaLicensePath { get; init; }

    public string? FbmqLicensePath { get; init; }

    /// <summary>
    /// The instance's runtime settings that source runs need: the proxy for API sources (docs/features/sources.md).
    /// Null: no proxy.
    /// </summary>
    public RuntimeConfig? Runtime { get; init; }

    /// <summary>Where source runs keep their cursor. Null: a file in <see cref="WorkDir"/> (work/cursors/&lt;workflow&gt;.json).</summary>
    public ISourceCursorStore? Cursors { get; init; }

    /// <summary>
    /// A scheduled read of a source: when it is read. When the source was read and is not due again, there is no run
    /// and <see cref="SourceNotDueException"/> says when it is due, so a restart does not read every source again. Null: read now.
    /// </summary>
    public SourceScheduleConfig? SourceSchedule { get; init; }

    /// <summary>
    /// Takes a run slot. A plug source calls it once its fetch is done, so hours of downloading hold no slot.
    /// Null: the caller holds a slot already, or there is no limit.
    /// </summary>
    public Func<CancellationToken, IDisposable>? TakeSlot { get; init; }

    /// <summary>
    /// Set by <see cref="Sandbox.SandboxRunner"/> only: an fbmp explain session and a supplied machine name.
    /// Internal, so no other caller (the CLI's run, the agent) can turn it on (docs/features/sandbox.md).
    /// </summary>
    internal SandboxHooks? Sandbox { get; init; }
}

/// <summary>What a sandbox run changes in <see cref="WorkflowRunner"/>.</summary>
internal sealed record SandboxHooks(Sandbox.ExplainCollector Explain, string MachineName);

[JsonConverter(typeof(JsonStringEnumConverter<RunStatus>))]
public enum RunStatus
{
    [JsonStringEnumMemberName("succeeded")] Succeeded,
    [JsonStringEnumMemberName("partiallySucceeded")] PartiallySucceeded,
    [JsonStringEnumMemberName("failed")] Failed,
    [JsonStringEnumMemberName("cancelled")] Cancelled,
}

/// <summary>How a file's bytes reached fbmp.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<FileRoute>))]
public enum FileRoute
{
    /// <summary>Not parsed.</summary>
    [JsonStringEnumMemberName("none")] None,

    /// <summary>Stored bytes read zero-copy from the archive, without a CRC check (extract.callback.skipCrcCheck, or no CRC).</summary>
    [JsonStringEnumMemberName("ranges")] Ranges,

    /// <summary>A stored or deflate range loaded by fbmp itself from the archive, with the CRC checked.</summary>
    [JsonStringEnumMemberName("compressed")] Compressed,

    /// <summary>Decoded by fbme and streamed to fbmp.</summary>
    [JsonStringEnumMemberName("stream")] Stream,

    /// <summary>Written to disk by fbme, then parsed from there.</summary>
    [JsonStringEnumMemberName("file")] File,
}

public sealed record ArchiveResult
{
    public string Path { get; init; } = "";
    public string Sha256 { get; init; } = "";
    public long Size { get; init; }

    /// <summary>fbme's status for the archive ("Ok" when it was read).</summary>
    public string Status { get; init; } = "";

    public int Files { get; init; }

    /// <summary>The archive's terminal, as reported on its rows. Null when it was not found and the archive was left out.</summary>
    public string? Terminal { get; init; }
}

/// <summary>How an archive's terminal was found (docs/features/terminals.md).</summary>
public sealed record TerminalResult
{
    public string Archive { get; init; } = "";

    /// <summary>The terminal reported on the rows; null when the archive was left out (onMissing: fail).</summary>
    public string? Terminal { get; init; }

    /// <summary>none, machineName, archiveName or archiveFile.</summary>
    public string Source { get; init; } = "";

    /// <summary>archiveFile: the archive that held the file.</summary>
    public string? HoldingArchive { get; init; }

    /// <summary>archiveFile: the file's path in that archive.</summary>
    public string? File { get; init; }

    /// <summary>Why the terminal was not found; onMissing then decided the value.</summary>
    public string? Error { get; init; }
}

/// <summary>One group of the summary (docs/features/summaries.md).</summary>
public sealed record SummaryRow
{
    /// <summary>The group columns and their values, in summary.groupBy order.</summary>
    public IReadOnlyDictionary<string, string> Group { get; init; } = new Dictionary<string, string>();

    public long Matched { get; init; }

    /// <summary>The earliest and latest timestamp in the group (epoch ns), if any record had one.</summary>
    public long? FirstTs { get; init; }

    public long? LastTs { get; init; }
}

/// <summary>One category value on one UTC day (docs/features/categories.md).</summary>
public sealed record CategoryRow
{
    /// <summary>The category name (one entry of the workflow's <c>categories.entries</c>).</summary>
    public string Name { get; init; } = "";

    public string Value { get; init; } = "";

    /// <summary>The UTC day of the matched rows, <c>yyyy-MM-dd</c>; "" when no row had a time.</summary>
    public string Day { get; init; } = "";

    public long Matched { get; init; }

    /// <summary>The earliest and latest timestamp in the group (epoch ns), if any record had one.</summary>
    public long? FirstTs { get; init; }

    public long? LastTs { get; init; }
}

/// <summary>
/// One rule's instances with one outcome, on one terminal and UTC day (docs/features/rules.md). Durations are whole
/// milliseconds; they are set only for outcomes that have a duration (completed, failed).
/// </summary>
public sealed record RuleSummaryRow
{
    public string Rule { get; init; } = "";

    /// <summary>completed, failed, timeout or abandoned.</summary>
    public string Outcome { get; init; } = "";
    public string Terminal { get; init; } = "";

    /// <summary>The UTC day of the instances' first step, <c>yyyy-MM-dd</c>.</summary>
    public string Day { get; init; } = "";
    public long Count { get; init; }
    public long DurCount { get; init; }
    public long DurSumMs { get; init; }
    public long? DurMinMs { get; init; }
    public long? DurMaxMs { get; init; }

    /// <summary>Percentiles read from <see cref="DurSketch"/>, within 1% and inside [min, max].</summary>
    public long? DurP50Ms { get; init; }
    public long? DurP95Ms { get; init; }
    public long? DurP99Ms { get; init; }

    /// <summary>The duration histogram, for merging percentiles across rows; null without durations.</summary>
    public RuleSketch? DurSketch { get; init; }

    /// <summary>The first and last instance start (epoch ns).</summary>
    public long FirstTs { get; init; }
    public long LastTs { get; init; }
}

/// <summary>A sparse duration histogram: bucket indexes ascending and their counts (docs/features/rules.md).</summary>
public sealed record RuleSketch(IReadOnlyList<int> B, IReadOnlyList<long> N);

/// <summary>One rule's counters for a run.</summary>
public sealed record RuleCounters
{
    public string Name { get; init; } = "";

    /// <summary>count, duration or sequence.</summary>
    public string Kind { get; init; } = "";

    /// <summary>Step lines buffered.</summary>
    public long Hits { get; init; }

    /// <summary>Instances that ended (the sum of the summary rows' counts).</summary>
    public long Instances { get; init; }

    /// <summary>Instances still open when the run ended, before their <c>within</c> passed. Never rows.</summary>
    public long Dropped { get; init; }

    /// <summary>Step lines without a time, not used.</summary>
    public long Untimed { get; init; }

    /// <summary>Step lines without an <c>attrs.</c> key of <c>by</c>, not used.</summary>
    public long Unkeyed { get; init; }

    /// <summary>Step lines past <c>maxHits</c>, not used.</summary>
    public long Truncated { get; init; }
}

/// <summary>The rules' results of a run (docs/features/rules.md).</summary>
public sealed record RulesResult
{
    public IReadOnlyList<RuleCounters> Rules { get; init; } = [];
    public IReadOnlyList<RuleSummaryRow> Summary { get; init; } = [];

    /// <summary>The rule row reporters' stats, when the workflow has some.</summary>
    public ReportResult? RowsReport { get; init; }

    /// <summary>The rule summary reporters' stats, when the workflow has some.</summary>
    public ReportResult? SummaryReport { get; init; }

    /// <summary>The rule rows sent to fbmcp-c as rule segments, when the report goes to fbmcp-c.</summary>
    public ReporterResult? Segments { get; init; }
}

public sealed record FileResult
{
    public string Archive { get; init; } = "";

    /// <summary>For nested archives, the inner archive. "" otherwise.</summary>
    public string InnerArchive { get; init; } = "";

    public string Path { get; init; } = "";
    public ulong Size { get; init; }
    public uint Crc32 { get; init; }
    public string Method { get; init; } = "";
    public FileRoute Route { get; init; }

    /// <summary>SHA-256 of the file's bytes, when they passed through fbmcp-w (docs/features/extraction.md).</summary>
    public string? Sha256 { get; init; }

    /// <summary>fbme's status for the file.</summary>
    public string ExtractStatus { get; init; } = "";

    /// <summary>
    /// fbme's detail for a failed status: for <c>LimitExceeded</c> which limit was hit, for <c>Unsupported</c> the
    /// method. Without it a <c>LimitExceeded</c> cannot be fixed, as each limit has its own setting.
    /// </summary>
    public long? ExtractStatusDetail { get; init; }

    /// <summary>fbmp's status for the file, when it was parsed.</summary>
    public string? ParseStatus { get; init; }

    public ulong Bytes { get; init; }
    public ulong RecordsSeen { get; init; }
    public ulong RecordsMatched { get; init; }
    public ulong RecordsMalformed { get; init; }
    public ulong BytesSkipped { get; init; }

    public string? Error { get; init; }

    [JsonIgnore]
    public bool Ok => Error is null && ExtractStatus == "Ok" && ParseStatus is "Ok";
}

public sealed record ReporterResult
{
    public string Name { get; init; } = "";
    public ulong RowsWritten { get; init; }
    public ulong BytesWritten { get; init; }
    public ulong Requests { get; init; }
    public ulong Failures { get; init; }
}

public sealed record ReportResult
{
    public ulong BytesIn { get; init; }
    public ulong RecordsIn { get; init; }
    public ulong RowsOut { get; init; }
    public ulong RowsRejected { get; init; }
    public ulong Batches { get; init; }
    public double ElapsedMs { get; init; }
    public ulong PeakMemory { get; init; }
    public IReadOnlyList<ReporterResult> Reporters { get; init; } = [];
}

/// <summary>The outcome of a run. Also written to <c>runs/&lt;runId&gt;/run.json</c>.</summary>
public sealed record RunResult
{
    public string RunId { get; init; } = "";
    public string InstanceId { get; init; } = "";
    public string CycleId { get; init; } = "";
    public string BackupDir { get; init; } = "";
    public string WorkflowId { get; init; } = "";
    public long? Revision { get; init; }
    public string ConfigHash { get; init; } = "";
    public RunStatus Status { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset FinishedAt { get; init; }
    public string RunDirectory { get; init; } = "";
    public IReadOnlyList<ArchiveResult> Archives { get; init; } = [];
    public IReadOnlyList<FileResult> Files { get; init; } = [];
    public ReportResult? Report { get; init; }

    /// <summary>What the run cost: files, records, size, rows, time, rows per second, CPU and memory (docs/features/run-stats.md).</summary>
    public RunStats? Stats { get; init; }

    /// <summary>Each archive's terminal and where it came from.</summary>
    public IReadOnlyList<TerminalResult> Terminals { get; init; } = [];

    /// <summary>The summary rows (summary.groupBy), also sent to the summary reporters if there are any.</summary>
    public IReadOnlyList<SummaryRow> Summary { get; init; } = [];

    /// <summary>The summary reporters' stats, when the workflow has summary reporters.</summary>
    public ReportResult? SummaryReport { get; init; }

    /// <summary>The category rows (categories.entries), also sent to the category reporters if there are any.</summary>
    public IReadOnlyList<CategoryRow> Categories { get; init; } = [];

    /// <summary>The category reporters' stats, when the workflow has category reporters.</summary>
    public ReportResult? CategoriesReport { get; init; }

    /// <summary>The rules' summaries and counters; null when the workflow has no rules.</summary>
    public RulesResult? Rules { get; init; }

    /// <summary>Why the run failed, if it did.</summary>
    public string? Error { get; init; }

    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>What a source run read (docs/features/sources.md). Null for archives and files.</summary>
    public SourceResult? Source { get; init; }
}

/// <summary>What a source run read. Never holds a query string, a header or a connection password.</summary>
public sealed record SourceResult
{
    /// <summary>api, db or plug.</summary>
    public string Kind { get; init; } = "";

    /// <summary>The source without secrets: scheme, host, port and path of an API; driver, host and table of a database.</summary>
    public string Name { get; init; } = "";

    /// <summary>fbma's or fbmq's status ("Ok" when the read finished).</summary>
    public string Status { get; init; } = "";

    /// <summary>The HTTP status of the request that failed, else null.</summary>
    public int? HttpStatus { get; init; }

    public uint Pages { get; init; }
    public uint Requests { get; init; }
    public ulong Bytes { get; init; }
    public ulong RecordsSeen { get; init; }

    /// <summary>Records at or before the cursor, which earlier runs read.</summary>
    public ulong RecordsOld { get; init; }

    public ulong RecordsMatched { get; init; }
    public ulong BadTimes { get; init; }

    /// <summary>The run started after a cursor from an earlier run.</summary>
    public bool Resumed { get; init; }

    /// <summary>The run stored a new cursor: the next run starts after this one.</summary>
    public bool CursorSaved { get; init; }

    /// <summary>A plug has more to fetch: the next scheduled read starts at once.</summary>
    public bool More { get; init; }

    /// <summary>The files as a plug's website gave them, in the backup folder.</summary>
    public IReadOnlyList<OriginalFile> Originals { get; init; } = [];
}
