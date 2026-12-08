// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Fbmcp.Cli;

namespace Fbmcp.Remote.Tests;

/// <summary>The remote commands of the CLI, against the fake API.</summary>
public sealed class CliRemoteTests : IDisposable
{
    private readonly RemoteFixture _fx = new();

    public CliRemoteTests() => _fx.WriteLocal(RemoteFixture.Workflow());

    public void Dispose() => _fx.Dispose();

    private static readonly AgentOptions Fast = new()
    {
        PollWaitSeconds = 0,
        IdleDelay = TimeSpan.FromMilliseconds(20),
        ErrorDelay = TimeSpan.FromMilliseconds(20),
        EventFlushInterval = TimeSpan.FromMilliseconds(20),
        AuditShipInterval = TimeSpan.FromMilliseconds(200),
    };

    private (int Code, string Out, string Err) Run(CancellationToken ct, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        int code = CliApp.Run([.. args, "--config", _fx.ConfigFile], output, error, _fx.Env, _fx.Api, Fast, ct);
        return (code, output.ToString(), error.ToString());
    }

    private (int Code, string Out, string Err) Run(params string[] args) => Run(CancellationToken.None, args);

    [Fact]
    public void Config_sync_pulls_then_reports_unchanged()
    {
        _fx.Api.SetConfig("wf", RemoteFixture.Workflow(parser: "jsonl"));

        var first = Run("config", "sync");
        var second = Run("config", "sync", "-w", "wf");

        Assert.True(first.Code == ExitCodes.Ok, first.Err);
        // The fixture's local file was never synced, so it counts as a local change: kept in history, remote taken.
        Assert.Contains("wf: remotewon", first.Out, StringComparison.Ordinal);
        Assert.Contains("config.pulled", _fx.AuditTypes());
        Assert.Contains("wf: unchanged", second.Out, StringComparison.Ordinal);
        Assert.Contains("command.finished", _fx.AuditTypes());
    }

    [Fact]
    public void There_is_no_config_push_command()
    {
        var (code, _, _) = Run("config", "push");

        Assert.NotEqual(ExitCodes.Ok, code);
        Assert.DoesNotContain(_fx.Api.Requests, r => r.Method == "PUT");
    }

    [Fact]
    public void Config_diff_prints_the_changes()
    {
        _fx.Api.SetConfig("wf", RemoteFixture.Workflow(parser: "jsonl"));

        var (code, output, _) = Run("config", "diff", "-w", "wf");

        Assert.Equal(ExitCodes.Ok, code);
        using var doc = JsonDocument.Parse(output);
        Assert.Contains(doc.RootElement.EnumerateArray(), c => c.GetProperty("path").GetString() == "parse.parser");
    }

    [Fact]
    public void Audit_ship_sends_only_new_entries()
    {
        Run("config", "sync");
        var first = Run("audit", "ship");
        var second = Run("audit", "ship");

        Assert.Equal(ExitCodes.Ok, first.Code);
        Assert.DoesNotContain("sent 0", first.Out, StringComparison.Ordinal);
        Assert.Contains("sent 0 audit entries", second.Out, StringComparison.Ordinal);
        Assert.Equal(_fx.AuditTypes().Count, _fx.Api.Audit.Count);
    }

    [Fact]
    public async Task Serve_runs_work_until_cancelled()
    {
        _fx.Api.Offer(new WorkItem { WorkId = "w1", WorkflowId = "wf", Archives = [_fx.Zip()], RequestedBy = "bob" });
        using var cts = new CancellationTokenSource();

        Task<(int Code, string Out, string Err)> serve = Task.Run(() => Run(cts.Token, "serve"));
        DateTime giveUp = DateTime.UtcNow.AddSeconds(30);
        while (_fx.Api.Results().Count == 0)
        {
            Assert.True(DateTime.UtcNow < giveUp, "no result");
            await Task.Delay(20);
        }
        await cts.CancelAsync();
        var (code, _, err) = await serve.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(code == ExitCodes.Ok, err);
        Assert.Equal("succeeded", _fx.Api.Results().Single()["status"]!.GetValue<string>());
        List<string> audit = _fx.AuditTypes();
        Assert.Equal("license.checked", audit[0]);
        Assert.Equal("command.started", audit[1]);
        Assert.Equal("command.finished", audit[^1]);
        _fx.AssertAuditVerifies();
    }

    [Fact]
    public void Remote_commands_need_remote_mode()
    {
        File.WriteAllText(_fx.ConfigFile, """{ "audit": { "hmacKey": "${env:FBMCP_AUDIT_KEY}" } }""");

        var (code, _, err) = Run("config", "sync");

        Assert.Equal(ExitCodes.InvalidConfig, code);
        Assert.Contains("remote.enabled is false", err, StringComparison.Ordinal);
    }
}
