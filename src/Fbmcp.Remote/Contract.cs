// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

// The bodies of docs/api/openapi.yaml. Keep the two in step.
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Fbmcp.Remote;

public sealed record WorkflowConfigDocument
{
    public string WorkflowId { get; set; } = "";
    public long Revision { get; set; }
    public JsonObject Config { get; set; } = [];
    public DateTimeOffset? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }

    /// <summary>The response's ETag, for If-Match. Not part of the body.</summary>
    [JsonIgnore]
    public string? ETag { get; set; }
}

public sealed record NativeVersionsDto
{
    public string? Fbme { get; set; }
    public string? Fbmp { get; set; }
    public string? Fbmdr { get; set; }
    public string? FbmdrFeatures { get; set; }

    /// <summary>What the agent keeps: the portal's Coverage page shows it.</summary>
    public AgentStorageDto? Storage { get; set; }
}

/// <summary>The agent's archive store, which is its backup folder.</summary>
public sealed record AgentStorageDto
{
    /// <summary>Days a backup is kept (<c>backup.retentionDays</c>); null when backups are kept for ever.</summary>
    public int? RetentionDays { get; set; }

    /// <summary>Bytes in the backup folder.</summary>
    public long StorageBytes { get; set; }

    /// <summary>Archives in the backup folder.</summary>
    public int Archives { get; set; }
}

public sealed record ModuleLicenseDto
{
    public string Product { get; set; } = "";
    public string State { get; set; } = "";
    public bool Usable { get; set; }
    public bool InGrace { get; set; }
    public bool ExpiringSoon { get; set; }
    public long? ExpiresAt { get; set; }
    public string? Customer { get; set; }
    public string? LicenseId { get; set; }
}

public sealed record AgentLicensesDto
{
    public ModuleLicenseDto? FbmcpW { get; set; }
    public ModuleLicenseDto? Fbme { get; set; }
    public ModuleLicenseDto? Fbmp { get; set; }
    public ModuleLicenseDto? Fbmdr { get; set; }

    /// <summary>Only for API sources. Null when the library is not on this machine.</summary>
    public ModuleLicenseDto? Fbma { get; set; }

    /// <summary>Only for database sources. Null when the library is not on this machine.</summary>
    public ModuleLicenseDto? Fbmq { get; set; }
}

public sealed record AgentRegistration
{
    public string AgentId { get; set; } = "";

    /// <summary>Random per process. The API refuses (409) a second active session of the same agent id: two instances with one id.</summary>
    public string? SessionId { get; set; }

    public string? Host { get; set; }
    public string? FbmcpVersion { get; set; }
    public NativeVersionsDto? Native { get; set; }
    public IReadOnlyList<string> Workflows { get; set; } = [];
    public int MaxConcurrentRuns { get; set; }
    public AgentLicensesDto? Licenses { get; set; }
}

public sealed record AgentWorkflowList
{
    public IReadOnlyList<string> Workflows { get; set; } = [];

    /// <summary>The latest config revision of each workflow; 0 when it has none.</summary>
    public IReadOnlyDictionary<string, long> Revisions { get; set; } = new Dictionary<string, long>();

    /// <summary>Stands for all of the above. Sent with each poll, which ends when it no longer holds.</summary>
    public string State { get; set; } = "";
}

/// <summary>The answer to a poll: a work item, or null when there is none (204).</summary>
/// <param name="Configs">The state of the agent's workflows and configs now (<see cref="AgentWorkflowList.State"/>); null: not told.</param>
public sealed record WorkPoll(WorkItem? Item, string? Configs);

public sealed record WorkItem
{
    public string WorkId { get; set; } = "";
    public string WorkflowId { get; set; } = "";
    public long? Revision { get; set; }
    public IReadOnlyList<string> Archives { get; set; } = [];
    public IReadOnlyList<string> Sets { get; set; } = [];
    public string? RequestedBy { get; set; }
    public string? RequestId { get; set; }
}

public sealed record ClaimRequest
{
    public string AgentId { get; set; } = "";
}

public sealed record RenewRequest
{
    public string AgentId { get; set; } = "";
    public string LeaseId { get; set; } = "";
    public string? RunId { get; set; }
}

public sealed record Lease
{
    public string LeaseId { get; set; } = "";
    public int LeaseSeconds { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public bool CancelRequested { get; set; }
}

/// <summary>The run that is about to read a workflow's source.</summary>
public sealed record SourceLeaseRequest
{
    public string RunId { get; set; } = "";
}

/// <summary>The read lease of a source, and the cursor the read starts after.</summary>
public sealed record SourceLease
{
    public string RunId { get; set; } = "";
    public int LeaseSeconds { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public SourceCursorDocument? Cursor { get; set; }
}

public sealed record SourceCursorDocument
{
    public string Fingerprint { get; set; } = "";
    public string Cursor { get; set; } = "";
    public string? RunId { get; set; }
    public DateTimeOffset? SavedAt { get; set; }
}

/// <summary>Where a run that read the whole source ended; stored once fbmcp-c holds <see cref="Rows"/> rows of it.</summary>
public sealed record SourceCursorSave
{
    public string RunId { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public string Cursor { get; set; } = "";
    public long? Rows { get; set; }
}

public sealed record RemoteRunEvent
{
    public long Seq { get; set; }
    public string Type { get; set; } = "";
    public DateTimeOffset Time { get; set; }
    public JsonObject Data { get; set; } = [];
}

public sealed record RunEventBatch
{
    public string AgentId { get; set; } = "";
    public string WorkId { get; set; } = "";
    public IReadOnlyList<RemoteRunEvent> Events { get; set; } = [];
}

public sealed record AuditBatch
{
    public string AgentId { get; set; } = "";
    public IReadOnlyList<JsonObject> Entries { get; set; } = [];
}

public sealed record AuditBatchResult
{
    public long AcceptedThroughSeq { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(WorkflowConfigDocument))]
[JsonSerializable(typeof(ModuleLicenseDto))]
[JsonSerializable(typeof(AgentLicensesDto))]
[JsonSerializable(typeof(AgentRegistration))]
[JsonSerializable(typeof(AgentWorkflowList))]
[JsonSerializable(typeof(WorkItem))]
[JsonSerializable(typeof(ClaimRequest))]
[JsonSerializable(typeof(RenewRequest))]
[JsonSerializable(typeof(Lease))]
[JsonSerializable(typeof(RunEventBatch))]
[JsonSerializable(typeof(AuditBatch))]
[JsonSerializable(typeof(AuditBatchResult))]
[JsonSerializable(typeof(SourceLeaseRequest))]
[JsonSerializable(typeof(SourceLease))]
[JsonSerializable(typeof(SourceCursorSave))]
public sealed partial class RemoteJsonContext : JsonSerializerContext;
