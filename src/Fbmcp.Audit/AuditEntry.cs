// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Fbmcp.Audit;

/// <summary>
/// One audit entry: one line of NDJSON (docs/features/audit-trail.md). <see cref="Hash"/> is SHA-256 of the
/// entry's canonical form without <c>hash</c> and <c>mac</c>, and that form includes
/// <see cref="PrevHash"/>, so changing, removing or reordering any line breaks the chain.
/// <see cref="Mac"/> is HMAC-SHA-256 of the same bytes, so the chain cannot be rebuilt without the key.
/// </summary>
public sealed record AuditEntry
{
    /// <summary>The prevHash of the very first entry.</summary>
    public const string Genesis = "0000000000000000000000000000000000000000000000000000000000000000";

    public long Seq { get; init; }
    public DateTimeOffset Time { get; init; }
    public string Type { get; init; } = "";
    public string? RunId { get; init; }
    public string Actor { get; init; } = "";
    public string Host { get; init; } = "";
    public JsonObject Data { get; init; } = [];
    public string PrevHash { get; init; } = Genesis;
    public string Hash { get; init; } = "";

    /// <summary>Null when the trail runs unsigned (audit.allowUnsigned).</summary>
    public string? Mac { get; init; }

    private static readonly JsonSerializerOptions Compact = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    /// <summary>The entry as a JSON object, without hash and mac.</summary>
    internal JsonObject Body()
    {
        var o = new JsonObject
        {
            ["seq"] = Seq,
            ["time"] = Time.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
            ["type"] = Type,
            ["actor"] = Actor,
            ["host"] = Host,
            ["data"] = Data.DeepClone(),
            ["prevHash"] = PrevHash,
        };
        if (RunId is not null)
        {
            o["runId"] = RunId;
        }
        return o;
    }

    /// <summary>Fills in hash and mac for an entry built without them.</summary>
    internal AuditEntry Seal(byte[]? key)
    {
        byte[] canonical = Canonical(Body());
        return this with
        {
            Hash = Convert.ToHexStringLower(SHA256.HashData(canonical)),
            Mac = key is null ? null : Convert.ToHexStringLower(HMACSHA256.HashData(key, canonical)),
        };
    }

    /// <summary>The NDJSON line (without the newline).</summary>
    public string ToLine()
    {
        JsonObject o = Body();
        o["hash"] = Hash;
        if (Mac is not null)
        {
            o["mac"] = Mac;
        }
        return Sort(o)!.ToJsonString(Compact);
    }

    /// <summary>Reads a line. Throws <see cref="JsonException"/> or <see cref="FormatException"/> if it is not an entry.</summary>
    public static AuditEntry Parse(string line)
    {
        JsonObject o = JsonNode.Parse(line) as JsonObject ?? throw new FormatException("not a JSON object");
        return new AuditEntry
        {
            Seq = o["seq"]?.GetValue<long>() ?? throw new FormatException("no seq"),
            Time = DateTimeOffset.Parse(o["time"]?.GetValue<string>() ?? throw new FormatException("no time"), CultureInfo.InvariantCulture),
            Type = o["type"]?.GetValue<string>() ?? throw new FormatException("no type"),
            RunId = o["runId"]?.GetValue<string>(),
            Actor = o["actor"]?.GetValue<string>() ?? "",
            Host = o["host"]?.GetValue<string>() ?? "",
            Data = o["data"] as JsonObject ?? throw new FormatException("no data object"),
            PrevHash = o["prevHash"]?.GetValue<string>() ?? throw new FormatException("no prevHash"),
            Hash = o["hash"]?.GetValue<string>() ?? throw new FormatException("no hash"),
            Mac = o["mac"]?.GetValue<string>(),
        };
    }

    /// <summary>Recomputes the hash of a line as written: everything but hash and mac.</summary>
    internal static (string Hash, byte[] Canonical) HashOfLine(string line)
    {
        var o = (JsonObject)JsonNode.Parse(line)!;
        o.Remove("hash");
        o.Remove("mac");
        byte[] canonical = Canonical(o);
        return (Convert.ToHexStringLower(SHA256.HashData(canonical)), canonical);
    }

    internal static byte[] Canonical(JsonObject o) => Encoding.UTF8.GetBytes(Sort(o)!.ToJsonString(Compact));

    /// <summary>A copy with object keys sorted, recursively.</summary>
    internal static JsonNode? Sort(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => KeyValuePair.Create(p.Key, Sort(p.Value)))),
        JsonArray arr => new JsonArray(arr.Select(Sort).ToArray()),
        null => null,
        _ => node.DeepClone(),
    };
}
