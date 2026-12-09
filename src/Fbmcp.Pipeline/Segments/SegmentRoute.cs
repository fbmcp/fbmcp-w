// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Fbmcp.Pipeline.Segments;

/// <summary>
/// Picks the row reporters that send to fbmcp-c and routes them through segments instead of fbmdr's JSON
/// (docs/features/segments.md). A reporter is fbmcp-c's when it is an http reporter whose URL path ends in /ingest/rows;
/// fbmdr keeps every other reporter, so user-defined destinations still get JSON.
/// </summary>
internal static partial class SegmentRoute
{
    [GeneratedRegex(@"\$\{env:([A-Za-z_][A-Za-z0-9_]*)\}")]
    private static partial Regex EnvReference();

    /// <summary>
    /// The segment target and the fbmdr config of the remaining reporters (null when none remain).
    /// Set FBMCP_SEGMENTS=0 to keep every reporter on fbmdr.
    /// </summary>
    public static (SegmentTarget? Target, string? Others) Split(string fbmdrConfig)
    {
        if (Environment.GetEnvironmentVariable("FBMCP_SEGMENTS") == "0"
            || JsonNode.Parse(fbmdrConfig) is not JsonObject config || config["reporters"] is not JsonArray reporters)
        {
            return (null, fbmdrConfig);
        }
        SegmentTarget? target = null;
        for (int i = reporters.Count - 1; i >= 0; i--)
        {
            if (reporters[i] is not JsonObject r || (string?)r["type"] != "http" || (string?)r["url"] is not { } url
                || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
                || !uri.AbsolutePath.TrimEnd('/').EndsWith("/ingest/rows", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string path = uri.AbsolutePath.TrimEnd('/');
            var segments = new UriBuilder(uri) { Path = path[..^"/rows".Length] + "/segments" }.Uri;
            string? token = r["auth"] is JsonObject auth && (string?)auth["type"] == "bearer" ? Expand((string?)auth["token"]) : null;
            target ??= new SegmentTarget(segments, token);
            reporters.RemoveAt(i);
        }
        return target is null ? (null, fbmdrConfig) : (target, reporters.Count == 0 ? null : config.ToJsonString());
    }

    /// <summary>
    /// Where a snapshot run's commit goes: /ingest/snapshots next to the last report reporter to fbmcp-c's /ingest/rows,
    /// with its bearer token (docs/features/datasets.md). Null when no reporter goes to fbmcp-c. FBMCP_SEGMENTS does not
    /// matter: the rows may travel as JSON, the commit is the same.
    /// </summary>
    public static SegmentTarget? Snapshot(string fbmdrConfig)
    {
        if (JsonNode.Parse(fbmdrConfig) is not JsonObject config || config["reporters"] is not JsonArray reporters) return null;
        for (int i = reporters.Count - 1; i >= 0; i--)
        {
            if (reporters[i] is not JsonObject r || (string?)r["type"] != "http" || (string?)r["url"] is not { } url
                || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
                || !uri.AbsolutePath.TrimEnd('/').EndsWith("/ingest/rows", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string path = uri.AbsolutePath.TrimEnd('/');
            string? token = r["auth"] is JsonObject auth && (string?)auth["type"] == "bearer" ? Expand((string?)auth["token"]) : null;
            return new SegmentTarget(new UriBuilder(uri) { Path = path[..^"/rows".Length] + "/snapshots" }.Uri, token);
        }
        return null;
    }

    /// <summary>
    /// Where a finished run is reported: /ingest/runs next to the last reporter to fbmcp-c's /ingest/rows, with its bearer
    /// token. Null without such a reporter or without a token, so an agent that is not remote-enabled reports nothing
    /// (docs/features/run-report.md).
    /// </summary>
    public static SegmentTarget? Runs(string fbmdrConfig) =>
        Snapshot(fbmdrConfig) is { Token.Length: > 0 } t
            ? t with { Url = new UriBuilder(t.Url) { Path = t.Url.AbsolutePath.TrimEnd('/')[..^"/snapshots".Length] + "/runs" }.Uri }
            : null;

    /// <summary>fbmcp-c's /ingest/measures next to its /ingest/segments, with the same token (docs/features/measures.md).</summary>
    public static SegmentTarget Measures(SegmentTarget segments)
    {
        string path = segments.Url.AbsolutePath.TrimEnd('/');
        return segments with { Url = new UriBuilder(segments.Url) { Path = path[..^"/segments".Length] + "/measures" }.Uri };
    }

    private static string? Expand(string? value) => value is null ? null
        : EnvReference().Replace(value, m => Environment.GetEnvironmentVariable(m.Groups[1].Value) ?? "");
}
