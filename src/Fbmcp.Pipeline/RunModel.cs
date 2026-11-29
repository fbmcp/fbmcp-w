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
}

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

    /// <summary>SHA-256 of the file's bytes, when they passed through fbmcp-w (docs/plan.md, 7).</summary>
    public string? Sha256 { get; init; }

    /// <summary>fbme's status for the file.</summary>
    public string ExtractStatus { get; init; } = "";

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

    /// <summary>Why the run failed, if it did.</summary>
    public string? Error { get; init; }

    public IReadOnlyList<string> Warnings { get; init; } = [];
}
