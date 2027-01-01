// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Config.Validation;
using Fbmcp.Pipeline;

namespace Fbmcp.Remote.Tests;

public sealed class AgentTests : IDisposable
{
    private readonly RemoteFixture _fx = new();
    private readonly HttpRemoteApi _client;

    public AgentTests()
    {
        _client = _fx.Client();
        _fx.WriteLocal(RemoteFixture.Workflow());
    }

    public void Dispose()
    {
        _client.Dispose();
        _fx.Dispose();
    }

    private static readonly AgentOptions Fast = new()
    {
        PollWaitSeconds = 0,
        IdleDelay = TimeSpan.FromMilliseconds(20),
        ErrorDelay = TimeSpan.FromMilliseconds(20),
        MaxErrorDelay = TimeSpan.FromMilliseconds(100),
        AuditShipInterval = TimeSpan.FromMilliseconds(200),
        EventFlushInterval = TimeSpan.FromMilliseconds(20),
        ReportDeadline = TimeSpan.FromSeconds(10),
        DuplicateWait = TimeSpan.FromMilliseconds(200),
        DuplicateRetryDelay = TimeSpan.FromMilliseconds(20),
    };

    private AgentService Agent(IRunObserver? runObserver = null) => new(new AgentContext
    {
        Instance = _fx.Instance(),
        Api = _client,
        Trail = _fx.Trail(),
        Environment = _fx.Env,
        NativeCheck = wf => NativeValidator.ValidateWorkflow(wf),
        Options = Fast,
        RunObserver = runObserver,
    });

    private WorkItem Item(string workId = "work-1", string? archive = null, string workflow = "wf") => new()
    {
        WorkId = workId,
        WorkflowId = workflow,
        Archives = [archive ?? _fx.Zip()],
        RequestedBy = "alice",
        RequestId = "req-1",
    };

    [Fact]
    public async Task A_second_instance_with_the_same_id_stops_at_register()
    {
        _fx.Api.ActiveSessions["agent-1"] = "another-process";
        using AgentService agent = Agent();

        var ex = await Assert.ThrowsAsync<DuplicateAgentException>(() => agent.RunAsync(CancellationToken.None));

        Assert.Contains("agent-1", ex.Message, StringComparison.Ordinal);
        Assert.Contains("agent.duplicate", _fx.AuditTypes());
        Assert.True(_fx.Api.Conflicts > 1, "it tried again before giving up");
        _fx.AssertAuditVerifies();
    }

    [Fact]
    public async Task A_restart_waits_until_the_old_session_ends()
    {
        _fx.Api.ActiveSessions["agent-1"] = "the-stopped-process";
        _fx.Api.SessionEndsAfterConflicts = 2;
        using AgentService agent = Agent();
        using var cts = new CancellationTokenSource();
        Task run = agent.RunAsync(cts.Token);
        while (_fx.Api.Registrations.Count == 0 && !run.IsCompleted) await Task.Delay(10);
        await cts.CancelAsync();
        await run;

        Assert.Equal(agent.SessionId, _fx.Api.Registrations.Single().SessionId);
        Assert.DoesNotContain("agent.duplicate", _fx.AuditTypes());
    }

    [Fact]
    public async Task Register_sends_a_session_and_a_restart_of_the_same_session_is_accepted()
    {
        using AgentService agent = Agent();
        using var cts = new CancellationTokenSource();
        Task run = agent.RunAsync(cts.Token);
        while (_fx.Api.Registrations.Count == 0) await Task.Delay(10);
        await cts.CancelAsync();
        await run;

        AgentRegistration r = _fx.Api.Registrations[0];
        Assert.Equal("agent-1", r.AgentId);
        Assert.Equal(agent.SessionId, r.SessionId);
        Assert.Equal(32, r.SessionId!.Length);
    }

    private static void Sqlite(string db, string sql)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("sqlite3", [db])
        {
            RedirectStandardInput = true,
            RedirectStandardError = true,
        })!;
        p.StandardInput.Write(sql + ";\n");
        p.StandardInput.Close();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, p.StandardError.ReadToEnd());
    }

    [Fact]
    public async Task A_source_work_item_keeps_its_cursor_in_fbmcp_c()
    {
        string db = Path.Combine(_fx.Inputs, "events.db");
        Sqlite(db, "CREATE TABLE events (id INTEGER PRIMARY KEY, msg TEXT); INSERT INTO events VALUES (1, 'one'), (2, 'two')");
        _fx.WriteLocal(JsonNode.Parse($$"""
            {
              "schemaVersion": 10,
              "id": "wf",
              "source": { "kind": "db", "terminal": "T1",
                          "db": { "driver": "sqlite", "connection": "{{db}}", "table": "events", "cursorColumn": "id" } },
              "parse": { },
              "report": { "attributes": [ "msg" ], "reporters": [ { "type": "csv", "path": "out/report.csv" } ] }
            }
            """)!.AsObject());
        using AgentService agent = Agent();
        WorkItem item = Item() with { Archives = [] };

        RunResult? first = await agent.HandleAsync(item, CancellationToken.None);
        Assert.True(first!.Status == RunStatus.Succeeded, first.Error);
        Assert.Equal(2UL, first.Source!.RecordsSeen);
        Assert.True(first.Source.CursorSaved);
        Assert.Equal("i:2", _fx.Api.SourceCursors["wf"].Cursor);
        Assert.False(Directory.Exists(Path.Combine(_fx.Root, "work", "cursors")), "no local cursor in remote mode");

        Sqlite(db, "INSERT INTO events VALUES (3, 'three')");
        RunResult? second = await agent.HandleAsync(item with { WorkId = "work-2" }, CancellationToken.None);
        Assert.True(second!.Status == RunStatus.Succeeded, second.Error);
        Assert.Equal(1UL, second.Source!.RecordsSeen);

        _fx.Api.SourcesBusy.Add("wf");
        RunResult? busy = await agent.HandleAsync(item with { WorkId = "work-3" }, CancellationToken.None);
        // Not a run: nothing read, the work item ends with the reason.
        Assert.Equal(RunStatus.Failed, busy!.Status);
        Assert.Contains("another agent", busy.Error);
        Assert.Null(busy.Source);
    }

    [Theory]
    [InlineData(true, "new")]
    [InlineData(false, "old")] // The API does not answer: the read uses the config it has.
    public async Task A_scheduled_read_uses_the_latest_config(bool reachable, string table)
    {
        string db = Path.Combine(_fx.Inputs, "events.db");
        Sqlite(db, "CREATE TABLE old (id INTEGER PRIMARY KEY, msg TEXT); INSERT INTO old VALUES (1, 'from old'); " +
            "CREATE TABLE new (id INTEGER PRIMARY KEY, msg TEXT); INSERT INTO new VALUES (1, 'from new')");
        JsonObject Reads(string from) => JsonNode.Parse($$"""
            {
              "schemaVersion": 10,
              "id": "wf",
              "source": { "kind": "db", "terminal": "T1", "schedule": { "intervalSec": 3600 },
                          "db": { "driver": "sqlite", "connection": "{{db}}", "table": "{{from}}", "cursorColumn": "id" } },
              "parse": { },
              "report": { "attributes": [ "msg" ], "reporters": [ { "type": "csv", "path": "out/report.csv" } ] }
            }
            """)!.AsObject();
        _fx.WriteLocal(Reads("old"));
        _fx.Api.SetConfig("wf", Reads("new"));
        if (!reachable) _fx.Api.Unreadable = "wf";
        var sources = new SourceScheduler(_fx.Instance(), _fx.Env, _fx.Trail(), wf => NativeValidator.ValidateWorkflow(wf), null);
        using var agent = new AgentService(new AgentContext
        {
            Instance = _fx.Instance(),
            Api = _client,
            Trail = _fx.Trail(),
            Environment = _fx.Env,
            Options = Fast,
            Sources = sources, // The agent makes it catch up before each read.
        });
        using var cts = new CancellationTokenSource();
        Task run = sources.RunAsync(null, cts.Token);
        string report = Path.Combine(_fx.Root, "workflows", "out", "report.csv");
        await Until(() => File.Exists(report) && File.ReadAllText(report).Contains("from ", StringComparison.Ordinal), "the source is read");
        await cts.CancelAsync();
        await run;
        Assert.Contains("from " + table, File.ReadAllText(report), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Remote_runs_carry_the_instance_and_its_backup_folder()
    {
        using AgentService agent = Agent();
        RunResult? r = await agent.HandleAsync(Item(), CancellationToken.None);

        Assert.Equal("agent-1", r!.InstanceId);
        Assert.Equal(Path.Combine(_fx.Root, "backup"), r.BackupDir);
        JsonNode result = _fx.Api.EventsOf(r.RunId)[^1].Data;
        Assert.Equal("agent-1", result["instanceId"]!.GetValue<string>());
        Assert.Equal("", result["terminals"]![0]!["terminal"]!.GetValue<string>());
        Assert.Equal(3, result["summary"]![0]!["matched"]!.GetValue<int>());
    }

    [Fact]
    public async Task Work_is_claimed_run_and_reported()
    {
        using AgentService agent = Agent();
        RunResult? r = await agent.HandleAsync(Item(), CancellationToken.None);

        Assert.NotNull(r);
        Assert.Equal(RunStatus.Succeeded, r.Status);
        Assert.Equal(3UL, r.Report!.RowsOut);

        List<RemoteRunEvent> events = _fx.Api.EventsOf(r.RunId);
        Assert.Equal(RunEventTypes.RunStarted, events[0].Type);
        Assert.Equal(RemoteEventsObserver.RunResultType, events[^1].Type);
        Assert.Equal(Enumerable.Range(1, events.Count).Select(i => (long)i), events.Select(e => e.Seq));
        Assert.Equal("succeeded", events[^1].Data["status"]!.GetValue<string>());

        List<string> audit = _fx.AuditTypes();
        Assert.True(audit.IndexOf("work.claimed") < audit.IndexOf("run.started"));
        Assert.Equal("work.finished", audit[^1]);
        _fx.AssertAuditVerifies();
    }

    [Fact]
    public async Task The_requester_is_the_actor_in_the_audit_trail()
    {
        using AgentService agent = Agent();
        await agent.HandleAsync(Item(), CancellationToken.None);

        string line = Directory.GetFiles(_fx.AuditDir, "????-??-??.ndjson").SelectMany(File.ReadAllLines)
            .First(l => l.Contains("\"type\":\"work.claimed\"", StringComparison.Ordinal));
        Assert.Equal("remote:alice", JsonNode.Parse(line)!["actor"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_same_work_id_never_runs_twice()
    {
        using AgentService agent = Agent();
        Assert.NotNull(await agent.HandleAsync(Item(), CancellationToken.None));
        Assert.Null(await agent.HandleAsync(Item(), CancellationToken.None));

        // A new agent (a restart) remembers too.
        using AgentService restarted = Agent();
        Assert.Null(await restarted.HandleAsync(Item(), CancellationToken.None));

        Assert.Single(Directory.GetDirectories(Path.Combine(_fx.Root, "work", "runs")));
        Assert.Equal(2, _fx.AuditTypes().Count(t => t == "work.duplicate"));
    }

    [Fact]
    public async Task With_free_slots_an_item_offered_again_before_its_claim_runs_once()
    {
        _fx.Api.ReofferUntilClaimed = true;
        _fx.Api.Offer(Item("work-1"));
        _fx.Api.Offer(Item("work-2"));

        using AgentService agent = Agent();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Task run = agent.RunAsync(cts.Token);
        while (_fx.Api.Results().Count < 2 && !cts.IsCancellationRequested) await Task.Delay(20);
        await Task.Delay(200); // Room for a duplicate run to show up.
        await cts.CancelAsync();
        await run;

        Assert.Equal(new Dictionary<string, int> { ["work-1"] = 1, ["work-2"] = 1 }, _fx.Api.ClaimCounts);
        Assert.Equal(2, Directory.GetDirectories(Path.Combine(_fx.Root, "work", "runs")).Length);
    }

    [Fact]
    public async Task Work_claimed_by_another_agent_is_skipped()
    {
        _fx.Api.ClaimedElsewhere("work-1");
        using AgentService agent = Agent();

        Assert.Null(await agent.HandleAsync(Item(), CancellationToken.None));
        Assert.Contains("work.skipped", _fx.AuditTypes());
        Assert.False(Directory.Exists(Path.Combine(_fx.Root, "work", "runs")));
    }

    [Fact]
    public async Task A_cancel_request_from_the_api_cancels_the_run()
    {
        _fx.Api.LeaseSeconds = 1;
        _fx.Api.RequestCancel("work-1");
        using AgentService agent = Agent(new SlowFiles());

        RunResult? r = await agent.HandleAsync(Item(archive: _fx.Zip(files: 30)), CancellationToken.None);

        Assert.Equal(RunStatus.Cancelled, r!.Status);
        Assert.Contains("work.cancel.requested", _fx.AuditTypes());
        Assert.Equal("cancelled", _fx.Api.Results().Single()["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_lost_lease_cancels_the_run()
    {
        _fx.Api.LeaseSeconds = 1;
        _fx.Api.LoseLease("work-1");
        using AgentService agent = Agent(new SlowFiles());

        RunResult? r = await agent.HandleAsync(Item(archive: _fx.Zip(files: 30)), CancellationToken.None);

        Assert.Equal(RunStatus.Cancelled, r!.Status);
        Assert.Contains("work.lease.lost", _fx.AuditTypes());
    }

    [Fact]
    public async Task A_workflow_this_agent_does_not_serve_is_reported_as_failed()
    {
        using AgentService agent = Agent();
        RunResult? r = await agent.HandleAsync(Item(workflow: "other"), CancellationToken.None);

        Assert.Equal(RunStatus.Failed, r!.Status);
        Assert.Contains("not served by this agent", r.Error, StringComparison.Ordinal);
        Assert.Contains("not served", _fx.Api.Results().Single()["error"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(r.RunDirectory, WorkflowRunner.RunFileName)));
    }

    [Fact]
    public async Task An_archive_outside_the_allowed_roots_is_refused()
    {
        string outside = Path.Combine(_fx.Root, "outside.zip");
        File.Copy(_fx.Zip(), outside);
        using AgentService agent = Agent();

        RunResult? r = await agent.HandleAsync(Item(archive: outside), CancellationToken.None);

        Assert.Equal(RunStatus.Failed, r!.Status);
        Assert.Contains("not under an allowed input root", r.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_given_revision_is_used_instead_of_the_latest()
    {
        _fx.Api.SetConfig("wf", RemoteFixture.Workflow(description: "revision one"));
        _fx.Api.SetConfig("wf", RemoteFixture.Workflow(description: "revision two"));
        using AgentService agent = Agent();

        RunResult? r = await agent.HandleAsync(Item() with { Revision = 1 }, CancellationToken.None);

        Assert.Equal(RunStatus.Succeeded, r!.Status);
        Assert.Equal(1, r.Revision);
        using var record = JsonDocument.Parse(File.ReadAllText(Path.Combine(r.RunDirectory, WorkflowRunner.RunFileName)));
        Assert.Equal("revision one", record.RootElement.GetProperty("config").GetProperty("description").GetString());
    }

    [Fact]
    public async Task Per_run_overrides_apply_and_only_their_names_are_audited()
    {
        using AgentService agent = Agent();
        RunResult? r = await agent.HandleAsync(Item() with { Sets = ["""extract.match.extensions=[".nothing"]"""] }, CancellationToken.None);

        Assert.Contains(r!.Warnings, w => w.Contains("no files matched", StringComparison.Ordinal));
        string claimed = Directory.GetFiles(_fx.AuditDir, "????-??-??.ndjson").SelectMany(File.ReadAllLines)
            .First(l => l.Contains("\"type\":\"work.claimed\"", StringComparison.Ordinal));
        Assert.Contains("\"sets\":[\"extract.match.extensions\"]", claimed, StringComparison.Ordinal);
        Assert.DoesNotContain(".nothing", claimed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_serve_loop_registers_runs_work_and_ships_the_audit_trail()
    {
        _fx.Api.Offer(Item("work-a"));
        _fx.Api.Offer(Item("work-b", archive: _fx.Zip("b.zip")));
        using AgentService agent = Agent();
        using var cts = new CancellationTokenSource();

        Task loop = agent.RunAsync(cts.Token);
        await WaitFor(() => _fx.Api.Results().Count == 2);
        await cts.CancelAsync();
        await loop.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal("agent-1", _fx.Api.Registrations.Single().AgentId);
        Assert.All(_fx.Api.Results(), res => Assert.Equal("succeeded", res["status"]!.GetValue<string>()));
        List<string> audit = _fx.AuditTypes();
        Assert.Equal("agent.stopped", audit[^1]);
        Assert.Equal(audit.Count, _fx.Api.Audit.Count); // Everything was sent, through the last entry.
        Assert.Null(_fx.Api.Latest("wf")); // The local workflow is never sent.
        _fx.AssertAuditVerifies();
    }

    private int ConfigReads(string id)
    {
        lock (_fx.Api.Requests) return _fx.Api.Requests.ToArray().Count(r => r.Method == "GET" && r.Path == $"workflows/{id}/config");
    }

    private static async Task Until(Func<bool> done, string what)
    {
        for (int i = 0; i < 500 && !done(); i++) await Task.Delay(10);
        Assert.True(done(), what);
    }

    [Fact]
    public async Task A_poll_tells_which_configs_changed_and_only_those_are_read()
    {
        _fx.Api.Assigned = ["wf", "other"];
        _fx.Api.SetConfig("wf", RemoteFixture.Workflow());
        _fx.Api.SetConfig("other", RemoteFixture.Workflow("other"));
        using AgentService agent = Agent();
        using var cts = new CancellationTokenSource();
        Task run = agent.RunAsync(cts.Token);
        await Until(() => ConfigReads("other") == 1, "the first sync reads both");
        await Task.Delay(300);
        Assert.Equal((1, 1), (ConfigReads("wf"), ConfigReads("other")));

        _fx.Api.SetConfig("wf", RemoteFixture.Workflow(parser: "jsonl"));
        await Until(() => _fx.Store().Load("wf").Config?.Parse.Parser == "jsonl", "the change is taken");
        await Task.Delay(200);
        Assert.Equal((2, 1), (ConfigReads("wf"), ConfigReads("other")));

        _fx.Api.Assigned = ["wf"];
        await Until(() => !File.Exists(_fx.WorkflowFile("other")), "an unassigned workflow is removed");
        Assert.Equal((2, 1), (ConfigReads("wf"), ConfigReads("other")));
        await cts.CancelAsync();
        await run;
    }

    [Fact]
    public async Task A_config_that_cannot_be_read_is_tried_again_and_holds_back_no_work()
    {
        _fx.Api.Assigned = ["wf", "other"];
        _fx.Api.Unreadable = "other";
        _fx.Api.SetConfig("wf", RemoteFixture.Workflow());
        _fx.Api.SetConfig("other", RemoteFixture.Workflow("other"));
        using AgentService agent = Agent();
        using var cts = new CancellationTokenSource();
        Task run = agent.RunAsync(cts.Token);
        await Until(() => ConfigReads("other") >= 2, "it is tried again");
        _fx.Api.Offer(Item());
        await Until(() => _fx.Api.Results().Count == 1, "work goes on");
        _fx.Api.Unreadable = null;
        await Until(() => File.Exists(_fx.WorkflowFile("other")), "it is taken in the end");
        await cts.CancelAsync();
        await run;
    }

    [Fact]
    public async Task An_unreachable_api_is_recorded_once_and_the_agent_waits()
    {
        _fx.Api.Down = true;
        using AgentService agent = Agent();
        using var cts = new CancellationTokenSource();

        Task loop = agent.RunAsync(cts.Token);
        await Task.Delay(300);
        _fx.Api.Down = false;
        await WaitFor(() => _fx.Api.Registrations.Count == 1);
        await cts.CancelAsync();
        await loop.WaitAsync(TimeSpan.FromSeconds(30));

        List<string> audit = _fx.AuditTypes();
        Assert.Equal(1, audit.Count(t => t == "remote.unreachable"));
        Assert.Equal(1, audit.Count(t => t == "remote.reachable"));
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        DateTime giveUp = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < giveUp, "timed out");
            await Task.Delay(20);
        }
    }

    /// <summary>Makes each file take a while, so a run is still going when its lease is renewed.</summary>
    private sealed class SlowFiles : IRunObserver
    {
        public void OnEvent(RunEvent e)
        {
            if (e.Type == RunEventTypes.FileFinished) Thread.Sleep(100);
        }
    }
}
