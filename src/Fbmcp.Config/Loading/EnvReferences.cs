// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Fbmcp.Config.Loading;

/// <summary>
/// <c>${env:NAME}</c> and <c>${env:NAME:-default}</c> in string values, as in fbmdr.
/// Configs are hashed, shown and audited with the references left in place, so secrets
/// never leave the environment. Only the resolved copy used to run has them replaced.
/// </summary>
public static partial class EnvReferences
{
    [GeneratedRegex(@"\$\{env:([A-Za-z_][A-Za-z0-9_]*)(?::-([^}]*))?\}")]
    private static partial Regex Reference();

    /// <summary>A copy of <paramref name="root"/> with every reference replaced. Unset names without a default are listed in <paramref name="missing"/>.</summary>
    public static JsonObject Expand(JsonObject root, Func<string, string?> lookup, ICollection<(string Path, string Name)> missing)
    {
        var copy = (JsonObject)root.DeepClone();
        Visit(copy, "", lookup, missing);
        return copy;
    }

    /// <summary>Every reference in <paramref name="root"/>: the key path of the string that holds it and the variable name.</summary>
    public static IReadOnlyList<(string Path, string Name)> Find(JsonNode root)
    {
        var found = new List<(string, string)>();
        Collect(root, "", found);
        return found;
    }

    private static void Collect(JsonNode node, string path, List<(string, string)> found)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, child) in obj)
                {
                    if (child is not null) Collect(child, path.Length == 0 ? key : $"{path}.{key}", found);
                }
                break;
            case JsonArray arr:
                for (int i = 0; i < arr.Count; i++)
                {
                    if (arr[i] is { } child) Collect(child, $"{path}[{i}]", found);
                }
                break;
            case JsonValue v when v.TryGetValue(out string? text):
                foreach (Match m in Reference().Matches(text)) found.Add((path, m.Groups[1].Value));
                break;
        }
    }

    /// <summary>True if the text contains at least one reference.</summary>
    public static bool HasReference(string text) => Reference().IsMatch(text);

    private static void Visit(JsonNode node, string path, Func<string, string?> lookup, ICollection<(string, string)> missing)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (string key in obj.Select(p => p.Key).ToList())
                {
                    string p = path.Length == 0 ? key : $"{path}.{key}";
                    if (obj[key] is { } child)
                    {
                        if (TryExpand(child, p, lookup, missing, out JsonNode? replaced))
                        {
                            obj[key] = replaced;
                        }
                        else
                        {
                            Visit(child, p, lookup, missing);
                        }
                    }
                }
                break;
            case JsonArray arr:
                for (int i = 0; i < arr.Count; i++)
                {
                    string p = $"{path}[{i}]";
                    if (arr[i] is { } child)
                    {
                        if (TryExpand(child, p, lookup, missing, out JsonNode? replaced))
                        {
                            arr[i] = replaced;
                        }
                        else
                        {
                            Visit(child, p, lookup, missing);
                        }
                    }
                }
                break;
        }
    }

    private static bool TryExpand(
        JsonNode node, string path, Func<string, string?> lookup, ICollection<(string, string)> missing, out JsonNode? replaced)
    {
        replaced = null;
        if (node is not JsonValue v || !v.TryGetValue(out string? text) || !HasReference(text))
        {
            return false;
        }
        string result = Reference().Replace(text, m =>
        {
            string name = m.Groups[1].Value;
            string? value = lookup(name);
            if (value is not null)
            {
                return value;
            }
            if (m.Groups[2].Success)
            {
                return m.Groups[2].Value;
            }
            missing.Add((path, name));
            return "";
        });
        replaced = JsonValue.Create(result);
        return true;
    }
}
