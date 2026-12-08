// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Config.Model;

namespace Fbmcp.Config.Loading;

/// <summary>
/// The agent's own credential for fbmcp-c, attached by fbmcp-w to every http reporter that sends to fbmcp-c
/// (same scheme, host and port as <c>remote.baseUrl</c>). Workflow configs come from the API, so they never name the
/// token: the workflow policy refuses <c>${env:FBMCP_API_TOKEN}</c> (docs/features/workflow-policy.md).
/// </summary>
public sealed record ApiCredential(Uri BaseUrl, RemoteAuthType Type, string HeaderName, string Token)
{
    /// <summary>The credential of an instance in remote mode, or null.</summary>
    public static ApiCredential? From(LoadedConfig<InstanceConfig> instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        if (instance.Resolved is not { Remote: { Enabled: true } remote }
            || !Uri.TryCreate(remote.BaseUrl, UriKind.Absolute, out Uri? baseUrl)
            || string.IsNullOrEmpty(remote.Auth.Token))
        {
            return null;
        }
        return new ApiCredential(baseUrl, remote.Auth.Type, remote.Auth.HeaderName, remote.Auth.Token);
    }

    /// <summary>True when <paramref name="url"/> is on fbmcp-c: the same scheme, host and port as the base URL.</summary>
    public bool Serves(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? u)
        && u.Scheme == BaseUrl.Scheme
        && string.Equals(u.Host, BaseUrl.Host, StringComparison.OrdinalIgnoreCase)
        && u.Port == BaseUrl.Port;

    /// <summary>
    /// A copy of <paramref name="workflow"/> (the resolved copy, used to run) whose http reporters to fbmcp-c carry
    /// this credential. Any auth such a reporter names itself is replaced.
    /// </summary>
    public WorkflowConfig Attach(WorkflowConfig workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        var report = (JsonObject)workflow.Report.DeepClone();
        if (report["reporters"] is JsonArray reporters) AttachAll(reporters);
        var result = workflow with
        {
            Report = report,
            Summary = workflow.Summary with { Reporters = AttachAll((JsonArray)workflow.Summary.Reporters.DeepClone()) },
            Categories = workflow.Categories with { Reporters = AttachAll((JsonArray)workflow.Categories.Reporters.DeepClone()) },
        };
        if (workflow.Rules is { } rules)
        {
            result = result with
            {
                Rules = rules with
                {
                    RowReporters = AttachAll((JsonArray)rules.RowReporters.DeepClone()),
                    SummaryReporters = AttachAll((JsonArray)rules.SummaryReporters.DeepClone()),
                },
            };
        }
        return result;
    }

    private JsonArray AttachAll(JsonArray reporters)
    {
        foreach (JsonObject r in reporters.OfType<JsonObject>())
        {
            if (Text(r["type"]) != "http" || !Serves(Text(r["url"])))
            {
                continue;
            }
            if (Type == RemoteAuthType.Bearer)
            {
                r["auth"] = new JsonObject { ["type"] = "bearer", ["token"] = Token };
            }
            else
            {
                r.Remove("auth");
                var headers = r["headers"] as JsonObject ?? new JsonObject();
                headers[HeaderName] = Token;
                r["headers"] = headers;
            }
        }
        return reporters;
    }

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue(out string? s) ? s : null;
}
