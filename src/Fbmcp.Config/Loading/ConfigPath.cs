// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Fbmcp.Config.Json;

namespace Fbmcp.Config.Loading;

/// <summary>
/// Dotted key paths (<c>extract.context.threads</c>) checked against the config model.
/// Each segment is matched to the model's key case-insensitively and returned in the model's
/// spelling, so <c>FBMCP__EXTRACT__KIND</c> sets <c>extract.kind</c>. Inside free-form
/// objects (<c>parse.settings</c>, <c>report</c>) segments are kept as written.
/// </summary>
public static class ConfigPath
{
    /// <summary>Resolves a path for type T. Returns null and a reason when a segment is unknown.</summary>
    public static IReadOnlyList<string>? Resolve<T>(IEnumerable<string> segments, out string? error) =>
        Resolve(typeof(T), segments, out error);

    public static IReadOnlyList<string>? Resolve(Type root, IEnumerable<string> segments, out string? error)
    {
        var result = new List<string>();
        JsonTypeInfo? info = ConfigJson.Context.GetTypeInfo(root);
        bool freeForm = false;
        foreach (string raw in segments)
        {
            if (raw.Length == 0)
            {
                error = "empty key in path";
                return null;
            }
            if (freeForm || info is null)
            {
                result.Add(raw);
                continue;
            }
            if (info.Kind != JsonTypeInfoKind.Object)
            {
                error = $"'{string.Join('.', result)}' has no keys";
                return null;
            }
            JsonPropertyInfo? prop = info.Properties.FirstOrDefault(
                p => string.Equals(p.Name, raw, StringComparison.OrdinalIgnoreCase));
            if (prop is null)
            {
                string at = result.Count == 0 ? "the top level" : $"'{string.Join('.', result)}'";
                error = $"unknown key '{raw}' in {at}";
                return null;
            }
            result.Add(prop.Name);
            Type t = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
            freeForm = t == typeof(JsonObject) || t == typeof(Dictionary<string, string>);
            info = freeForm ? null : ConfigJson.Context.GetTypeInfo(t);
        }
        error = null;
        return result;
    }

    /// <summary>Every leaf key path of type T, for parity checks and docs.</summary>
    public static IReadOnlyList<string> AllLeafPaths<T>()
    {
        var paths = new List<string>();
        Walk(typeof(T), "", paths, depth: 0);
        return paths;
    }

    private static void Walk(Type type, string prefix, List<string> paths, int depth)
    {
        JsonTypeInfo? info = ConfigJson.Context.GetTypeInfo(type);
        // FilterNode is recursive; stop at its first level.
        if (info is null || info.Kind != JsonTypeInfoKind.Object || depth > 6)
        {
            paths.Add(prefix);
            return;
        }
        foreach (JsonPropertyInfo p in info.Properties)
        {
            Type t = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;
            string path = prefix.Length == 0 ? p.Name : $"{prefix}.{p.Name}";
            if (t == typeof(JsonObject) || t == typeof(Dictionary<string, string>) || t == type)
            {
                paths.Add(path);
            }
            else
            {
                Walk(t, path, paths, depth + 1);
            }
        }
    }
}
