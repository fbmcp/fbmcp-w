// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;

namespace Fbmcp.Config.Loading;

/// <summary>One layer of config values, for example the local file or the environment.</summary>
public sealed record ConfigLayer(string Name, JsonObject Values);

/// <summary>Well-known layer names, from lowest to highest priority (docs/features/configuration.md).</summary>
public static class LayerNames
{
    public const string Defaults = "defaults";
    public const string LocalFile = "file";
    public const string Remote = "remote";
    public const string Environment = "env";
    public const string CommandLine = "cli";
}

/// <summary>Deep-merges layers. Objects merge key by key; arrays and values replace.</summary>
public static class ConfigLayers
{
    /// <summary>
    /// Merges the layers in order. <paramref name="sources"/> gets, for each leaf path set by a
    /// layer, the name of the last layer that set it. Paths not listed come from the defaults.
    /// </summary>
    public static JsonObject Merge(IEnumerable<ConfigLayer> layers, IDictionary<string, string> sources)
    {
        var result = new JsonObject();
        foreach (ConfigLayer layer in layers)
        {
            MergeInto(result, layer.Values, "", layer.Name, sources);
        }
        return result;
    }

    private static void MergeInto(JsonObject target, JsonObject source, string prefix, string layer, IDictionary<string, string> sources)
    {
        foreach (var (key, value) in source)
        {
            string path = prefix.Length == 0 ? key : $"{prefix}.{key}";
            if (value is JsonObject obj && target[key] is JsonObject existing)
            {
                MergeInto(existing, obj, path, layer, sources);
                continue;
            }

            // Values that replace a whole subtree drop the sources recorded under it.
            foreach (string stale in sources.Keys.Where(k => k.StartsWith(path + ".", StringComparison.Ordinal)).ToList())
            {
                sources.Remove(stale);
            }
            target[key] = value?.DeepClone();
            if (value is JsonObject added)
            {
                RecordLeaves(added, path, layer, sources);
            }
            else
            {
                sources[path] = layer;
            }
        }
    }

    private static void RecordLeaves(JsonObject obj, string prefix, string layer, IDictionary<string, string> sources)
    {
        if (obj.Count == 0)
        {
            sources[prefix] = layer;
        }
        foreach (var (key, value) in obj)
        {
            string path = $"{prefix}.{key}";
            if (value is JsonObject child)
            {
                RecordLeaves(child, path, layer, sources);
            }
            else
            {
                sources[path] = layer;
            }
        }
    }

    /// <summary>
    /// Replaces the value at <paramref name="path"/> (objects included, not merged), and records
    /// <paramref name="layer"/> as the source of it and of every leaf below it.
    /// </summary>
    public static void Replace(JsonObject root, IReadOnlyList<string> path, JsonNode? value, string layer, IDictionary<string, string> sources)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(sources);
        string joined = string.Join('.', path);
        foreach (string stale in sources.Keys.Where(k => k == joined || k.StartsWith(joined + ".", StringComparison.Ordinal)).ToList())
        {
            sources.Remove(stale);
        }
        Set(root, path, value?.DeepClone());
        if (value is JsonObject obj)
        {
            RecordLeaves(obj, joined, layer, sources);
        }
        else
        {
            sources[joined] = layer;
        }
    }

    /// <summary>Sets a value at a resolved path, creating objects on the way.</summary>
    public static void Set(JsonObject root, IReadOnlyList<string> path, JsonNode? value)
    {
        JsonObject node = root;
        for (int i = 0; i < path.Count - 1; i++)
        {
            if (node[path[i]] is not JsonObject next)
            {
                next = new JsonObject();
                node[path[i]] = next;
            }
            node = next;
        }
        node[path[^1]] = value;
    }

    /// <summary>
    /// Turns a text value from the environment or the command line into JSON: numbers,
    /// booleans, null, arrays and objects are parsed; anything else is a string.
    /// </summary>
    public static JsonNode? ParseValue(string text)
    {
        string t = text.Trim();
        if (t.Length > 0 && (char.IsDigit(t[0]) || t[0] is '-' or '[' or '{' or '"' || t is "true" or "false" or "null"))
        {
            try
            {
                return JsonNode.Parse(t);
            }
            catch (JsonException)
            {
                // Not JSON: keep it as text.
            }
        }
        return JsonValue.Create(text);
    }
}
