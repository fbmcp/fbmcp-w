// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Collections;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Fbmcp.Config.Json;
using Fbmcp.Config.Model;
using Fbmcp.Config.Validation;

namespace Fbmcp.Config.Loading;

/// <summary>Inputs to loading besides the file: the environment, <c>--set</c> values and the remote layer.</summary>
public sealed record LoadOptions
{
    /// <summary>The process environment. Used for <c>FBMCP__</c> overrides and <c>${env:}</c> references.</summary>
    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();

    /// <summary><c>path=value</c> pairs from the command line. Highest priority.</summary>
    public IReadOnlyList<string> Sets { get; init; } = [];

    /// <summary>The config pulled from the remote API, if any. It wins over the local file.</summary>
    public JsonObject? Remote { get; init; }

    /// <summary>The current process environment.</summary>
    public static IReadOnlyDictionary<string, string> ProcessEnvironment()
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (DictionaryEntry e in System.Environment.GetEnvironmentVariables())
        {
            env[(string)e.Key] = (string?)e.Value ?? "";
        }
        return env;
    }
}

/// <summary>A loaded config: the model with references in place, the resolved copy, its hash and its issues.</summary>
public sealed class LoadedConfig<T> where T : class
{
    internal LoadedConfig(string source, string baseDirectory)
    {
        Source = source;
        BaseDirectory = baseDirectory;
    }

    /// <summary>The file it was loaded from, or "(defaults)".</summary>
    public string Source { get; }

    /// <summary>The folder relative paths in the config are relative to.</summary>
    public string BaseDirectory { get; }

    /// <summary>The effective config with <c>${env:}</c> references left in place. Safe to show, hash and audit.</summary>
    public T? Config { get; internal set; }

    /// <summary>The effective config with references replaced. Use it to run; never log it.</summary>
    public T? Resolved { get; internal set; }

    /// <summary>Canonical JSON of <see cref="Config"/> (docs/features/configuration.md).</summary>
    public string? Canonical { get; internal set; }

    public string? Hash { get; internal set; }

    /// <summary>For each key path set by a layer, that layer's name. Other paths are defaults.</summary>
    public IReadOnlyDictionary<string, string> Sources { get; internal set; } = new Dictionary<string, string>();

    public List<ConfigIssue> Issues { get; } = [];

    public bool HasErrors => Config is null || Issues.Any(i => i.Severity == IssueSeverity.Error);

    /// <summary>Turns a path from the config into an absolute path.</summary>
    public string ResolvePath(string path) => Path.GetFullPath(path, BaseDirectory);
}

public static class ConfigLoader
{
    public const string EnvPrefix = "FBMCP__";
    public const string WorkflowEnvPrefix = "FBMCP__WORKFLOWS__";
    public const string ConfigPathVariable = "FBMCP_CONFIG";
    public const string DefaultInstanceFile = "fbmcp.json";

    /// <summary>
    /// Loads the instance config. With no path, <c>FBMCP_CONFIG</c> or <c>./fbmcp.json</c> is used;
    /// if that default file does not exist, the built-in defaults are used.
    /// </summary>
    public static LoadedConfig<InstanceConfig> LoadInstance(string? path, LoadOptions? options = null)
    {
        options ??= new LoadOptions();
        bool explicitPath = path is not null || options.Environment.ContainsKey(ConfigPathVariable);
        path ??= options.Environment.GetValueOrDefault(ConfigPathVariable) ?? DefaultInstanceFile;
        string full = Path.GetFullPath(path);

        var env = options.Environment
            .Where(e => e.Key.StartsWith(EnvPrefix, StringComparison.OrdinalIgnoreCase)
                        && !e.Key.StartsWith(WorkflowEnvPrefix, StringComparison.OrdinalIgnoreCase))
            .Select(e => (Key: e.Key[EnvPrefix.Length..], e.Value));

        bool exists = File.Exists(full);
        if (!exists && explicitPath)
        {
            var missing = new LoadedConfig<InstanceConfig>(full, Path.GetDirectoryName(full)!);
            missing.Issues.Add(ConfigIssue.Error(full, "", "the config file does not exist"));
            return missing;
        }
        return Load(
            ConfigJson.Context.InstanceConfig, exists ? full : null, Path.GetDirectoryName(full)!, env, options);
    }

    /// <summary>Loads one workflow file. The workflow id for env overrides is the file name.</summary>
    public static LoadedConfig<WorkflowConfig> LoadWorkflow(string file, LoadOptions? options = null) =>
        LoadWorkflow(file, options, content: null);

    /// <summary>
    /// Loads a workflow from <paramref name="content"/> as if it were the file at <paramref name="file"/>:
    /// relative paths and the id check use that file's place. Used for configs pulled from the
    /// remote API, which are checked before they are written.
    /// </summary>
    public static LoadedConfig<WorkflowConfig> LoadWorkflow(string file, LoadOptions? options, JsonObject? content)
    {
        options ??= new LoadOptions();
        string full = Path.GetFullPath(file);
        string prefix = WorkflowEnvPrefix + EnvName(Path.GetFileNameWithoutExtension(full)) + "__";
        var env = options.Environment
            .Where(e => e.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(e => (Key: e.Key[prefix.Length..], e.Value));

        if (content is null && !File.Exists(full))
        {
            var missing = new LoadedConfig<WorkflowConfig>(full, Path.GetDirectoryName(full)!);
            missing.Issues.Add(ConfigIssue.Error(full, "", "the workflow file does not exist"));
            return missing;
        }
        return Load(ConfigJson.Context.WorkflowConfig, full, Path.GetDirectoryName(full)!, env, options, content);
    }

    /// <summary>A workflow id as it appears in an environment variable name: upper case, '-' as '_'.</summary>
    public static string EnvName(string id) => id.Replace('-', '_').ToUpperInvariant();

    private static LoadedConfig<T> Load<T>(
        JsonTypeInfo<T> typeInfo,
        string? file,
        string baseDirectory,
        IEnumerable<(string Key, string Value)> env,
        LoadOptions options,
        JsonObject? content = null) where T : class
    {
        string source = file ?? "(defaults)";
        var loaded = new LoadedConfig<T>(source, baseDirectory);
        var layers = new List<ConfigLayer>();

        if (file is not null)
        {
            JsonObject? fromFile = content is not null ? (JsonObject)content.DeepClone() : ReadObject(file, loaded.Issues);
            if (fromFile is null)
            {
                return loaded;
            }
            layers.Add(new ConfigLayer(LayerNames.LocalFile, fromFile));
        }
        if (options.Remote is not null)
        {
            layers.Add(new ConfigLayer(LayerNames.Remote, options.Remote));
        }

        // Files merge key by key. Overrides (env, then --set) replace the value at their path,
        // also when it is an object: --set parse.filter={...} sets that filter, it is not merged in.
        var overrides = new List<(IReadOnlyList<string> Path, JsonNode? Value, string Layer)>();
        foreach (var (key, value) in env.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            string name = "FBMCP__..." + key;
            AddOverride(overrides, LayerNames.Environment, typeof(T), key.Split("__"), value, $"environment variable {name}", source, loaded.Issues);
        }
        foreach (string set in options.Sets)
        {
            int eq = set.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                loaded.Issues.Add(ConfigIssue.Error("--set", set, "expected path=value"));
                continue;
            }
            AddOverride(overrides, LayerNames.CommandLine, typeof(T), set[..eq].Split('.'), set[(eq + 1)..], "--set", source, loaded.Issues);
        }

        var sources = new Dictionary<string, string>(StringComparer.Ordinal);
        JsonObject merged = ConfigLayers.Merge(layers, sources);
        foreach (var (path, value, layer) in overrides)
        {
            ConfigLayers.Replace(merged, path, value, layer, sources);
        }
        loaded.Sources = sources;

        T? config = Deserialize(merged, typeInfo, source, loaded.Issues);
        if (config is null)
        {
            return loaded;
        }
        loaded.Config = config;
        var model = (JsonObject)JsonSerializer.SerializeToNode(config, typeInfo)!;
        loaded.Canonical = CanonicalJson.Text(model);
        loaded.Hash = CanonicalJson.HashText(loaded.Canonical);

        var missing = new List<(string Path, string Name)>();
        JsonObject expanded = EnvReferences.Expand(merged, name => options.Environment.GetValueOrDefault(name), missing);
        foreach (var (path, name) in missing)
        {
            loaded.Issues.Add(ConfigIssue.Error(source, path, $"environment variable {name} is not set and has no default"));
        }
        loaded.Resolved = Deserialize(expanded, typeInfo, source, loaded.Issues);
        return loaded;
    }

    private static void AddOverride(
        List<(IReadOnlyList<string>, JsonNode?, string)> overrides, string layer, Type type, string[] segments, string value,
        string origin, string source, List<ConfigIssue> issues)
    {
        IReadOnlyList<string>? path = ConfigPath.Resolve(type, segments, out string? error);
        if (path is null)
        {
            issues.Add(ConfigIssue.Error(source, string.Join('.', segments), $"{origin}: {error}"));
            return;
        }
        overrides.Add((path, ConfigLayers.ParseValue(value), layer));
    }

    internal static JsonObject? ReadObject(string file, List<ConfigIssue> issues)
    {
        try
        {
            JsonNode? node = JsonNode.Parse(File.ReadAllText(file), ConfigJson.NodeOptions, ConfigJson.DocumentOptions);
            if (node is JsonObject obj)
            {
                return obj;
            }
            issues.Add(ConfigIssue.Error(file, "", "the file must hold a JSON object"));
        }
        catch (JsonException ex)
        {
            issues.Add(ConfigIssue.Error(file, "", $"invalid JSON at line {ex.LineNumber + 1}, column {ex.BytePositionInLine + 1}: {FirstSentence(ex.Message)}"));
        }
        catch (IOException ex)
        {
            issues.Add(ConfigIssue.Error(file, "", ex.Message));
        }
        catch (UnauthorizedAccessException ex)
        {
            issues.Add(ConfigIssue.Error(file, "", ex.Message));
        }
        return null;
    }

    internal static T? Deserialize<T>(JsonObject merged, JsonTypeInfo<T> typeInfo, string source, List<ConfigIssue> issues)
    {
        try
        {
            return merged.Deserialize(typeInfo);
        }
        catch (JsonException ex)
        {
            string path = ex.Path is { Length: > 2 } p && p.StartsWith("$.", StringComparison.Ordinal) ? p[2..] : ex.Path ?? "";
            issues.Add(ConfigIssue.Error(source, path, FirstSentence(ex.Message)));
            return default;
        }
    }

    private static string FirstSentence(string message)
    {
        // System.Text.Json appends "Path: ... | LineNumber: ..." which the issue already says.
        int cut = message.IndexOf(" Path:", StringComparison.Ordinal);
        return cut > 0 ? message[..cut] : message;
    }
}
