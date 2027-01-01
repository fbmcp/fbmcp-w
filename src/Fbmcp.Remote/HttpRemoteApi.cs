// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization.Metadata;
using Fbmcp.Config.Model;

namespace Fbmcp.Remote;

/// <summary>How often and how long to retry a failed call.</summary>
public sealed record RetryPolicy
{
    public int MaxAttempts { get; init; } = 4;
    public TimeSpan FirstDelay { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(100);

    public static RetryPolicy Default { get; } = new();
}

/// <summary>
/// <see cref="IRemoteApi"/> over HTTPS. Sends the bearer token or API key on every call,
/// and a generic User-Agent. Retries 408, 429, 5xx and network errors with exponential backoff
/// and jitter, honoring Retry-After. Error messages never contain the token.
/// </summary>
public sealed class HttpRemoteApi : IRemoteApi, IDisposable
{
    private const string ConfigsHeader = "X-Fbmcp-Configs";

    private readonly HttpClient _http;
    private readonly RetryPolicy _retry;

    /// <param name="auth">The resolved auth settings (with the token, not a reference).</param>
    /// <param name="handler">For tests: the message handler to use instead of a real connection.</param>
    public HttpRemoteApi(Uri baseUrl, RemoteAuthConfig auth, HttpMessageHandler? handler = null, RetryPolicy? retry = null)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        ArgumentNullException.ThrowIfNull(auth);
        if (string.IsNullOrEmpty(auth.Token))
        {
            throw new ArgumentException("remote.auth.token is empty.", nameof(auth));
        }
        _retry = retry ?? RetryPolicy.Default;
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.BaseAddress = new Uri(baseUrl.AbsoluteUri.TrimEnd('/') + "/");
        _http.Timeout = Timeout.InfiniteTimeSpan; // Per attempt, below.
        string version = typeof(HttpRemoteApi).Assembly.GetName().Version?.ToString() ?? "0";
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("fbmcp-w", version));
        if (auth.Type == RemoteAuthType.Bearer)
        {
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
        }
        else
        {
            _http.DefaultRequestHeaders.Add(auth.HeaderName, auth.Token);
        }
    }

    public async Task<WorkflowConfigDocument?> GetConfigAsync(string workflowId, CancellationToken ct) =>
        await GetDocumentAsync($"workflows/{Esc(workflowId)}/config", ct).ConfigureAwait(false);

    public async Task<WorkflowConfigDocument?> GetConfigRevisionAsync(string workflowId, long revision, CancellationToken ct) =>
        await GetDocumentAsync(string.Create(CultureInfo.InvariantCulture, $"workflows/{Esc(workflowId)}/config/{revision}"), ct).ConfigureAwait(false);

    private async Task<WorkflowConfigDocument?> GetDocumentAsync(string path, CancellationToken ct)
    {
        using HttpResponseMessage r = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, path), ct, HttpStatusCode.NotFound).ConfigureAwait(false);
        if (r.StatusCode == HttpStatusCode.NotFound) return null;
        WorkflowConfigDocument doc = await Read(r, RemoteJsonContext.Default.WorkflowConfigDocument, ct).ConfigureAwait(false);
        doc.ETag = r.Headers.ETag?.Tag;
        return doc;
    }

    public async Task RegisterAsync(AgentRegistration registration, CancellationToken ct)
    {
        using HttpResponseMessage r = await SendAsync(() => Post($"agents/{Esc(registration.AgentId)}/register",
            JsonContent.Create(registration, RemoteJsonContext.Default.AgentRegistration)), ct, HttpStatusCode.Conflict).ConfigureAwait(false);
        if (r.StatusCode == HttpStatusCode.Conflict)
        {
            throw new RemoteConflictException(409, $"Another fbmcp-w instance is active with the id '{registration.AgentId}'; every instance needs its own instanceId.");
        }
    }

    public async Task<AgentWorkflowList?> GetAssignedWorkflowsAsync(string agentId, CancellationToken ct)
    {
        using HttpResponseMessage r = await SendAsync(
            () => new HttpRequestMessage(HttpMethod.Get, $"agents/{Esc(agentId)}/workflows"),
            ct, HttpStatusCode.NotFound).ConfigureAwait(false);
        if (r.StatusCode == HttpStatusCode.NotFound) return null;
        return await Read(r, RemoteJsonContext.Default.AgentWorkflowList, ct).ConfigureAwait(false);
    }

    public async Task<WorkPoll> PollWorkAsync(string agentId, int waitSeconds, string configs, CancellationToken ct)
    {
        using HttpResponseMessage r = await SendAsync(
            () => new HttpRequestMessage(HttpMethod.Get, string.Create(CultureInfo.InvariantCulture, $"agents/{Esc(agentId)}/work?wait={waitSeconds}&configs={Esc(configs)}")),
            ct, timeout: _retry.Timeout + TimeSpan.FromSeconds(waitSeconds)).ConfigureAwait(false);
        string? now = r.Headers.TryGetValues(ConfigsHeader, out IEnumerable<string>? values) ? values.FirstOrDefault() ?? "" : null;
        return new WorkPoll(r.StatusCode == HttpStatusCode.NoContent ? null : await Read(r, RemoteJsonContext.Default.WorkItem, ct).ConfigureAwait(false), now);
    }

    public async Task<Lease?> ClaimAsync(string workId, ClaimRequest request, CancellationToken ct)
    {
        using HttpResponseMessage r = await SendAsync(() => Post($"work/{Esc(workId)}/claim",
            JsonContent.Create(request, RemoteJsonContext.Default.ClaimRequest)), ct, HttpStatusCode.Conflict).ConfigureAwait(false);
        return r.StatusCode == HttpStatusCode.Conflict ? null : await Read(r, RemoteJsonContext.Default.Lease, ct).ConfigureAwait(false);
    }

    public async Task<Lease?> RenewAsync(string workId, RenewRequest request, CancellationToken ct)
    {
        using HttpResponseMessage r = await SendAsync(() => Post($"work/{Esc(workId)}/lease",
            JsonContent.Create(request, RemoteJsonContext.Default.RenewRequest)), ct, HttpStatusCode.Conflict).ConfigureAwait(false);
        return r.StatusCode == HttpStatusCode.Conflict ? null : await Read(r, RemoteJsonContext.Default.Lease, ct).ConfigureAwait(false);
    }

    public async Task PostRunEventsAsync(string runId, RunEventBatch batch, CancellationToken ct)
    {
        using HttpResponseMessage _ = await SendAsync(() => Post($"runs/{Esc(runId)}/events",
            JsonContent.Create(batch, RemoteJsonContext.Default.RunEventBatch)), ct).ConfigureAwait(false);
    }

    public async Task<AuditBatchResult> PostAuditBatchAsync(AuditBatch batch, CancellationToken ct)
    {
        using HttpResponseMessage r = await SendAsync(() => Post("audit/batches",
            JsonContent.Create(batch, RemoteJsonContext.Default.AuditBatch)), ct).ConfigureAwait(false);
        return await Read(r, RemoteJsonContext.Default.AuditBatchResult, ct).ConfigureAwait(false);
    }

    public async Task<SourceLease> TakeSourceLeaseAsync(string workflowId, SourceLeaseRequest request, CancellationToken ct)
    {
        using HttpResponseMessage r = await SendAsync(() => Post($"workflows/{Esc(workflowId)}/source/lease",
            JsonContent.Create(request, RemoteJsonContext.Default.SourceLeaseRequest)), ct).ConfigureAwait(false);
        return await Read(r, RemoteJsonContext.Default.SourceLease, ct).ConfigureAwait(false);
    }

    public async Task ReleaseSourceLeaseAsync(string workflowId, string runId, CancellationToken ct)
    {
        using HttpResponseMessage _ = await SendAsync(() => new HttpRequestMessage(HttpMethod.Delete,
            $"workflows/{Esc(workflowId)}/source/lease?runId={Esc(runId)}"), ct).ConfigureAwait(false);
    }

    public async Task<bool> SaveSourceCursorAsync(string workflowId, SourceCursorSave save, CancellationToken ct)
    {
        using HttpResponseMessage r = await SendAsync(() => new HttpRequestMessage(HttpMethod.Put, $"workflows/{Esc(workflowId)}/source/cursor")
        {
            Content = JsonContent.Create(save, RemoteJsonContext.Default.SourceCursorSave),
        }, ct, HttpStatusCode.Conflict).ConfigureAwait(false);
        return r.StatusCode != HttpStatusCode.Conflict;
    }

    private static HttpRequestMessage Post(string path, HttpContent content) => new(HttpMethod.Post, path) { Content = content };

    private static string Esc(string segment) => Uri.EscapeDataString(segment);

    /// <summary>Sends with retries. Success codes and <paramref name="accepted"/> are returned; others throw.</summary>
    private async Task<HttpResponseMessage> SendAsync(
        Func<HttpRequestMessage> build, CancellationToken ct, HttpStatusCode? accepted = null, TimeSpan? timeout = null)
    {
        TimeSpan delay = _retry.FirstDelay;
        for (int attempt = 1; ; attempt++)
        {
            using HttpRequestMessage request = build();
            string what = $"{request.Method} /{request.RequestUri}";
            HttpResponseMessage? response = null;
            Exception? failure = null;
            using (var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                attemptCts.CancelAfter(timeout ?? _retry.Timeout);
                try
                {
                    response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, attemptCts.Token).ConfigureAwait(false);
                }
                catch (HttpRequestException ex)
                {
                    failure = ex;
                }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                {
                    failure = new TimeoutException($"{what} timed out", ex);
                }
            }

            if (response is not null)
            {
                int code = (int)response.StatusCode;
                if (response.IsSuccessStatusCode || response.StatusCode == accepted)
                {
                    return response;
                }
                if (code is 401 or 403)
                {
                    response.Dispose();
                    throw new RemoteAuthException(code, $"{what}: the API refused the credentials ({code})");
                }
                bool transient = code is 408 or 429 || code >= 500;
                if (!transient || attempt >= _retry.MaxAttempts)
                {
                    string body = await SafeBody(response, ct).ConfigureAwait(false);
                    string? reason = response.ReasonPhrase;
                    response.Dispose();
                    throw new RemoteApiException(code, $"{what}: {code} {reason}{(body.Length > 0 ? ": " + body : "")}");
                }
                TimeSpan? retryAfter = response.Headers.RetryAfter?.Delta;
                response.Dispose();
                await Task.Delay(Clamp(retryAfter ?? Jitter(delay)), ct).ConfigureAwait(false);
            }
            else
            {
                if (attempt >= _retry.MaxAttempts)
                {
                    throw new RemoteApiException(null, $"{what}: the API cannot be reached: {failure!.Message}", failure);
                }
                await Task.Delay(Jitter(delay), ct).ConfigureAwait(false);
            }
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, _retry.MaxDelay.Ticks));
        }
    }

    private TimeSpan Clamp(TimeSpan t) => t > _retry.MaxDelay ? _retry.MaxDelay : t < TimeSpan.Zero ? TimeSpan.Zero : t;

    private static TimeSpan Jitter(TimeSpan t) => TimeSpan.FromTicks((long)(t.Ticks * (0.5 + Random.Shared.NextDouble() / 2)));

    private static async Task<string> SafeBody(HttpResponseMessage r, CancellationToken ct)
    {
        try
        {
            string body = await r.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return body.Length > 300 ? body[..300] + "..." : body;
        }
        catch (HttpRequestException)
        {
            return "";
        }
    }

    private static async Task<T> Read<T>(HttpResponseMessage r, JsonTypeInfo<T> info, CancellationToken ct)
    {
        try
        {
            return await r.Content.ReadFromJsonAsync(info, ct).ConfigureAwait(false)
                   ?? throw new RemoteApiException((int)r.StatusCode, $"{r.RequestMessage?.RequestUri}: the API sent an empty body");
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new RemoteApiException((int)r.StatusCode, $"{r.RequestMessage?.RequestUri}: the API sent a body that does not match the contract: {ex.Message}", ex);
        }
    }

    public void Dispose() => _http.Dispose();
}
