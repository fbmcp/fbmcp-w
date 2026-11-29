// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Audit;
using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;
using Fbmcp.Config.Store;
using Fbmcp.Config.Validation;

namespace Fbmcp.Pipeline;

/// <summary>Audit entries shared by the CLI and the serve loop, so both record the same shape.</summary>
public static class AuditEvents
{
    /// <summary>A workflow was checked: its hash, the issue counts and texts, and the paths overridden (names only).</summary>
    public static void ConfigValidated(AuditTrail trail, LoadedConfig<WorkflowConfig> wf, IReadOnlyCollection<ConfigIssue> issues, string? actor = null)
    {
        ArgumentNullException.ThrowIfNull(trail);
        ArgumentNullException.ThrowIfNull(wf);
        ArgumentNullException.ThrowIfNull(issues);
        var overrides = new JsonArray(wf.Sources
            .Where(s => s.Value is LayerNames.Environment or LayerNames.CommandLine)
            .Select(s => (JsonNode?)$"{s.Key} ({s.Value})").ToArray());
        trail.Append("config.validated", new JsonObject
        {
            ["source"] = wf.Source,
            ["workflowId"] = wf.Config?.Id,
            ["hash"] = wf.Hash,
            ["errors"] = issues.Count(i => i.Severity == IssueSeverity.Error),
            ["warnings"] = issues.Count(i => i.Severity == IssueSeverity.Warning),
            ["issues"] = new JsonArray(issues.Select(i => (JsonNode?)$"{i.Path}: {i.Message}").ToArray()),
            ["overrides"] = overrides,
        }, actor: actor);
    }

    /// <summary>Records every new history revision of <paramref name="store"/>, with its changes (secrets hidden).</summary>
    public static void RecordRevisions(WorkflowStore store, AuditTrail trail)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(trail);
        store.Recorded += (revision, previous) => trail.Append("workflow.revision.recorded", new JsonObject
        {
            ["workflowId"] = revision.Config["id"]?.DeepClone(),
            ["revision"] = revision.Revision,
            ["hash"] = revision.Hash,
            ["origin"] = revision.Origin,
            ["actor"] = revision.Actor,
            ["previousRevision"] = previous?.Revision,
            ["previousHash"] = previous?.Hash,
            ["changes"] = JsonDiff.Diff(previous?.Config, revision.Config),
        });
    }
}
