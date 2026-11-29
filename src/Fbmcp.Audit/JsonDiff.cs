// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Fbmcp.Audit;

/// <summary>
/// The changed leaf values between two configs, for the audit trail. Values under keys that
/// look like secrets are written as "***" unless they are <c>${env:}</c> references, so a
/// secret written in clear text never reaches the trail.
/// </summary>
public static partial class JsonDiff
{
    public const string Hidden = "***";

    [GeneratedRegex(@"(token|password|passwd|secret|authorization|credential|hmackey|apikey|api_key|private|^key$)", RegexOptions.IgnoreCase)]
    private static partial Regex SecretKey();

    [GeneratedRegex(@"^\$\{env:[A-Za-z_][A-Za-z0-9_]*(:-[^}]*)?\}$")]
    private static partial Regex EnvReference();

    /// <summary>
    /// Changes as <c>[{ "path", "old", "new" }]</c>, sorted by path. Missing sides are left out.
    /// Values are compared before redaction, so a changed secret still shows up, as "***" → "***"
    /// with <c>"secret": true</c>.
    /// </summary>
    public static JsonArray Diff(JsonObject? before, JsonObject? after)
    {
        var a = new SortedDictionary<string, JsonNode?>(StringComparer.Ordinal);
        var b = new SortedDictionary<string, JsonNode?>(StringComparer.Ordinal);
        Flatten(before, "", "", a);
        Flatten(after, "", "", b);
        var result = new JsonArray();
        foreach (string path in a.Keys.Union(b.Keys).Order(StringComparer.Ordinal))
        {
            bool inA = a.TryGetValue(path, out JsonNode? va);
            bool inB = b.TryGetValue(path, out JsonNode? vb);
            if (inA && inB && JsonNode.DeepEquals(va, vb)) continue;
            string key = path[(path.LastIndexOf('.') + 1)..];
            var change = new JsonObject { ["path"] = path };
            if (inA) change["old"] = Redact(key, va);
            if (inB) change["new"] = Redact(key, vb);
            if (IsSecret(key, va) || IsSecret(key, vb)) change["secret"] = true;
            result.Add((JsonNode)change);
        }
        return result;
    }

    private static void Flatten(JsonNode? node, string path, string key, IDictionary<string, JsonNode?> leaves)
    {
        if (node is JsonObject obj && obj.Count > 0)
        {
            foreach (var (k, v) in obj)
            {
                Flatten(v, path.Length == 0 ? k : $"{path}.{k}", k, leaves);
            }
            return;
        }
        if (path.Length == 0) return;
        leaves[path] = node?.DeepClone();
    }

    /// <summary>A value under a secret-looking key that is not an <c>${env:}</c> reference.</summary>
    private static bool IsSecret(string key, JsonNode? value) =>
        value is not null && SecretKey().IsMatch(key)
        && !(value is JsonValue v && v.TryGetValue(out string? s) && EnvReference().IsMatch(s));

    private static JsonNode? Redact(string key, JsonNode? value) => IsSecret(key, value) ? Hidden : value?.DeepClone();
}
