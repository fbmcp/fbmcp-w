// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Text.Json;
using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;

namespace Fbmcp.Pipeline.Tests;

/// <summary>Sources of kind plug (docs/features/plugs.md), with shell scripts as plugs.</summary>
public sealed class PlugTests
{
    private const string Csv = "ts,level,msg\n2026-12-01,sale,a\n2026-12-01,sale,\"b, c\"\n2026-12-02,sale,d\n";

    private static LoadedConfig<WorkflowConfig> Workflow(Fixture f, string settings = "", string filter = "", IReadOnlyDictionary<string, string>? env = null)
    {
        string file = Path.Combine(f.Root, "workflows", "homes.json");
        File.WriteAllText(file, $$"""
            {
              "schemaVersion": 10,
              "id": "homes",
              "source": { "kind": "plug", "terminal": "Dubai", "plug": { "name": "fake", "settings": { {{settings}} } } },
              "parse": { "parser": "csv", "settings": { "time_keys": ["ts"] } {{filter}} },
              "report": { "attributes": [ "level", "msg" ], "reporters": [ { "type": "csv", "path": "out/report.csv" } ] }
            }
            """);
        LoadedConfig<WorkflowConfig> loaded = ConfigLoader.LoadWorkflow(file, new LoadOptions { Environment = env ?? new Dictionary<string, string>() });
        Assert.False(loaded.HasErrors, string.Join("; ", loaded.Issues));
        return loaded;
    }

    /// <summary>A plug that keeps its request in request.json and runs <paramref name="body"/> in its output folder.</summary>
    private static RuntimeConfig Plug(Fixture f, string body, int timeoutSec = 30)
    {
        string path = Path.Combine(f.Root, "fake-plug.sh");
        File.WriteAllText(path, $"#!/bin/sh\ncat > '{f.Root}/request.json'\nenv > '{f.Root}/env.txt'\n{body}\n");
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("the fake plugs are shell scripts");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return new RuntimeConfig { Plugs = [new PlugConfig { Name = "fake", Path = path, AllowedHosts = ["data.test"], TimeoutSec = timeoutSec }] };
    }

    private static string Writes(string csv, string reply) =>
        $"cat > rows.csv <<'EOF'\n{csv}EOF\nprintf original > page.gz\ncat <<'EOF'\n{reply}\nEOF";

    private const string Ready = """{"status":"ready","files":["rows.csv"],"rows":3,"originals":["page.gz"],"cursor":"v1","requests":2,"bytes":8}""";

    private static RunRequest Request(Fixture f, LoadedConfig<WorkflowConfig> wf, RuntimeConfig runtime) => new()
    {
        Workflow = wf,
        Archives = [],
        WorkDir = f.WorkDir,
        BackupDir = Path.Combine(f.Root, "backup"),
        InstanceId = "test",
        Runtime = runtime,
    };

    private static JsonElement Asked(Fixture f)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(f.Root, "request.json")));
        return doc.RootElement.Clone();
    }

    [Fact]
    public void A_plugs_files_are_reported_its_originals_kept_and_its_cursor_given_back()
    {
        using var f = new Fixture();
        LoadedConfig<WorkflowConfig> wf = Workflow(f, "\"dataset\": \"sales\"");
        RunResult first = WorkflowRunner.Run(Request(f, wf, Plug(f, Writes(Csv, Ready))));

        Assert.True(first.Status == RunStatus.Succeeded, first.Error);
        Assert.Equal(["a", "b, c", "d"], f.CsvTable().Select(r => r["msg"]));
        Assert.Equal(("plug", "plug:fake", 3UL, 2U), (first.Source!.Kind, first.Source.Name, first.Source.RecordsSeen, first.Source.Requests));
        Assert.True(first.Source.CursorSaved);
        OriginalFile original = Assert.Single(first.Source.Originals);
        Assert.Equal("original", File.ReadAllText(original.Path));
        Assert.StartsWith(Path.Combine(f.Root, "backup", "sources", "homes"), original.Path, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(first.RunDirectory, "plug")));
        JsonElement asked = Asked(f);
        Assert.False(asked.TryGetProperty("cursor", out _));
        Assert.Equal("sales", asked.GetProperty("settings").GetProperty("dataset").GetString());
        Assert.Equal("data.test", asked.GetProperty("allowedHosts")[0].GetString());

        RunResult second = WorkflowRunner.Run(Request(f, wf, Plug(f, """echo '{"status":"nothing","cursor":"v1"}'""")));
        Assert.True(second.Status == RunStatus.Succeeded, second.Error);
        Assert.Equal("v1", Asked(f).GetProperty("cursor").GetString());
        Assert.True(second.Source!.Resumed && second.Source.CursorSaved);
        Assert.Equal(0UL, second.Source.RecordsSeen);
    }

    [Fact]
    public void An_original_is_kept_once_however_often_a_run_is_tried_again()
    {
        using var f = new Fixture();
        LoadedConfig<WorkflowConfig> wf = Workflow(f);
        RunResult failed = WorkflowRunner.Run(Request(f, wf, Plug(f, Writes(Csv, Ready.Replace("\"rows\":3", "\"rows\":4")))));
        Assert.Equal(RunStatus.Failed, failed.Status);
        RunResult again = WorkflowRunner.Run(Request(f, wf, Plug(f, Writes(Csv, Ready))));
        Assert.True(again.Status == RunStatus.Succeeded, again.Error);
        Assert.Equal(failed.Source!.Originals, again.Source!.Originals);
        string sources = Path.Combine(f.Root, "backup", "sources");
        Assert.Single(Directory.GetFiles(sources, "*", SearchOption.AllDirectories));

        // The same name with other content is another file.
        RunResult other = WorkflowRunner.Run(Request(f, wf, Plug(f, Writes(Csv, Ready).Replace("printf original", "printf 0riginal"))));
        Assert.True(other.Status == RunStatus.Succeeded, other.Error);
        Assert.Equal(2, Directory.GetFiles(sources, "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public void A_filter_applies_to_a_plugs_rows()
    {
        using var f = new Fixture();
        LoadedConfig<WorkflowConfig> wf = Workflow(f, filter: """, "filter": { "attribute": "msg", "equals": "d" } """);
        RunResult run = WorkflowRunner.Run(Request(f, wf, Plug(f, Writes(Csv, Ready))));
        Assert.True(run.Status == RunStatus.Succeeded, run.Error);
        Assert.Equal(1UL, run.Source!.RecordsMatched);
        Assert.Equal("d", Assert.Single(f.CsvTable())["msg"]);
    }

    [Theory]
    [InlineData("""echo '{"status":"failed","message":"the columns changed"}'""", "the columns changed")]
    [InlineData("echo broken >&2; exit 3", "exit code 3: broken")]
    [InlineData("echo hello", "did not answer")]
    [InlineData("""echo '{"status":"ready","files":[]}'""", "without a cursor")]
    [InlineData("""echo '{"status":"ready","files":["../../../../in/x.csv"],"cursor":"c"}'""", "not in its output folder")]
    [InlineData("ln -s /etc/hosts rows.csv; echo '{\"status\":\"ready\",\"files\":[\"rows.csv\"],\"cursor\":\"c\"}'", "not in its output folder")]
    [InlineData("""printf 'ts,level,msg\n2026-12-01,a,b\n' > r.csv; echo '{"status":"ready","files":["r.csv"],"rows":2,"cursor":"c"}'""", "wrote 2 records, but fbmp read 1")]
    public void A_plug_that_fails_or_answers_wrongly_fails_the_run_and_moves_no_cursor(string body, string error)
    {
        using var f = new Fixture();
        RunResult run = WorkflowRunner.Run(Request(f, Workflow(f), Plug(f, body)));
        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Contains(error, run.Error, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(f.WorkDir, "cursors", "homes.json")));
        Assert.False(Directory.Exists(Path.Combine(run.RunDirectory, "plug")));
    }

    [Fact]
    public void A_plug_sees_no_variable_of_the_agent_and_its_messages_show_no_secret()
    {
        using var f = new Fixture();
        Environment.SetEnvironmentVariable("FBMCP_PLUG_TEST_SECRET", "agent-token");
        var env = new Dictionary<string, string> { ["SITE_KEY"] = "s3cret-value" };
        LoadedConfig<WorkflowConfig> wf = Workflow(f, "\"siteKey\": \"${env:SITE_KEY}\"", env: env);
        RunResult run = WorkflowRunner.Run(Request(f, wf, Plug(f, """echo '{"status":"failed","message":"refused s3cret-value"}'""")));
        Assert.Equal("s3cret-value", Asked(f).GetProperty("settings").GetProperty("siteKey").GetString());
        Assert.DoesNotContain("agent-token", File.ReadAllText(Path.Combine(f.Root, "env.txt")), StringComparison.Ordinal);
        Assert.Contains("refused ***", run.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("s3cret-value", File.ReadAllText(Path.Combine(run.RunDirectory, "run.json")), StringComparison.Ordinal);
    }

    [Fact]
    public void A_plug_that_takes_too_long_is_stopped_with_its_children()
    {
        using var f = new Fixture();
        var took = Stopwatch.StartNew();
        RunResult run = WorkflowRunner.Run(Request(f, Workflow(f), Plug(f, "sleep 60 & sleep 60; echo never", timeoutSec: 1)));
        Assert.Contains("stopped after 1 seconds", run.Error, StringComparison.Ordinal);
        Assert.True(took.Elapsed < TimeSpan.FromSeconds(20), took.Elapsed.ToString());
    }

    [Fact]
    public void Cancelling_the_run_stops_the_plug()
    {
        using var f = new Fixture();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        RunResult run = WorkflowRunner.Run(Request(f, Workflow(f), Plug(f, "sleep 60")), cancel.Token);
        Assert.Equal(RunStatus.Cancelled, run.Status);
        // The source is free again.
        Assert.Equal(RunStatus.Succeeded, WorkflowRunner.Run(Request(f, Workflow(f), Plug(f, Writes(Csv, Ready)))).Status);
    }

    [Fact]
    public void A_scheduled_read_waits_for_its_time_unless_the_plug_has_more()
    {
        using var f = new Fixture();
        LoadedConfig<WorkflowConfig> wf = Workflow(f);
        var month = new SourceScheduleConfig { IntervalSec = 30 * 86400 };
        RunResult part = WorkflowRunner.Run(Request(f, wf, Plug(f, Writes(Csv, Ready.Replace("ready", "more")))) with { SourceSchedule = month });
        Assert.True(part.Status == RunStatus.Succeeded && part.Source!.More, part.Error);

        // As after a restart: more to fetch goes on at once, a finished read waits.
        RunResult rest = WorkflowRunner.Run(Request(f, wf, Plug(f, Writes(Csv, Ready.Replace("v1", "v2")))) with { SourceSchedule = month });
        Assert.True(rest.Status == RunStatus.Succeeded && !rest.Source!.More, rest.Error);
        Assert.Equal("v1", Asked(f).GetProperty("cursor").GetString());
        var early = Assert.Throws<SourceNotDueException>(() => WorkflowRunner.Run(Request(f, wf, Plug(f, "exit 9")) with { SourceSchedule = month }));
        Assert.InRange(early.Due, DateTimeOffset.UtcNow.AddDays(29), DateTimeOffset.UtcNow.AddDays(31));

        // On a day of the month: the same day for every source, whenever each was read.
        var first = new SourceScheduleConfig { DayOfMonth = 1 };
        early = Assert.Throws<SourceNotDueException>(() => WorkflowRunner.Run(Request(f, wf, Plug(f, "exit 9")) with { SourceSchedule = first }));
        Assert.Equal((1, TimeSpan.Zero), (early.Due.Day, early.Due.TimeOfDay));
        Assert.InRange(early.Due, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(32));

        // By hand it runs any time.
        Assert.Equal(RunStatus.Failed, WorkflowRunner.Run(Request(f, wf, Plug(f, "exit 9"))).Status);
    }

    [Fact]
    public void The_run_slot_is_taken_after_the_fetch_and_given_back()
    {
        using var f = new Fixture();
        using var slots = new SemaphoreSlim(1);
        bool fetched = false;
        RunResult run = WorkflowRunner.Run(Request(f, Workflow(f), Plug(f, Writes(Csv, Ready))) with
        {
            TakeSlot = ct =>
            {
                fetched = File.Exists(Path.Combine(f.Root, "request.json"));
                slots.Wait(ct);
                return new Release(slots);
            },
        });
        Assert.True(run.Status == RunStatus.Succeeded, run.Error);
        Assert.True(fetched);
        Assert.Equal(1, slots.CurrentCount);
    }

    private sealed class Release(SemaphoreSlim slots) : IDisposable
    {
        public void Dispose() => slots.Release();
    }
}
