// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Remote;

/// <summary>The calls fbmcp-w makes to the remote API (docs/api/openapi.yaml). All outbound.</summary>
public interface IRemoteApi
{
    /// <summary>The latest config, or null if the API has none yet (404).</summary>
    Task<WorkflowConfigDocument?> GetConfigAsync(string workflowId, CancellationToken ct);

    /// <summary>One exact revision, or null (404).</summary>
    Task<WorkflowConfigDocument?> GetConfigRevisionAsync(string workflowId, long revision, CancellationToken ct);

    /// <remarks>Throws <see cref="RemoteConflictException"/> (409) when another instance is active with the same agent id.</remarks>
    Task RegisterAsync(AgentRegistration registration, CancellationToken ct);

    /// <summary>The workflows currently assigned to this agent, with the latest revision of each, or null if the API does not say (404).</summary>
    Task<AgentWorkflowList?> GetAssignedWorkflowsAsync(string agentId, CancellationToken ct) =>
        Task.FromResult<AgentWorkflowList?>(null);

    /// <summary>Waits for a work item. Ends early when the agent's workflows or configs are no longer in the state <paramref name="configs"/>.</summary>
    Task<WorkPoll> PollWorkAsync(string agentId, int waitSeconds, string configs, CancellationToken ct);

    /// <summary>The lease, or null if another agent holds the item (409).</summary>
    Task<Lease?> ClaimAsync(string workId, ClaimRequest request, CancellationToken ct);

    /// <summary>The renewed lease, or null if it was lost (409).</summary>
    Task<Lease?> RenewAsync(string workId, RenewRequest request, CancellationToken ct);

    Task PostRunEventsAsync(string runId, RunEventBatch batch, CancellationToken ct);

    Task<AuditBatchResult> PostAuditBatchAsync(AuditBatch batch, CancellationToken ct);

    /// <summary>
    /// Takes or renews the read lease of a workflow's source for a run, with the stored cursor.
    /// Throws <see cref="RemoteApiException"/> with status 409 when another agent reads the source.
    /// </summary>
    Task<SourceLease> TakeSourceLeaseAsync(string workflowId, SourceLeaseRequest request, CancellationToken ct);

    /// <summary>Ends a run's read lease without a cursor. A repeat changes nothing.</summary>
    Task ReleaseSourceLeaseAsync(string workflowId, string runId, CancellationToken ct);

    /// <summary>
    /// Stores the cursor and ends the lease. False (409) while fbmcp-c has not stored every row of the run yet.
    /// Throws <see cref="RemoteApiException"/> with status 412 when the run lost its lease.
    /// </summary>
    Task<bool> SaveSourceCursorAsync(string workflowId, SourceCursorSave save, CancellationToken ct);
}

/// <summary>The API answered with an error, or could not be reached.</summary>
public class RemoteApiException : Exception
{
    public RemoteApiException()
    {
    }

    public RemoteApiException(string message) : base(message)
    {
    }

    public RemoteApiException(string message, Exception inner) : base(message, inner)
    {
    }

    public RemoteApiException(int? status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }

    /// <summary>The HTTP status, or null when no response came.</summary>
    public int? Status { get; }
}

/// <summary>401 or 403: the token or key was refused. Not retried.</summary>
public sealed class RemoteAuthException : RemoteApiException
{
    public RemoteAuthException()
    {
    }

    public RemoteAuthException(string message) : base(message)
    {
    }

    public RemoteAuthException(string message, Exception inner) : base(message, inner)
    {
    }

    public RemoteAuthException(int status, string message) : base(status, message)
    {
    }
}

/// <summary>412: the remote config changed since the revision a push was based on.</summary>
public sealed class RemoteConflictException : RemoteApiException
{
    public RemoteConflictException()
    {
    }

    public RemoteConflictException(string message) : base(message)
    {
    }

    public RemoteConflictException(string message, Exception inner) : base(message, inner)
    {
    }

    public RemoteConflictException(int status, string message) : base(status, message)
    {
    }
}
