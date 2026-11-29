// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Config.Store;

namespace Fbmcp.Remote.Tests;

public sealed class SyncTests : IDisposable
{
    private readonly RemoteFixture _fx = new();
    private readonly HttpRemoteApi _client;
    private readonly ConfigSync _sync;
    private readonly WorkflowStore _store;

    public SyncTests()
    {
        _client = _fx.Client();
        _store = _fx.Store();
        _sync = _fx.Sync(_client, _store);
    }

    public void Dispose()
    {
        _client.Dispose();
        _fx.Dispose();
    }

    private Task<SyncResult> Sync() => _sync.SyncAsync("wf", CancellationToken.None);

    private string LocalParser() => _store.Load("wf").Config!.Parse.Parser;

    [Fact]
    public async Task Nothing_on_either_side_is_nothing() => Assert.Equal(SyncOutcome.Nothing, (await Sync()).Outcome);

    [Fact]
    public async Task A_local_workflow_the_api_lacks_is_pushed_then_unchanged()
    {
        _fx.WriteLocal(RemoteFixture.Workflow());

        Assert.Equal(SyncOutcome.Pushed, (await Sync()).Outcome);
        Assert.Equal(1, _fx.Api.Latest("wf")!.Revision);
        Assert.Equal(SyncOutcome.Unchanged, (await Sync()).Outcome);
        Assert.Contains("config.pushed", _fx.AuditTypes());
    }

    [Fact]
    public async Task A_remote_workflow_without_a_local_file_is_pulled()
    {
        _fx.Api.SetConfig("wf", RemoteFixture.Workflow(parser: "jsonl"));

        SyncResult r = await Sync();

        Assert.Equal(SyncOutcome.Pulled, r.Outcome);
        Assert.Equal("jsonl", LocalParser());
        Assert.Equal(RevisionOrigins.Remote, _store.Latest("wf")!.Origin);
        Assert.Equal(SyncOutcome.Unchanged, (await Sync()).Outcome);
    }

    [Fact]
    public async Task Only_a_local_change_is_pushed_against_the_remote_etag()
    {
        _fx.WriteLocal(RemoteFixture.Workflow());
        await Sync();
        _fx.WriteLocal(RemoteFixture.Workflow(parser: "logfmt"));

        Assert.Equal(SyncOutcome.Pushed, (await Sync()).Outcome);
        Assert.Equal("logfmt", _fx.Api.Latest("wf")!.Config["parse"]!["parser"]!.GetValue<string>());
        Assert.Equal(2, _fx.Api.Latest("wf")!.Revision);
        Assert.Single(_fx.Api.Requests, r => r.Method == "PUT" && r.Request.Headers.IfMatch.Count == 1);
    }

    [Fact]
    public async Task Only_a_remote_change_is_pulled_and_the_local_version_kept_in_history()
    {
        _fx.WriteLocal(RemoteFixture.Workflow());
        await Sync();
        _fx.Api.SetConfig("wf", RemoteFixture.Workflow(parser: "jsonl"));

        Assert.Equal(SyncOutcome.Pulled, (await Sync()).Outcome);
        Assert.Equal("jsonl", LocalParser());
        Assert.Contains(_store.History("wf"), r => r.Config["parse"]!["parser"]!.GetValue<string>() == "lines");
    }

    [Fact]
    public async Task When_both_changed_the_remote_wins_and_the_local_version_is_kept()
    {
        _fx.WriteLocal(RemoteFixture.Workflow());
        await Sync();
        _fx.WriteLocal(RemoteFixture.Workflow(parser: "logfmt"));
        _fx.Api.SetConfig("wf", RemoteFixture.Workflow(parser: "jsonl"));

        SyncResult r = await Sync();

        Assert.Equal(SyncOutcome.RemoteWon, r.Outcome);
        Assert.Equal("jsonl", LocalParser());
        WorkflowRevision kept = _store.History("wf").Single(h => h.Origin == RevisionOrigins.LocalOverridden);
        Assert.Equal("logfmt", kept.Config["parse"]!["parser"]!.GetValue<string>());
        Assert.Equal("jsonl", _fx.Api.Latest("wf")!.Config["parse"]!["parser"]!.GetValue<string>()); // Not pushed over.
        Assert.Contains("config.conflict", _fx.AuditTypes());
        _fx.AssertAuditVerifies();
    }

    [Fact]
    public async Task A_remote_change_during_a_push_becomes_a_conflict_the_remote_wins()
    {
        _fx.WriteLocal(RemoteFixture.Workflow());
        await Sync();
        _fx.WriteLocal(RemoteFixture.Workflow(parser: "logfmt"));
        bool once = false;
        _fx.Api.BeforePut = id =>
        {
            if (once) return;
            once = true;
            _fx.Api.SetConfig(id, RemoteFixture.Workflow(parser: "jsonl"));
        };

        Assert.Equal(SyncOutcome.RemoteWon, (await Sync()).Outcome);
        Assert.Equal("jsonl", LocalParser());
    }

    [Fact]
    public async Task An_invalid_remote_config_is_rejected_and_the_local_one_kept()
    {
        _fx.WriteLocal(RemoteFixture.Workflow());
        await Sync();
        _fx.Api.SetConfig("wf", RemoteFixture.Workflow(parser: "no_such_parser"));

        SyncResult r = await Sync();

        Assert.Equal(SyncOutcome.PullRejected, r.Outcome);
        Assert.Contains(r.Issues, i => i.Path == "parse.parser");
        Assert.Equal("lines", LocalParser());
        Assert.Contains("config.pull.rejected", _fx.AuditTypes());
    }

    [Fact]
    public async Task A_remote_config_that_is_not_a_workflow_is_rejected()
    {
        _fx.WriteLocal(RemoteFixture.Workflow());
        var broken = RemoteFixture.Workflow();
        broken["extract"]!["kindd"] = "zip";
        _fx.Api.SetConfig("wf", broken);

        Assert.Equal(SyncOutcome.PullRejected, (await Sync()).Outcome);
        Assert.Equal("lines", LocalParser());
    }

    [Fact]
    public async Task When_the_api_is_down_sync_fails_and_nothing_changes()
    {
        _fx.WriteLocal(RemoteFixture.Workflow());
        _fx.Api.Down = true;

        SyncResult r = await Sync();

        Assert.Equal(SyncOutcome.Failed, r.Outcome);
        Assert.Equal("lines", LocalParser());
        Assert.Contains("config.sync.failed", _fx.AuditTypes());
    }

    [Fact]
    public async Task Environment_overrides_are_not_pushed()
    {
        _fx.WriteLocal(RemoteFixture.Workflow());
        await Sync();
        var env = new Dictionary<string, string>(_fx.Env) { ["FBMCP__WORKFLOWS__WF__PARSE__PARSER"] = "jsonl" };
        ConfigSync withOverride = _fx.Sync(_client, _store, env);

        Assert.Equal(SyncOutcome.Unchanged, (await withOverride.SyncAsync("wf", CancellationToken.None)).Outcome);
        Assert.Equal(1, _fx.Api.Latest("wf")!.Revision);
    }

    [Fact]
    public async Task Push_only_refuses_when_the_remote_changed()
    {
        _fx.WriteLocal(RemoteFixture.Workflow());
        await Sync();
        _fx.WriteLocal(RemoteFixture.Workflow(parser: "logfmt"));
        _fx.Api.SetConfig("wf", RemoteFixture.Workflow(parser: "jsonl"));

        Assert.Equal(SyncOutcome.Conflict, (await _sync.PushOnlyAsync("wf", CancellationToken.None)).Outcome);
        Assert.Equal("logfmt", LocalParser());
        Assert.Equal("jsonl", _fx.Api.Latest("wf")!.Config["parse"]!["parser"]!.GetValue<string>());
    }

    [Fact]
    public async Task Pull_takes_the_remote_even_over_local_changes()
    {
        _fx.WriteLocal(RemoteFixture.Workflow());
        await Sync();
        _fx.WriteLocal(RemoteFixture.Workflow(parser: "logfmt"));
        _fx.Api.SetConfig("wf", RemoteFixture.Workflow(parser: "jsonl"));

        await _sync.PullAsync("wf", CancellationToken.None);

        Assert.Equal("jsonl", LocalParser());
        Assert.Contains(_store.History("wf"), r => r.Origin == RevisionOrigins.LocalOverridden);
    }

    [Fact]
    public async Task Diff_lists_what_differs()
    {
        _fx.WriteLocal(RemoteFixture.Workflow());
        _fx.Api.SetConfig("wf", RemoteFixture.Workflow(parser: "jsonl", description: "remote"));

        var diff = await _sync.DiffAsync("wf", CancellationToken.None);

        var paths = diff!.Select(c => c!["path"]!.GetValue<string>()).ToList();
        Assert.Contains("parse.parser", paths);
        Assert.Contains("description", paths);
    }
}
