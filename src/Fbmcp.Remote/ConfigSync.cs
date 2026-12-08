// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Audit;
using Fbmcp.Config.Json;
using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;
using Fbmcp.Config.Store;
using Fbmcp.Config.Validation;

namespace Fbmcp.Remote;

public enum SyncOutcome
{
    /// <summary>Local and remote hold the same config.</summary>
    Unchanged,

    /// <summary>Neither side has the workflow.</summary>
    Nothing,

    /// <summary>The remote change was pulled.</summary>
    Pulled,

    /// <summary>Both changed; the remote won and the local version was kept in history.</summary>
    RemoteWon,

    /// <summary>The remote config failed validation; the local one was kept.</summary>
    PullRejected,

    /// <summary>The API could not be reached or answered with an error.</summary>
    Failed,
}

public sealed record SyncResult(string WorkflowId, SyncOutcome Outcome, string? LocalHash, string? RemoteHash, string? Message = null)
{
    public IReadOnlyList<ConfigIssue> Issues { get; init; } = [];
}

/// <summary>
/// Keeps local workflow files in step with the remote API (docs/features/config-sync.md). The remote is the only
/// source: configs are stored in the portal, and the agent never sends one (an agent token must not be able to change
/// what other agents run). Per workflow it remembers the hash it last took (the base, in
/// <c>history/&lt;id&gt;.sync.json</c>). When the remote differs, it is pulled; a local change since the base is kept
/// in the history as <c>local-overridden</c>.
/// A pulled config is validated before it is written; an invalid one is rejected and the local file kept.
/// Every outcome is recorded in the audit trail. Sync ignores <c>FBMCP__</c> overrides.
/// </summary>
public sealed class ConfigSync
{
    private readonly WorkflowStore _store;
    private readonly IRemoteApi _api;
    private readonly AuditTrail _trail;
    private readonly string _actor;
    private readonly LoadOptions _options;
    private readonly WorkflowPolicy? _policy;
    private readonly Func<LoadedConfig<WorkflowConfig>, IReadOnlyList<ConfigIssue>>? _nativeCheck;

    /// <param name="environment">For <c>${env:}</c> references while validating. <c>FBMCP__</c> overrides are dropped.</param>
    /// <param name="policy">What a workflow may do on this instance (WorkflowPolicy); null when it is not in remote mode.</param>
    /// <param name="nativeCheck">Extra checks with the native libraries for pulled configs (NativeValidator), if loaded.</param>
    public ConfigSync(
        WorkflowStore store, IRemoteApi api, AuditTrail trail, string actor,
        IReadOnlyDictionary<string, string> environment, WorkflowPolicy? policy,
        Func<LoadedConfig<WorkflowConfig>, IReadOnlyList<ConfigIssue>>? nativeCheck = null)
    {
        _store = store;
        _api = api;
        _trail = trail;
        _actor = actor;
        _policy = policy;
        _nativeCheck = nativeCheck;
        _options = new LoadOptions
        {
            Environment = environment
                .Where(e => !e.Key.StartsWith(ConfigLoader.EnvPrefix, StringComparison.OrdinalIgnoreCase))
                .ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal),
        };
    }

    /// <summary>Syncs one workflow. API errors become a <see cref="SyncOutcome.Failed"/> result; audit errors throw.</summary>
    public async Task<SyncResult> SyncAsync(string workflowId, CancellationToken ct)
    {
        try
        {
            State s = await ReadStateAsync(workflowId, ct).ConfigureAwait(false);
            if (s.Remote is null)
            {
                return new SyncResult(workflowId, SyncOutcome.Nothing, s.LocalHash, null,
                    s.Local is null ? null : "the API has no config for this workflow; the local file is never sent: store the config in the portal");
            }
            if (s.LocalHash == s.RemoteHash)
            {
                WriteBase(workflowId, s.LocalHash!, s.Remote.Revision);
                return new SyncResult(workflowId, SyncOutcome.Unchanged, s.LocalHash, s.RemoteHash);
            }
            return Pull(workflowId, s, conflict: s.Local is not null && s.LocalHash != s.BaseHash);
        }
        catch (RemoteApiException ex)
        {
            return Failed(workflowId, ex);
        }
    }

    /// <summary>Takes the remote config, whatever changed locally. The local version is kept in history.</summary>
    public async Task<SyncResult> PullAsync(string workflowId, CancellationToken ct)
    {
        try
        {
            State s = await ReadStateAsync(workflowId, ct).ConfigureAwait(false);
            if (s.Remote is null) return new SyncResult(workflowId, SyncOutcome.Nothing, s.LocalHash, null, "the API has no config for this workflow");
            if (s.LocalHash == s.RemoteHash) return new SyncResult(workflowId, SyncOutcome.Unchanged, s.LocalHash, s.RemoteHash);
            return Pull(workflowId, s, conflict: s.Local is not null && s.LocalHash != s.BaseHash);
        }
        catch (RemoteApiException ex)
        {
            return Failed(workflowId, ex);
        }
    }

    /// <summary>The differences from the local to the remote config (secrets hidden), or null if the API has none.</summary>
    public async Task<JsonArray?> DiffAsync(string workflowId, CancellationToken ct)
    {
        State s = await ReadStateAsync(workflowId, ct).ConfigureAwait(false);
        if (s.Remote is null) return null;
        return JsonDiff.Diff(s.Local is null ? null : Model(s.Local), Model(s.RemoteLoaded!));
    }

    /// <summary>One exact remote revision, loaded and validated as if it were the workflow file. Not written.</summary>
    public async Task<(LoadedConfig<WorkflowConfig>? Workflow, IReadOnlyList<ConfigIssue> Issues)> LoadRevisionAsync(
        string workflowId, long revision, LoadOptions options, CancellationToken ct)
    {
        WorkflowConfigDocument? doc = await _api.GetConfigRevisionAsync(workflowId, revision, ct).ConfigureAwait(false);
        if (doc is null)
        {
            return (null, [ConfigIssue.Error(workflowId, "", $"the API has no revision {revision}")]);
        }
        LoadedConfig<WorkflowConfig> loaded = ConfigLoader.LoadWorkflow(_store.PathOf(workflowId), options, WithRevision(doc));
        return (loaded, Validate(loaded));
    }

    private sealed record State(
        LoadedConfig<WorkflowConfig>? Local, string? LocalHash,
        WorkflowConfigDocument? Remote, LoadedConfig<WorkflowConfig>? RemoteLoaded, string? RemoteHash,
        string? BaseHash);

    private async Task<State> ReadStateAsync(string id, CancellationToken ct)
    {
        string path = _store.PathOf(id);
        LoadedConfig<WorkflowConfig>? local = File.Exists(path) ? _store.Load(id, _options) : null;
        if (local is { Config: null })
        {
            throw new RemoteApiException(null, $"The local workflow file cannot be read: {string.Join("; ", local.Issues)}");
        }
        WorkflowConfigDocument? remote = await _api.GetConfigAsync(id, ct).ConfigureAwait(false);
        LoadedConfig<WorkflowConfig>? remoteLoaded = remote is null ? null : ConfigLoader.LoadWorkflow(path, _options, WithRevision(remote));
        string? remoteHash = remoteLoaded?.Hash;
        if (remoteLoaded is { Config: null })
        {
            // Not even readable as a workflow: treat as changed, so a pull rejects it with its reasons.
            remoteHash = "unreadable:" + CanonicalJson.HashText(remote!.Config.ToJsonString());
        }
        return new State(local, local?.Hash, remote, remoteLoaded, remoteHash, ReadBase(id));
    }

    private SyncResult Pull(string id, State s, bool conflict)
    {
        LoadedConfig<WorkflowConfig> remote = s.RemoteLoaded!;
        IReadOnlyList<ConfigIssue> issues = remote.Config is null ? remote.Issues : Validate(remote);
        if (remote.Config is null || issues.Any(i => i.Severity == IssueSeverity.Error))
        {
            _trail.Append("config.pull.rejected", new JsonObject
            {
                ["workflowId"] = id,
                ["remoteRevision"] = s.Remote!.Revision,
                ["remoteHash"] = s.RemoteHash,
                ["issues"] = new JsonArray(issues.Select(i => (JsonNode?)$"{i.Path}: {i.Message}").ToArray()),
            }, actor: _actor);
            return new SyncResult(id, SyncOutcome.PullRejected, s.LocalHash, s.RemoteHash,
                "the remote config has errors; the local config was kept") { Issues = issues };
        }

        WorkflowRevision? kept = null;
        if (s.Local is not null)
        {
            // Whatever the local file holds now is in the history before it is replaced.
            kept = _store.Snapshot(id, conflict ? RevisionOrigins.LocalOverridden : RevisionOrigins.Local, _actor);
        }
        WorkflowConfig config = remote.Config with { Revision = Math.Max(s.Remote!.Revision, remote.Config.Revision) };
        WorkflowRevision saved = _store.Save(config, RevisionOrigins.Remote, s.Remote.UpdatedBy is { Length: > 0 } by ? $"remote:{by}" : "remote");
        WriteBase(id, s.RemoteHash!, s.Remote.Revision);

        JsonArray changes = JsonDiff.Diff(s.Local is null ? null : Model(s.Local), Model(remote));
        if (conflict)
        {
            _trail.Append("config.conflict", new JsonObject
            {
                ["workflowId"] = id,
                ["localHash"] = s.LocalHash,
                ["remoteHash"] = s.RemoteHash,
                ["baseHash"] = s.BaseHash,
                ["winner"] = "remote",
                ["localKeptAsRevision"] = kept?.Revision,
            }, actor: _actor);
        }
        _trail.Append("config.pulled", new JsonObject
        {
            ["workflowId"] = id,
            ["hash"] = s.RemoteHash,
            ["remoteRevision"] = s.Remote.Revision,
            ["localRevision"] = saved.Revision,
            ["previousLocalHash"] = s.LocalHash,
            ["changes"] = changes,
        }, actor: _actor);
        return new SyncResult(id, conflict ? SyncOutcome.RemoteWon : SyncOutcome.Pulled, s.RemoteHash, s.RemoteHash,
            conflict ? $"both changed: the remote won; the local version is kept as revision {kept?.Revision}" : $"pulled remote revision {s.Remote.Revision}");
    }

    private SyncResult Failed(string id, RemoteApiException ex)
    {
        _trail.Append("config.sync.failed", new JsonObject { ["workflowId"] = id, ["status"] = ex.Status, ["error"] = ex.Message }, actor: _actor);
        return new SyncResult(id, SyncOutcome.Failed, null, null, ex.Message);
    }

    /// <summary>All checks of a workflow on this instance: its own issues, the validator, the policy, then the native check.</summary>
    public List<ConfigIssue> Validate(LoadedConfig<WorkflowConfig> wf) => ConfigValidator.ValidateWorkflow(wf, _policy, _nativeCheck);

    private static JsonObject WithRevision(WorkflowConfigDocument doc)
    {
        var config = (JsonObject)doc.Config.DeepClone();
        config["revision"] = doc.Revision;
        return config;
    }

    private static JsonObject Model(LoadedConfig<WorkflowConfig> wf) =>
        (JsonObject)JsonSerializer.SerializeToNode(wf.Config!, ConfigJson.Context.WorkflowConfig)!;

    /// <summary>Next to the history folder, not in it: every file in <c>history/&lt;id&gt;/</c> is a revision.</summary>
    private string BaseFile(string id) => Path.Combine(_store.Directory, "history", id + ".sync.json");

    private string? ReadBase(string id)
    {
        string file = BaseFile(id);
        if (!File.Exists(file)) return null;
        try
        {
            return JsonNode.Parse(File.ReadAllText(file))?["hash"]?.GetValue<string>();
        }
        catch (JsonException)
        {
            return null; // No usable base: a difference is then treated as a conflict, and the remote wins.
        }
    }

    private void WriteBase(string id, string hash, long remoteRevision)
    {
        string file = BaseFile(id);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var o = new JsonObject { ["hash"] = hash, ["remoteRevision"] = remoteRevision, ["syncedAt"] = DateTimeOffset.UtcNow.ToString("O") };
        string temp = file + ".tmp";
        File.WriteAllText(temp, o.ToJsonString() + "\n");
        File.Move(temp, file, overwrite: true);
    }
}
