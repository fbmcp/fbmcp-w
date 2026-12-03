// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Fbmcp.Config.Loading;

/// <summary>
/// The canonical form of a config: every value with defaults filled in, keys sorted,
/// no whitespace, <c>$schema</c> and <c>revision</c> removed. Two configs with the same
/// meaning have the same canonical text and hash (docs/features/configuration.md).
/// </summary>
public static class CanonicalJson
{
    private static readonly string[] Excluded = ["$schema", "revision"];

    public static string Text(JsonObject model)
    {
        var copy = (JsonObject)Sort(model)!;
        foreach (string key in Excluded)
        {
            copy.Remove(key);
        }
        return copy.ToJsonString();
    }

    /// <summary>Lower-case hex SHA-256 of the canonical text.</summary>
    public static string Hash(JsonObject model) => HashText(Text(model));

    public static string HashText(string canonical) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));

    private static JsonNode? Sort(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(
            obj.OrderBy(p => p.Key, StringComparer.Ordinal)
               .Select(p => KeyValuePair.Create(p.Key, Sort(p.Value)))),
        JsonArray arr => new JsonArray(arr.Select(Sort).ToArray()),
        null => null,
        _ => node.DeepClone(),
    };
}
