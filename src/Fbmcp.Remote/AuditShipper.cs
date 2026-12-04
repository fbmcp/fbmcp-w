// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;

namespace Fbmcp.Remote;

/// <summary>
/// Sends the audit entries the API has not got yet to <c>POST /audit/batches</c>, in seq order and
/// exactly as written, so a second copy exists off this machine (docs/features/audit-trail.md). Remembers the last
/// seq the API accepted in <c>shipped.json</c> in the audit folder.
/// </summary>
public sealed class AuditShipper : IDisposable
{
    public const string StateFile = "shipped.json";

    private readonly string _dir;
    private readonly IRemoteApi _api;
    private readonly string _agentId;
    private readonly int _batchSize;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AuditShipper(string auditDirectory, IRemoteApi api, string agentId, int batchSize = 500)
    {
        _dir = Path.GetFullPath(auditDirectory);
        _api = api;
        _agentId = agentId;
        _batchSize = batchSize;
    }

    /// <summary>The last seq the API accepted.</summary>
    public long ShippedThrough
    {
        get
        {
            string file = Path.Combine(_dir, StateFile);
            return File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file))?["seq"]?.GetValue<long>() ?? 0 : 0;
        }
    }

    /// <summary>Sends everything new. Returns how many entries were sent. Throws <see cref="RemoteApiException"/>.</summary>
    public async Task<int> ShipAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            long from = ShippedThrough;
            int sent = 0;
            var batch = new List<JsonObject>(_batchSize);
            foreach (JsonObject entry in EntriesAfter(from))
            {
                batch.Add(entry);
                if (batch.Count == _batchSize)
                {
                    sent += await SendAsync(batch, ct).ConfigureAwait(false);
                    batch.Clear();
                }
            }
            if (batch.Count > 0)
            {
                sent += await SendAsync(batch, ct).ConfigureAwait(false);
            }
            return sent;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<int> SendAsync(List<JsonObject> batch, CancellationToken ct)
    {
        AuditBatchResult r = await _api.PostAuditBatchAsync(new AuditBatch { AgentId = _agentId, Entries = [.. batch] }, ct).ConfigureAwait(false);
        long last = batch[^1]["seq"]!.GetValue<long>();
        long accepted = Math.Min(r.AcceptedThroughSeq, last);
        if (accepted > ShippedThrough)
        {
            string file = Path.Combine(_dir, StateFile);
            File.WriteAllText(file + ".tmp", new JsonObject { ["seq"] = accepted, ["at"] = DateTimeOffset.UtcNow.ToString("O") }.ToJsonString() + "\n");
            File.Move(file + ".tmp", file, overwrite: true);
        }
        if (accepted < last)
        {
            throw new RemoteApiException(null, $"the API accepted audit entries only through seq {accepted} of {last}");
        }
        return batch.Count;
    }

    public void Dispose() => _gate.Dispose();

    private IEnumerable<JsonObject> EntriesAfter(long seq)
    {
        if (!Directory.Exists(_dir)) yield break;
        foreach (string file in Directory.EnumerateFiles(_dir, "????-??-??.ndjson").Order(StringComparer.Ordinal))
        {
            // The audit trail keeps today's file open for writing: share it, or Windows refuses the read.
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs);
            while (reader.ReadLine() is { } line)
            {
                if (line.Length == 0 || JsonNode.Parse(line) is not JsonObject entry) continue;
                if (entry["seq"]?.GetValue<long>() > seq) yield return entry;
            }
        }
    }
}
