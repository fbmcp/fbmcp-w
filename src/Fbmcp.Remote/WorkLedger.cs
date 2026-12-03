// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Fbmcp.Remote;

/// <summary>
/// The work items this agent finished, so a work id never runs twice, also across restarts
/// (docs/features/remote-agent.md). One small file per work id under <c>&lt;workDir&gt;/remote/work/</c>.
/// </summary>
public sealed class WorkLedger
{
    private readonly string _dir;

    public WorkLedger(string workDir)
    {
        _dir = Path.Combine(Path.GetFullPath(workDir), "remote", "work");
        Directory.CreateDirectory(_dir);
    }

    public sealed record Entry(string WorkId, string RunId, string Status, string RunRecordPath, bool Reported);

    public Entry? Get(string workId)
    {
        string file = FileOf(workId);
        if (!File.Exists(file)) return null;
        var o = (JsonObject)JsonNode.Parse(File.ReadAllText(file))!;
        return new Entry(
            o["workId"]!.GetValue<string>(), o["runId"]!.GetValue<string>(), o["status"]!.GetValue<string>(),
            o["runRecord"]!.GetValue<string>(), o["reported"]?.GetValue<bool>() ?? false);
    }

    public void Put(Entry e)
    {
        ArgumentNullException.ThrowIfNull(e);
        var o = new JsonObject
        {
            ["workId"] = e.WorkId,
            ["runId"] = e.RunId,
            ["status"] = e.Status,
            ["runRecord"] = e.RunRecordPath,
            ["reported"] = e.Reported,
            ["at"] = DateTimeOffset.UtcNow.ToString("O"),
        };
        string file = FileOf(e.WorkId);
        File.WriteAllText(file + ".tmp", o.ToJsonString() + "\n");
        File.Move(file + ".tmp", file, overwrite: true);
    }

    /// <summary>Work ids come from the API, so the file name is their hash.</summary>
    private string FileOf(string workId) =>
        Path.Combine(_dir, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(workId)))[..32] + ".json");
}
