// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using Fbmcp.Config.Model;

namespace Fbmcp.Remote.Tests;

public sealed class ClientTests : IDisposable
{
    private readonly RemoteFixture _fx = new();

    public void Dispose() => _fx.Dispose();

    [Fact]
    public async Task Calls_carry_the_bearer_token_and_a_generic_user_agent()
    {
        using HttpRemoteApi api = _fx.Client();
        Assert.Null(await api.GetConfigAsync("wf", CancellationToken.None));

        HttpRequestMessage r = _fx.Api.Requests.Single().Request;
        Assert.Equal("Bearer", r.Headers.Authorization!.Scheme);
        Assert.Equal(FakeApi.Token, r.Headers.Authorization.Parameter);
        Assert.Equal("fbmcp-w", r.Headers.UserAgent.Single().Product!.Name);
    }

    [Fact]
    public async Task An_api_key_goes_in_its_header()
    {
        using HttpRemoteApi api = _fx.Client(RemoteAuthType.ApiKey);
        await api.GetConfigAsync("wf", CancellationToken.None);

        HttpRequestMessage r = _fx.Api.Requests.Single().Request;
        Assert.Null(r.Headers.Authorization);
        Assert.Equal(FakeApi.Token, r.Headers.GetValues("X-Api-Key").Single());
    }

    [Fact]
    public async Task Refused_credentials_are_not_retried_and_the_token_is_not_in_the_message()
    {
        using HttpRemoteApi api = _fx.Client(token: "wrong-secret-token");
        var ex = await Assert.ThrowsAsync<RemoteAuthException>(() => api.GetConfigAsync("wf", CancellationToken.None));

        Assert.Equal(401, ex.Status);
        Assert.Single(_fx.Api.Requests);
        Assert.DoesNotContain("wrong-secret-token", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Server_errors_are_retried()
    {
        _fx.Api.FailNext(2, HttpStatusCode.ServiceUnavailable);
        using HttpRemoteApi api = _fx.Client();

        Assert.Null(await api.GetConfigAsync("wf", CancellationToken.None));
        Assert.Equal(3, _fx.Api.Requests.Count);
    }

    [Fact]
    public async Task Too_many_errors_give_up_with_the_status()
    {
        _fx.Api.FailNext(10, HttpStatusCode.InternalServerError);
        using HttpRemoteApi api = _fx.Client();

        var ex = await Assert.ThrowsAsync<RemoteApiException>(() => api.GetConfigAsync("wf", CancellationToken.None));
        Assert.Equal(500, ex.Status);
        Assert.Equal(3, _fx.Api.Requests.Count);
    }

    [Fact]
    public async Task Client_errors_are_not_retried()
    {
        _fx.Api.FailNext(1, HttpStatusCode.BadRequest);
        using HttpRemoteApi api = _fx.Client();

        var ex = await Assert.ThrowsAsync<RemoteApiException>(() => api.GetConfigAsync("wf", CancellationToken.None));
        Assert.Equal(400, ex.Status);
        Assert.Single(_fx.Api.Requests);
    }

    [Fact]
    public async Task A_network_failure_is_retried_then_reported()
    {
        _fx.Api.Down = true;
        using HttpRemoteApi api = _fx.Client();

        var ex = await Assert.ThrowsAsync<RemoteApiException>(() => api.PollWorkAsync("agent-1", 0, CancellationToken.None));
        Assert.Null(ex.Status);
        Assert.Contains("cannot be reached", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Puts_use_if_none_match_to_create_and_if_match_to_update()
    {
        using HttpRemoteApi api = _fx.Client();
        var request = new PutWorkflowConfigRequest { Config = RemoteFixture.Workflow() };

        WorkflowConfigDocument first = await api.PutConfigAsync("wf", request, null, CancellationToken.None);
        Assert.Equal(1, first.Revision);
        Assert.NotNull(first.ETag);

        await Assert.ThrowsAsync<RemoteConflictException>(() => api.PutConfigAsync("wf", request, null, CancellationToken.None));
        await Assert.ThrowsAsync<RemoteConflictException>(() => api.PutConfigAsync("wf", request, "\"stale\"", CancellationToken.None));

        WorkflowConfigDocument second = await api.PutConfigAsync("wf", request, first.ETag, CancellationToken.None);
        Assert.Equal(2, second.Revision);
    }

    [Fact]
    public async Task Empty_answers_become_null()
    {
        using HttpRemoteApi api = _fx.Client();
        Assert.Null(await api.PollWorkAsync("agent-1", 0, CancellationToken.None));
        Assert.Null(await api.GetConfigRevisionAsync("wf", 3, CancellationToken.None));
        _fx.Api.ClaimedElsewhere("w1");
        Assert.Null(await api.ClaimAsync("w1", new ClaimRequest { AgentId = "agent-1" }, CancellationToken.None));
    }
}
