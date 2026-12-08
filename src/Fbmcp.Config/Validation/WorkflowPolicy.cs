// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Config.Json;
using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;

namespace Fbmcp.Config.Validation;

/// <summary>
/// What a workflow may do on an instance in remote mode (docs/features/workflow-policy.md). Workflow configs come
/// from the API there, so a config must not be able to load code, read secrets from the environment, write files
/// anywhere or send rows to any host. The instance config, which only the machine's operator writes, lists what is
/// allowed: <c>runtime.allowedPlugins</c>, <c>allowedEnv</c>, <c>allowedOutputRoots</c> and <c>allowedReportHosts</c>.
/// </summary>
public sealed class WorkflowPolicy
{
    /// <summary>Environment variables no workflow may read, whatever allowedEnv says.</summary>
    public static IReadOnlyList<string> NeverEnv { get; } = ["FBMCP_API_TOKEN", "FBMCP_AUDIT_KEY"];

    /// <summary>Prefixes of environment variables no workflow may read.</summary>
    public static IReadOnlyList<string> NeverEnvPrefixes { get; } = ["KEYCLOAK_", ConfigLoader.EnvPrefix];

    private readonly HashSet<string> _plugins;
    private readonly HashSet<string> _env;
    private readonly HashSet<string> _neverEnv;
    private readonly List<string> _outputRoots;
    private readonly HashSet<string> _hosts;

    private WorkflowPolicy(
        IEnumerable<string> plugins, IEnumerable<string> env, IEnumerable<string> neverEnv, IEnumerable<string> outputRoots,
        IEnumerable<string> hosts)
    {
        _plugins = new HashSet<string>(plugins.Select(p => RealPaths.Of(Path.GetFullPath(p))),
            RealPaths.Comparison == StringComparison.Ordinal ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        _env = new HashSet<string>(env, StringComparer.Ordinal);
        _neverEnv = new HashSet<string>(neverEnv, StringComparer.Ordinal);
        _outputRoots = outputRoots.Distinct().ToList();
        _hosts = new HashSet<string>(hosts, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The policy of an instance, or null when it is not in remote mode: then every workflow is a local file the
    /// operator wrote, and nothing is restricted.
    /// </summary>
    public static WorkflowPolicy? From(LoadedConfig<InstanceConfig> instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        if (instance.Config is not { Remote.Enabled: true } c || instance.Resolved is not { } r)
        {
            return null;
        }
        var hosts = new List<string>(r.Runtime.AllowedReportHosts);
        if (Uri.TryCreate(r.Remote.BaseUrl, UriKind.Absolute, out Uri? api))
        {
            hosts.Add(api.Host);
        }
        // The variables that hold this instance's own secrets are never readable either, whatever their name.
        var instanceSecrets = new JsonObject
        {
            ["token"] = c.Remote.Auth.Token,
            ["hmacKey"] = c.Audit.HmacKey,
        };
        return new WorkflowPolicy(
            r.Runtime.AllowedPlugins.Select(instance.ResolvePath),
            r.Runtime.AllowedEnv,
            NeverEnv.Concat(EnvReferences.Find(instanceSecrets).Select(f => f.Name)),
            r.Runtime.AllowedOutputRoots.Select(instance.ResolvePath).Append(instance.ResolvePath(r.Runtime.WorkDir)),
            hosts);
    }

    /// <summary>The errors of <paramref name="loaded"/> against this policy. Empty means it may run here.</summary>
    public IReadOnlyList<ConfigIssue> Check(LoadedConfig<WorkflowConfig> loaded)
    {
        ArgumentNullException.ThrowIfNull(loaded);
        var issues = new List<ConfigIssue>();
        if (loaded.Config is not { } c)
        {
            return issues;
        }
        void Error(string path, string message) => issues.Add(ConfigIssue.Error(loaded.Source, path, message));

        // Environment references are checked on the config as written, before they are replaced.
        var written = (JsonObject)JsonSerializer.SerializeToNode(c, ConfigJson.Context.WorkflowConfig)!;
        foreach (var (path, name) in EnvReferences.Find(written))
        {
            if (!EnvAllowed(name))
                Error(path, $"reads environment variable {name}, which runtime.allowedEnv of this instance does not list");
        }

        // Paths and URLs are checked on the resolved copy: that is what would run.
        WorkflowConfig r = loaded.Resolved ?? c;
        for (int i = 0; i < r.Parse.Plugins.Count; i++)
        {
            CheckPlugin(loaded, $"parse.plugins[{i}]", r.Parse.Plugins[i], Error);
        }
        if (r.Report["runtime"]?["plugin_dirs"] is JsonArray dirs)
        {
            for (int i = 0; i < dirs.Count; i++)
            {
                CheckPlugin(loaded, $"report.runtime.plugin_dirs[{i}]", Text(dirs[i]) ?? "", Error);
            }
        }
        CheckReporters(loaded, "report.reporters", r.Report["reporters"] as JsonArray, Error);
        CheckReporters(loaded, "summary.reporters", r.Summary.Reporters, Error);
        CheckReporters(loaded, "categories.reporters", r.Categories.Reporters, Error);
        if (r.Rules is { } rules)
        {
            CheckReporters(loaded, "rules.rowReporters", rules.RowReporters, Error);
            CheckReporters(loaded, "rules.summaryReporters", rules.SummaryReporters, Error);
        }
        return issues;
    }

    private bool EnvAllowed(string name) =>
        _env.Contains(name)
        && !_neverEnv.Contains(name)
        && !NeverEnvPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    private void CheckPlugin(LoadedConfig<WorkflowConfig> loaded, string path, string value, Action<string, string> error)
    {
        if (value.Length == 0 || !_plugins.Contains(RealPaths.Of(loaded.ResolvePath(value))))
            error(path, $"'{value}' is not listed in runtime.allowedPlugins of this instance");
    }

    private void CheckReporters(LoadedConfig<WorkflowConfig> loaded, string at, JsonArray? reporters, Action<string, string> error)
    {
        if (reporters is null)
        {
            return;
        }
        for (int i = 0; i < reporters.Count; i++)
        {
            if (reporters[i] is not JsonObject reporter)
            {
                continue;
            }
            string p = $"{at}[{i}]";
            if (Text(reporter["plugin"]) is { Length: > 0 } plugin)
            {
                CheckPlugin(loaded, $"{p}.plugin", plugin, error);
            }
            foreach (string key in (string[])["path", "dead_letter_path", "ca_file"])
            {
                if (Text(reporter[key]) is { Length: > 0 } file && file != "-" && !UnderOutputRoot(loaded.ResolvePath(file)))
                    error($"{p}.{key}", $"'{file}' is not under runtime.workDir or runtime.allowedOutputRoots of this instance");
            }
            if (reporter["url"] is { } url)
            {
                CheckUrl($"{p}.url", Text(url), error);
            }
            if (reporter["proxy"] is { } proxy && Text(proxy) is not (null or ""))
            {
                CheckUrl($"{p}.proxy", Text(proxy), error);
            }
            if (reporter["verify_tls"] is JsonValue tls && tls.TryGetValue(out bool verify) && !verify)
                error($"{p}.verify_tls", "must not be false: reporters always check TLS certificates");
        }
    }

    private void CheckUrl(string path, string? value, Action<string, string> error)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
            || !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
        {
            error(path, "must be an absolute https URL (http only for localhost)");
        }
        else if (!_hosts.Contains(uri.Host))
        {
            error(path, $"host '{uri.Host}' is not listed in runtime.allowedReportHosts of this instance");
        }
    }

    private bool UnderOutputRoot(string full) => _outputRoots.Any(root => RealPaths.IsUnder(full, root));

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue(out string? s) ? s : null;
}
