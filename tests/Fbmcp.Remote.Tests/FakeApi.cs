// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Fbmcp.Remote.Tests;

/// <summary>
/// A throwaway, in-memory stand-in for the remote API (docs/api/openapi.yaml), for tests only.
/// It plugs into HttpClient as a message handler, so the real client, its JSON and its headers
/// are exercised without a network. The real API is built separately.
/// </summary>
internal sealed partial class FakeApi : HttpMessageHandler
{
    public const string Token = "test-token-123";

    private readonly object _gate = new();
    private readonly Dictionary<string, List<WorkflowConfigDocument>> _configs = new(StringComparer.Ordinal);
    private readonly List<WorkItem> _offered = [];
    private readonly Dictionary<string, (string Agent, string LeaseId)> _claims = new(StringComparer.Ordinal);
    private readonly HashSet<string> _cancel = new(StringComparer.Ordinal);
    private readonly HashSet<string> _lost = new(StringComparer.Ordinal);
    private int _failures;
    private HttpStatusCode _failWith;

    public int LeaseSeconds { get; set; } = 30;

    /// <summary>
    /// Like fbmcp-c: an offered item is offered again until it is claimed, and the same agent may claim it again.
    /// </summary>
    public bool ReofferUntilClaimed { get; set; }

    /// <summary>How many claims each work id got.</summary>
    public Dictionary<string, int> ClaimCounts { get; } = new(StringComparer.Ordinal);

    /// <summary>When set, every call fails as if the network were down.</summary>
    public bool Down { get; set; }

    /// <summary>The workflows assigned to every agent, as fbmcp-c lists them; null: it does not say.</summary>
    public string[]? Assigned { get; set; }

    /// <summary>Config reads of this workflow fail.</summary>
    public string? Unreadable { get; set; }

    private string State() => string.Join(',', (Assigned ?? []).Select(id => $"{id}:{Revisions(id).Count}"));

    /// <summary>Called on a PUT before it is applied (to change the remote "concurrently").</summary>

    public List<(string Method, string Path, HttpRequestMessage Request)> Requests { get; } = [];
    public List<AgentRegistration> Registrations { get; } = [];

    /// <summary>The live session of each agent id. A test ends one (the agent went quiet) by removing it.</summary>
    public Dictionary<string, string> ActiveSessions { get; } = new(StringComparer.Ordinal);

    /// <summary>Above 0: the other session goes quiet after this many 409s, as a stopped process's session does.</summary>
    public int SessionEndsAfterConflicts { get; set; }

    public int Conflicts { get; private set; }
    public Dictionary<string, List<RemoteRunEvent>> Events { get; } = new(StringComparer.Ordinal);
    public SortedDictionary<long, JsonObject> Audit { get; } = [];

    /// <summary>The stored cursor of each source workflow, as fbmcp-c keeps it.</summary>
    public Dictionary<string, SourceCursorDocument> SourceCursors { get; } = new(StringComparer.Ordinal);

    /// <summary>The run holding each source's read lease.</summary>
    public Dictionary<string, string> SourceLeases { get; } = new(StringComparer.Ordinal);

    /// <summary>Workflows another agent reads now: their lease is refused (409).</summary>
    public HashSet<string> SourcesBusy { get; } = new(StringComparer.Ordinal);

    /// <summary>How many cursor saves answer 409 (rows not stored yet) before one is taken.</summary>
    public int SourceRowsPending { get; set; }

    /// <summary>The rows each cursor save said the run sent.</summary>
    public List<long?> SourceSavedRows { get; } = [];

    public void FailNext(int count, HttpStatusCode status)
    {
        lock (_gate)
        {
            _failures = count;
            _failWith = status;
        }
    }

    /// <summary>Stores a revision as if someone changed the config on the API side.</summary>
    public WorkflowConfigDocument SetConfig(string id, JsonObject config, string by = "admin")
    {
        lock (_gate)
        {
            List<WorkflowConfigDocument> list = Revisions(id);
            var doc = new WorkflowConfigDocument
            {
                WorkflowId = id,
                Revision = list.Count + 1,
                Config = (JsonObject)config.DeepClone(),
                UpdatedAt = DateTimeOffset.UtcNow,
                UpdatedBy = by,
                ETag = ETagOf(config),
            };
            list.Add(doc);
            return doc;
        }
    }

    public WorkflowConfigDocument? Latest(string id)
    {
        lock (_gate)
        {
            return _configs.TryGetValue(id, out var list) && list.Count > 0 ? list[^1] : null;
        }
    }

    public void Offer(WorkItem item)
    {
        lock (_gate) _offered.Add(item);
    }

    /// <summary>Marks a work item as claimed by another agent.</summary>
    public void ClaimedElsewhere(string workId)
    {
        lock (_gate) _claims[workId] = ("other-agent", "x");
    }

    public void RequestCancel(string workId)
    {
        lock (_gate) _cancel.Add(workId);
    }

    public void LoseLease(string workId)
    {
        lock (_gate) _lost.Add(workId);
    }

    public List<RemoteRunEvent> EventsOf(string runId)
    {
        lock (_gate) return Events.TryGetValue(runId, out var e) ? [.. e] : [];
    }

    /// <summary>The run.result events received, as JSON.</summary>
    public List<JsonObject> Results()
    {
        lock (_gate)
        {
            return Events.Values.SelectMany(e => e).Where(e => e.Type == RemoteEventsObserver.RunResultType).Select(e => e.Data).ToList();
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string path = request.RequestUri!.AbsolutePath.TrimStart('/');
        string? body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_gate)
        {
            Requests.Add((request.Method.Method, path, request));
            if (Down) throw new HttpRequestException("connection refused (fake)");
            if (_failures > 0)
            {
                _failures--;
                return new HttpResponseMessage(_failWith) { Content = new StringContent("{\"error\":\"injected\"}") };
            }
            bool authorized = request.Headers.Authorization is { Scheme: "Bearer", Parameter: Token }
                              || (request.Headers.TryGetValues("X-Api-Key", out var keys) && keys.Contains(Token));
            if (!authorized) return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            return Route(request, path, body);
        }
    }

    private HttpResponseMessage Route(HttpRequestMessage request, string path, string? body)
    {
        Match m;
        if ((m = ConfigRevisionPath().Match(path)).Success && request.Method == HttpMethod.Get)
        {
            var list = Revisions(m.Groups[1].Value);
            long rev = long.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            return rev >= 1 && rev <= list.Count ? Doc(list[(int)rev - 1]) : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
        if ((m = ConfigPath().Match(path)).Success)
        {
            string id = m.Groups[1].Value;
            if (id == Unreadable) return new HttpResponseMessage(HttpStatusCode.BadRequest);
            if (request.Method == HttpMethod.Get)
            {
                var latest = Revisions(id).LastOrDefault();
                return latest is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Doc(latest);
            }
            return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed); // Agents never store configs.
        }
        if ((m = RegisterPath().Match(path)).Success)
        {
            var registration = JsonSerializer.Deserialize(body!, RemoteJsonContext.Default.AgentRegistration)!;
            // A second active session of one agent id is a second instance with the same id (openapi.yaml).
            if (ActiveSessions.TryGetValue(registration.AgentId, out string? session) && session != registration.SessionId)
            {
                Conflicts++;
                if (Conflicts == SessionEndsAfterConflicts) ActiveSessions.Remove(registration.AgentId);
                return new HttpResponseMessage(HttpStatusCode.Conflict);
            }
            ActiveSessions[registration.AgentId] = registration.SessionId ?? "";
            Registrations.Add(registration);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        if (Assigned is not null && AssignedPath().IsMatch(path))
        {
            return Json(new AgentWorkflowList
            {
                Workflows = Assigned,
                Revisions = Assigned.ToDictionary(id => id, id => (long)Revisions(id).Count),
                State = State(),
            }, RemoteJsonContext.Default.AgentWorkflowList);
        }
        if ((m = WorkPath().Match(path)).Success)
        {
            HttpResponseMessage Told(HttpResponseMessage r)
            {
                if (Assigned is not null) r.Headers.Add("X-Fbmcp-Configs", State());
                return r;
            }
            WorkItem? next = ReofferUntilClaimed
                ? _offered.FirstOrDefault(w => !_claims.ContainsKey(w.WorkId))
                : _offered.FirstOrDefault();
            if (next is null) return Told(new HttpResponseMessage(HttpStatusCode.NoContent));
            if (!ReofferUntilClaimed) _offered.RemoveAt(0);
            return Told(Json(next, RemoteJsonContext.Default.WorkItem));
        }
        if ((m = ClaimPath().Match(path)).Success)
        {
            string workId = Uri.UnescapeDataString(m.Groups[1].Value);
            var claim = JsonSerializer.Deserialize(body!, RemoteJsonContext.Default.ClaimRequest)!;
            if (_claims.TryGetValue(workId, out var holder) && holder.Agent != claim.AgentId) return new HttpResponseMessage(HttpStatusCode.Conflict);
            string leaseId = Guid.NewGuid().ToString("N");
            _claims[workId] = (claim.AgentId, leaseId);
            ClaimCounts[workId] = ClaimCounts.GetValueOrDefault(workId) + 1;
            return Json(new Lease { LeaseId = leaseId, LeaseSeconds = LeaseSeconds }, RemoteJsonContext.Default.Lease);
        }
        if ((m = LeasePath().Match(path)).Success)
        {
            string workId = Uri.UnescapeDataString(m.Groups[1].Value);
            var renew = JsonSerializer.Deserialize(body!, RemoteJsonContext.Default.RenewRequest)!;
            if (_lost.Contains(workId) || !_claims.TryGetValue(workId, out var holder) || holder.LeaseId != renew.LeaseId)
            {
                return new HttpResponseMessage(HttpStatusCode.Conflict);
            }
            return Json(new Lease { LeaseId = renew.LeaseId, LeaseSeconds = LeaseSeconds, CancelRequested = _cancel.Contains(workId) }, RemoteJsonContext.Default.Lease);
        }
        if ((m = EventsPath().Match(path)).Success)
        {
            var batch = JsonSerializer.Deserialize(body!, RemoteJsonContext.Default.RunEventBatch)!;
            if (!Events.TryGetValue(m.Groups[1].Value, out var list)) Events[m.Groups[1].Value] = list = [];
            foreach (RemoteRunEvent e in batch.Events.Where(e => list.All(x => x.Seq != e.Seq))) list.Add(e);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        if ((m = SourceLeasePath().Match(path)).Success)
        {
            string wf = m.Groups[1].Value;
            if (request.Method == HttpMethod.Delete)
            {
                string runId = request.RequestUri!.Query.Replace("?runId=", "", StringComparison.Ordinal);
                if (SourceLeases.GetValueOrDefault(wf) == runId) SourceLeases.Remove(wf);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (SourcesBusy.Contains(wf)) return new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("busy (fake)") };
            var take = JsonSerializer.Deserialize(body!, RemoteJsonContext.Default.SourceLeaseRequest)!;
            SourceLeases[wf] = take.RunId;
            return Json(new SourceLease
            {
                RunId = take.RunId,
                LeaseSeconds = LeaseSeconds,
                ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(LeaseSeconds),
                Cursor = SourceCursors.GetValueOrDefault(wf),
            }, RemoteJsonContext.Default.SourceLease);
        }
        if ((m = SourceCursorPath().Match(path)).Success)
        {
            string wf = m.Groups[1].Value;
            var save = JsonSerializer.Deserialize(body!, RemoteJsonContext.Default.SourceCursorSave)!;
            if (SourceLeases.GetValueOrDefault(wf) != save.RunId) return new HttpResponseMessage(HttpStatusCode.PreconditionFailed);
            if (SourceRowsPending > 0)
            {
                SourceRowsPending--;
                return new HttpResponseMessage(HttpStatusCode.Conflict);
            }
            SourceSavedRows.Add(save.Rows);
            SourceCursors[wf] = new SourceCursorDocument { Fingerprint = save.Fingerprint, Cursor = save.Cursor, RunId = save.RunId };
            SourceLeases.Remove(wf);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        if (path == "audit/batches")
        {
            var batch = JsonSerializer.Deserialize(body!, RemoteJsonContext.Default.AuditBatch)!;
            foreach (JsonObject e in batch.Entries) Audit[e["seq"]!.GetValue<long>()] = e;
            return Json(new AuditBatchResult { AcceptedThroughSeq = Audit.Count == 0 ? 0 : Audit.Keys.Max() }, RemoteJsonContext.Default.AuditBatchResult);
        }
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private List<WorkflowConfigDocument> Revisions(string id)
    {
        if (!_configs.TryGetValue(id, out var list)) _configs[id] = list = [];
        return list;
    }

    private static HttpResponseMessage Doc(WorkflowConfigDocument doc)
    {
        HttpResponseMessage r = Json(doc, RemoteJsonContext.Default.WorkflowConfigDocument);
        r.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue(doc.ETag!);
        return r;
    }

    private static HttpResponseMessage Json<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info) =>
        new(HttpStatusCode.OK) { Content = JsonContent.Create(value, info) };

    private static string ETagOf(JsonObject config) =>
        "\"" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(config.ToJsonString())))[..16] + "\"";

    [GeneratedRegex("^workflows/([^/]+)/config$")] private static partial Regex ConfigPath();
    [GeneratedRegex("^workflows/([^/]+)/config/([0-9]+)$")] private static partial Regex ConfigRevisionPath();
    [GeneratedRegex("^agents/([^/]+)/register$")] private static partial Regex RegisterPath();
    [GeneratedRegex("^agents/([^/]+)/workflows$")] private static partial Regex AssignedPath();
    [GeneratedRegex("^agents/([^/]+)/work$")] private static partial Regex WorkPath();
    [GeneratedRegex("^work/([^/]+)/claim$")] private static partial Regex ClaimPath();
    [GeneratedRegex("^work/([^/]+)/lease$")] private static partial Regex LeasePath();
    [GeneratedRegex("^runs/([^/]+)/events$")] private static partial Regex EventsPath();
    [GeneratedRegex("^workflows/([^/]+)/source/lease$")] private static partial Regex SourceLeasePath();
    [GeneratedRegex("^workflows/([^/]+)/source/cursor$")] private static partial Regex SourceCursorPath();
}
