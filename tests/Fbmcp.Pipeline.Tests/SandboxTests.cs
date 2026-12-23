// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;
using Fbmcp.Config.Validation;
using Fbmcp.Pipeline.Sandbox;
using Xunit;

namespace Fbmcp.Pipeline.Tests;

/// <summary>The sandbox (docs/features/sandbox.md): the production runner, nothing left behind, a verdict per line.</summary>
public sealed class SandboxTests : IDisposable
{
    private readonly Fixture _fx = new();

    public void Dispose() => _fx.Dispose();

    private static string Line(string time, string msg, string? txn = null, string level = "INFO")
    {
        var sb = new StringBuilder("{");
        sb.Append("\"time\":\"2026-11-29T" + time + "Z\",");
        sb.Append("\"level\":\"" + level + "\",\"msg\":\"" + msg + "\"");
        if (txn is not null) sb.Append(",\"txn\":\"" + txn + "\"");
        return sb.Append("}\n").ToString();
    }

    // START 1 opens and never ends; a line no rule or filter wants comes 5 minutes later. A real run never lets that
    // line move the rules' clock, so flow 1 is still open at the end (dropped), not timed out. The sandbox's explain
    // session delivers that line too; it must not change the outcome either.
    private static readonly string Log =
        Line("10:00:00", "PAYMENT START", "1")
        + Line("10:00:01", "PAYMENT START", "2")
        + Line("10:00:03", "PAYMENT END", "2")
        + Line("10:00:04", "disk full", level: "ERROR")
        + Line("10:00:05", "PAYMENT START", "3")
        + Line("10:00:06", "PAYMENT END", "3")
        + Line("10:05:00", "unrelated noise");

    private const string Parse = """{ "parser": "jsonl", "filter": { "and": [ { "attribute": "level", "equals": "ERROR" }, { "contains": "disk" } ] } }""";

    private const string Rules = """
        ,
        "rules": { "entries": [
          { "name": "payment", "kind": "duration", "by": [ "terminal", "attrs.txn" ], "within": "10s",
            "steps": [ { "name": "start", "filter": { "contains": "PAYMENT START" } },
                       { "name": "end", "filter": { "contains": "PAYMENT END" } } ] } ],
          "rowReporters": [ { "type": "csv", "path": "out/rules.csv" } ],
          "summaryReporters": [ { "type": "csv", "path": "out/rule-summary.csv" } ] }
        """;

    /// <summary>A private run folder with the input in input/, as fbmcp-c prepares it.</summary>
    private string RunDir(string inputName, byte[] content)
    {
        string dir = Path.Combine(_fx.Root, "sandbox-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "input"));
        File.WriteAllBytes(Path.Combine(dir, "input", inputName), content);
        return dir;
    }

    private static JsonObject Json(LoadedConfig<WorkflowConfig> wf) =>
        (JsonObject)JsonNode.Parse(File.ReadAllText(wf.Source))!;

    [Fact]
    public void The_sandbox_gives_the_same_results_as_a_real_run()
    {
        string zip = _fx.Zip("a.zip", ("logs/app.log", Log, false));
        LoadedConfig<WorkflowConfig> wf = _fx.Workflow(parse: Parse, attributes: """[ "level", "msg" ]""", extra: Rules);
        RunResult real = _fx.Run(wf, [zip]);
        Assert.True(real.Status == RunStatus.Succeeded, real.Error);

        string dir = RunDir("a.zip", File.ReadAllBytes(zip));
        SandboxResult s = SandboxRunner.Run(new SandboxRequest { Workflow = Json(wf), WorkDir = dir, InputName = "a.zip" });

        Assert.Equal("ok", s.Status);
        RunResult box = s.Run!;
        Assert.Equal(real.Status, box.Status);
        Assert.Equal(real.Files.Select(f => (f.Path, f.Ok, f.RecordsMatched)), box.Files.Select(f => (f.Path, f.Ok, f.RecordsMatched)));
        Assert.Equal(real.Summary.Select(r => (string.Join(",", r.Group.Values), r.Matched)), box.Summary.Select(r => (string.Join(",", r.Group.Values), r.Matched)));
        Assert.Equal(real.Report!.RowsOut, box.Report!.RowsOut);
        Assert.Equal(
            real.Rules!.Rules.Select(c => (c.Name, c.Hits, c.Instances, c.Dropped)),
            box.Rules!.Rules.Select(c => (c.Name, c.Hits, c.Instances, c.Dropped)));
        Assert.Equal(
            real.Rules.Summary.Select(r => (r.Rule, r.Outcome, r.Count, r.DurSumMs)),
            box.Rules.Summary.Select(r => (r.Rule, r.Outcome, r.Count, r.DurSumMs)));
        // START 1 is still open at the end: dropped, not timed out, although the noise line is 5 minutes later.
        Assert.DoesNotContain(real.Rules.Summary, r => r.Outcome == "timeout");
        Assert.DoesNotContain(box.Rules.Summary, r => r.Outcome == "timeout");
        Assert.Equal(2, box.Rules.Summary.Single(r => r.Outcome == "completed").Count);
        Assert.Equal(1, box.Rules.Rules.Single().Dropped);

        // The rows are those of the real report.
        List<Dictionary<string, string>> csv = _fx.CsvTable();
        Assert.Equal(csv.Count, s.Rows.Count);
        Assert.Equal(csv.Select(r => r["msg"]), s.Rows.Select(r => (string)r["msg"]!));
        Assert.Equal(_fx.CsvTable(Path.Combine(_fx.Root, "workflows", "out", "rules.csv")).Count, s.RuleRows.Count);
        // The user's config hash, not the rewritten one's.
        Assert.Equal(wf.Hash, s.ConfigHash);
        Assert.Equal(wf.Hash, box.ConfigHash);
    }

    [Fact]
    public void Every_line_gets_a_verdict_and_a_rejected_line_names_its_condition()
    {
        LoadedConfig<WorkflowConfig> wf = _fx.Workflow(parse: Parse, attributes: """[ "level", "msg" ]""", extra: Rules);
        string dir = RunDir("paste.log", Encoding.UTF8.GetBytes(Log));
        JsonObject json = Json(wf);

        SandboxResult s = SandboxRunner.Run(new SandboxRequest { Workflow = json, WorkDir = dir, InputName = "paste.log" });

        Assert.True(s.Status == "ok", string.Join("; ", s.Issues) + s.Run?.Error);
        SandboxLines lines = s.Lines!;
        Assert.Equal(7, lines.Total);
        Assert.Equal(1, lines.Matched);
        Assert.Equal(5, lines.StepOnly);
        Assert.Equal(1, lines.NotMatched);
        Assert.False(lines.Truncated);

        SandboxLine noise = lines.Lines.Single(l => l.Text.Contains("unrelated", StringComparison.Ordinal));
        Assert.Equal(SandboxVerdicts.NotMatched, noise.Verdict);
        ExplainCondition failed = lines.Conditions[noise.FailedCondition!.Value];
        Assert.Equal("/parse/filter/and/0", failed.Path);
        Assert.Equal("level equals \"ERROR\"", failed.Text);
        Assert.Equal(7UL, noise.Line);

        SandboxLine start = lines.Lines.First(l => l.Text.Contains("PAYMENT START", StringComparison.Ordinal));
        Assert.Equal(SandboxVerdicts.StepOnly, start.Verdict);
        Assert.Equal(["payment › start"], start.RuleSteps);

        Assert.Equal(SandboxVerdicts.Matched, lines.Lines.Single(l => l.Text.Contains("disk full", StringComparison.Ordinal)).Verdict);
    }

    [Fact]
    public void Or_and_not_groups_are_named_when_they_reject()
    {
        string parse = """{ "parser": "jsonl", "filter": { "and": [ { "or": [ { "contains": "a1" }, { "contains": "a2" } ] }, { "not": { "contains": "skip" } } ] } }""";
        LoadedConfig<WorkflowConfig> wf = _fx.Workflow(parse: parse, attributes: """[ "msg" ]""");
        string log = Line("10:00:00", "none here") + Line("10:00:01", "a1 skip") + Line("10:00:02", "a2 ok");
        string dir = RunDir("p.log", Encoding.UTF8.GetBytes(log));
        JsonObject json = Json(wf);

        SandboxLines lines = SandboxRunner.Run(new SandboxRequest { Workflow = json, WorkDir = dir, InputName = "p.log" }).Lines!;

        string Failed(string text) =>
            lines.Conditions[lines.Lines.Single(l => l.Text.Contains(text, StringComparison.Ordinal)).FailedCondition!.Value].Path;
        Assert.Equal("/parse/filter/and/0", Failed("none here"));
        Assert.Equal("/parse/filter/and/1", Failed("a1 skip"));
        Assert.Equal(SandboxVerdicts.Matched, lines.Lines.Single(l => l.Text.Contains("a2 ok", StringComparison.Ordinal)).Verdict);
    }

    [Fact]
    public void Nothing_is_written_outside_the_run_folder_and_no_reporter_of_the_user_runs()
    {
        string outside = Path.Combine(_fx.Root, "evil", "report.csv");
        string reporters = $$"""
            [ { "type": "csv", "path": "{{outside.Replace("\\", "\\\\", StringComparison.Ordinal)}}" },
              { "type": "http", "url": "http://127.0.0.1:9/ingest" } ]
            """;
        LoadedConfig<WorkflowConfig> wf = _fx.Workflow(parse: Parse, reporters: reporters, extra: Rules);
        string zip = _fx.Zip("a.zip", ("logs/app.log", Log, false));
        string dir = RunDir("a.zip", File.ReadAllBytes(zip));
        string[] before = Directory.GetFileSystemEntries(_fx.Root, "*", SearchOption.AllDirectories)
            .Where(p => !p.StartsWith(dir, StringComparison.Ordinal)).Order().ToArray();

        SandboxResult s = SandboxRunner.Run(new SandboxRequest { Workflow = Json(wf), WorkDir = dir, InputName = "a.zip" });

        Assert.Equal("ok", s.Status);
        Assert.False(File.Exists(outside));
        string[] after = Directory.GetFileSystemEntries(_fx.Root, "*", SearchOption.AllDirectories)
            .Where(p => !p.StartsWith(dir, StringComparison.Ordinal)).Order().ToArray();
        Assert.Equal(before, after);
        Assert.DoesNotContain(s.Run!.Report!.Reporters, r => r.Name.Contains("http", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("", s.Run.RunDirectory);
    }

    [Fact]
    public void The_rewrite_keeps_no_reporter_runtime_or_folder_of_the_user()
    {
        JsonObject wf = (JsonObject)JsonNode.Parse("""
            { "id": "x",
              "report": { "runtime": { "plugin_dirs": [ "/plugins" ] }, "reporters": [ { "type": "custom", "plugin": "/x.so" } ] },
              "summary": { "reporters": [ { "type": "http", "url": "http://a" } ] },
              "categories": { "reporters": [ { "type": "csv", "path": "/tmp/c.csv" } ] },
              "rules": { "entries": [ { "name": "r", "rows": false } ], "rowReporters": [ { "type": "csv", "path": "/a" } ],
                         "summaryReporters": [ { "type": "csv", "path": "/b" } ] } }
            """)!;

        JsonObject r = SandboxRunner.Rewrite(wf, "/run/out", "zip");

        Assert.Null(r["report"]!["runtime"]);
        // Paths are built with Path.Combine, so on Windows the separator is '\'.
        var rows = new JsonObject { ["type"] = "json", ["layout"] = "ndjson", ["path"] = Path.Combine("/run/out", "rows.ndjson") };
        Assert.Equal(new JsonArray(rows).ToJsonString(), r["report"]!["reporters"]!.ToJsonString());
        Assert.Empty(r["summary"]!["reporters"]!.AsArray());
        Assert.Empty(r["categories"]!["reporters"]!.AsArray());
        Assert.Empty(r["rules"]!["summaryReporters"]!.AsArray());
        Assert.Equal(Path.Combine("/run/out", "rule-rows.ndjson"), (string)r["rules"]!["rowReporters"]![0]!["path"]!);
        Assert.True((bool)r["rules"]!["entries"]![0]!["rows"]!);
        // The input is not changed.
        Assert.NotNull(wf["report"]!["runtime"]);
    }

    /// <summary>
    /// The result JSON fbmcp-c reads (its SandboxRunResponse). FBMCPW_SANDBOX_SAMPLE=&lt;file&gt; writes it; fbmcp-c keeps a
    /// copy in tests/TestData/sandbox/result.json and checks that its DTOs read every section of it.
    /// </summary>
    [Fact]
    public void The_result_json_has_every_section()
    {
        LoadedConfig<WorkflowConfig> wf = _fx.Workflow(parse: Parse, attributes: """[ "level", "msg", "txn" ]""", extra: Rules + """
            , "categories": { "entries": [ { "name": "symptom", "attr": "msg" } ] },
              "summary": { "groupBy": [ "terminal", "day" ] }
            """);
        string zip = _fx.Zip("ATM-7_logs.zip", ("logs/app.log", Log, false));
        string dir = RunDir("ATM-7_logs.zip", File.ReadAllBytes(zip));

        SandboxResult s = SandboxRunner.Run(new SandboxRequest { Workflow = Json(wf), WorkDir = dir, InputName = "ATM-7_logs.zip" });
        string json = SandboxRunner.ToJson(s, dir);

        JsonObject r = JsonNode.Parse(json)!.AsObject();
        Assert.Equal("ok", (string)r["status"]!);
        Assert.NotEmpty(r["run"]!["files"]!.AsArray());
        Assert.NotEmpty(r["run"]!["terminals"]!.AsArray());
        Assert.NotEmpty(r["run"]!["summary"]!.AsArray());
        Assert.NotEmpty(r["run"]!["categories"]!.AsArray());
        Assert.NotEmpty(r["run"]!["rules"]!["rules"]!.AsArray());
        Assert.NotEmpty(r["lines"]!["conditions"]!.AsArray());
        Assert.NotEmpty(r["rows"]!.AsArray());
        Assert.NotEmpty(r["ruleRows"]!.AsArray());
        Assert.NotEmpty(r["events"]!.AsArray());
        Assert.DoesNotContain(dir, json, StringComparison.Ordinal);
        if (Environment.GetEnvironmentVariable("FBMCPW_SANDBOX_SAMPLE") is { Length: > 0 } sample)
        {
            File.WriteAllText(sample, JsonNode.Parse(json)!.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n");
        }
    }

    [Fact]
    public void The_folder_strategy_runs_in_memory()
    {
        var wf = JsonNode.Parse("""{ "id": "w", "extract": { "kind": "zip", "strategy": "folder" } }""")!.AsObject();
        JsonObject r = SandboxRunner.Rewrite(wf, "/run/out", "zip");
        Assert.Equal("auto", (string)r["extract"]!["strategy"]!);
        Assert.Equal("folder", (string)wf["extract"]!["strategy"]!);
    }

    [Fact]
    public void A_folder_config_runs_without_writing_files_and_says_so()
    {
        LoadedConfig<WorkflowConfig> wf = _fx.Workflow(parse: Parse, extra: Rules);
        JsonObject json = Json(wf);
        json["extract"]!["strategy"] = "folder";
        string zip = _fx.Zip("a.zip", ("logs/app.log", Log, false));
        string dir = RunDir("a.zip", File.ReadAllBytes(zip));

        SandboxResult s = SandboxRunner.Run(new SandboxRequest { Workflow = json, WorkDir = dir, InputName = "a.zip" });

        Assert.Equal("ok", s.Status);
        Assert.Contains(s.Issues, i => i.Path == "extract.strategy" && i.Severity == Fbmcp.Config.Validation.IssueSeverity.Warning);
        Assert.NotEmpty(s.Run!.Files);
        Assert.DoesNotContain(s.Run.Files, f => f.Route == FileRoute.File);
        Assert.Equal(1, s.Lines!.Matched);
    }

    [Fact]
    public void Parse_plugins_are_refused_before_anything_runs()
    {
        LoadedConfig<WorkflowConfig> wf = _fx.Workflow(parse: Parse);
        JsonObject json = Json(wf);
        json["parse"]!["plugins"] = new JsonArray("/opt/evil.dylib");
        string dir = RunDir("a.log", Encoding.UTF8.GetBytes(Log));

        SandboxResult s = SandboxRunner.Run(new SandboxRequest { Workflow = json, WorkDir = dir, InputName = "a.log" });

        Assert.Equal("invalid", s.Status);
        Assert.Null(s.Run);
        Assert.Contains(s.Issues, i => i.Path == "parse.plugins");
    }

    [Fact]
    public void The_terminal_comes_from_the_uploaded_name_or_the_supplied_machine_name()
    {
        LoadedConfig<WorkflowConfig> wf = _fx.Workflow(parse: Parse);
        JsonObject byName = Json(wf);
        byName["terminal"] = JsonNode.Parse("""{ "source": "archiveName", "pattern": "^(?<terminal>ATM-\\d+)_" }""");
        string zip = _fx.Zip("ATM-0412_logs.zip", ("logs/app.log", Log, false));
        string dir = RunDir("ATM-0412_logs.zip", File.ReadAllBytes(zip));
        SandboxResult s = SandboxRunner.Run(new SandboxRequest { Workflow = byName, WorkDir = dir, InputName = "ATM-0412_logs.zip" });
        TerminalResult t = s.Run!.Terminals.Single();
        Assert.Equal(("ATM-0412", "archiveName"), (t.Terminal, t.Source));

        JsonObject byMachine = Json(wf);
        byMachine["terminal"] = JsonNode.Parse("""{ "source": "machineName" }""");
        string dir2 = RunDir("a.zip", File.ReadAllBytes(zip));
        SandboxResult m = SandboxRunner.Run(new SandboxRequest
        {
            Workflow = byMachine, WorkDir = dir2, InputName = "a.zip", MachineName = "ATM-7",
        });
        Assert.Equal("ATM-7", m.Run!.Terminals.Single().Terminal);
        Assert.NotEqual(Environment.MachineName, m.Run.Terminals.Single().Terminal);
    }

    [Fact]
    public void A_paste_named_like_an_archive_is_that_archive()
    {
        LoadedConfig<WorkflowConfig> wf = _fx.Workflow(parse: Parse);
        JsonObject json = Json(wf);
        json["terminal"] = JsonNode.Parse("""{ "source": "archiveName", "pattern": "^(?<terminal>ATM-\\d+)_logs\\.zip$" }""");
        string dir = RunDir("ATM-0412_logs.zip", System.Text.Encoding.UTF8.GetBytes(Log));

        SandboxResult s = SandboxRunner.Run(new SandboxRequest { Workflow = json, WorkDir = dir, InputName = "ATM-0412_logs.zip" });

        Assert.True(s.Status == "ok", string.Join("; ", s.Issues.Select(i => i.Message)));
        Assert.Equal("ATM-0412", s.Run!.Terminals[0].Terminal);
        Assert.Equal("ATM-0412_logs.log", Path.GetFileName(s.Run.Files[0].Path));
        Assert.Equal(1, s.Lines!.Matched);
    }

    [Fact]
    public void An_input_name_with_folders_is_refused()
    {
        LoadedConfig<WorkflowConfig> wf = _fx.Workflow(parse: Parse);
        string dir = RunDir("a.log", Encoding.UTF8.GetBytes(Log));
        Assert.Throws<ArgumentException>(() =>
            SandboxRunner.Run(new SandboxRequest { Workflow = Json(wf), WorkDir = dir, InputName = "../a.log" }));
    }

    [Fact]
    public void Detail_is_capped_but_counters_are_not()
    {
        LoadedConfig<WorkflowConfig> wf = _fx.Workflow(parse: """{ "parser": "pattern", "settings": { "pattern": "%{ts:iso8601} [%{level}] %{thread} %{logger}: %{msg}" }, "filter": { "attribute": "level", "equals": "ERROR" } }""");
        JsonObject json = Json(wf);
        string dir = RunDir("a.log", Encoding.UTF8.GetBytes(Fixture.LogLines(300)));

        SandboxResult s = SandboxRunner.Run(new SandboxRequest { Workflow = json, WorkDir = dir, InputName = "a.log", MaxDetail = 10 });

        Assert.Equal(300, s.Lines!.Total);
        Assert.Equal(10, s.Lines.Lines.Count);
        Assert.True(s.Lines.Truncated);
        Assert.Equal(100, s.RowsTotal);
        Assert.Equal(10, s.Rows.Count);
    }

    private const string LevelParse = """{ "parser": "pattern", "settings": { "pattern": "%{ts:iso8601} [%{level}] %{thread} %{logger}: %{msg}" }, "filter": { "attribute": "level", "equals": "ERROR" } }""";

    [Fact]
    public void The_record_limit_stops_the_input_and_everything_counts_only_what_was_read()
    {
        LoadedConfig<WorkflowConfig> wf = _fx.Workflow(parse: LevelParse);
        string dir = RunDir("a.log", Encoding.UTF8.GetBytes(Fixture.LogLines(300)));

        SandboxResult s = SandboxRunner.Run(new SandboxRequest { Workflow = Json(wf), WorkDir = dir, InputName = "a.log", MaxRecords = 50 });

        Assert.True(s.Status == "ok", string.Join("; ", s.Issues.Select(i => i.Message)));
        Assert.True(s.Lines!.Limited);
        Assert.Equal(50, s.Lines.MaxRecords);
        Assert.Equal(50, s.Lines.Total);
        Assert.Equal(50, s.Lines.Lines.Count);
        Assert.Equal(s.Lines.Matched, s.RowsTotal);
        Assert.InRange(s.RowsTotal, 1, 49);
        Assert.Equal(RunStatus.Succeeded, s.Run!.Status);
    }

    [Fact]
    public void An_input_of_exactly_the_limit_is_not_limited()
    {
        LoadedConfig<WorkflowConfig> wf = _fx.Workflow(parse: LevelParse);
        string dir = RunDir("a.log", Encoding.UTF8.GetBytes(Fixture.LogLines(60)));

        SandboxResult s = SandboxRunner.Run(new SandboxRequest { Workflow = Json(wf), WorkDir = dir, InputName = "a.log", MaxRecords = 60 });

        Assert.False(s.Lines!.Limited);
        Assert.Equal(60, s.Lines.Total);
        Assert.Equal(20, s.RowsTotal);
    }

    [Fact]
    public void The_record_limit_covers_every_file_of_an_archive()
    {
        LoadedConfig<WorkflowConfig> wf = _fx.Workflow(parse: LevelParse);
        string zip = _fx.Zip("a.zip",
            ("logs/a.log", Fixture.LogLines(100), false),
            ("logs/b.log", Fixture.LogLines(100), false),
            ("logs/c.log", Fixture.LogLines(100), false));
        string dir = RunDir("a.zip", File.ReadAllBytes(zip));

        SandboxResult s = SandboxRunner.Run(new SandboxRequest { Workflow = Json(wf), WorkDir = dir, InputName = "a.zip", MaxRecords = 150 });

        Assert.True(s.Status == "ok", string.Join("; ", s.Issues.Select(i => i.Message)));
        Assert.True(s.Lines!.Limited);
        Assert.Equal(150, s.Lines.Total);
        Assert.Equal(s.Lines.Matched, s.RowsTotal);
        // The file not reached says so; stopping on purpose does not make the run "partially succeeded".
        Assert.Equal(RunStatus.Succeeded, s.Run!.Status);
        Assert.Contains(s.Run.Files, f => f.ParseStatus == "NotRead");
        Assert.DoesNotContain(s.Run.Files, f => f.ParseStatus == "Cancelled");
    }

    [Fact]
    public void The_default_record_limit_is_50000()
    {
        Assert.Equal(50_000, new SandboxRequest { Workflow = [], WorkDir = "x", InputName = "x" }.MaxRecords);
    }

    /// <summary>A private input folder with one file, for the input checks that do not run a workflow.</summary>
    private string InputDir(string name, byte[] content)
    {
        string dir = Path.Combine(_fx.Root, "input-" + Guid.NewGuid().ToString("N"), "input");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, name), content);
        return dir;
    }

    private static JsonObject OfKind(string kind) =>
        JsonNode.Parse($$"""{ "id": "w", "extract": { "kind": "{{kind}}" } }""")!.AsObject();

    [Theory]
    // Whatever the workflow reads, the upload decides how the sandbox reads it.
    [InlineData("zip", "file")]
    [InlineData("cab", "file")]
    [InlineData("cabWithCab", "file")]
    [InlineData("xlsx", "file")]
    [InlineData("file", "file")]
    public void A_plain_file_runs_against_a_workflow_of_any_kind(string kind, string expected)
    {
        string dir = InputDir("a.log", Encoding.UTF8.GetBytes(Log));
        var issues = new List<ConfigIssue>();

        SandboxRunner.PreparedInput prepared = SandboxRunner.PrepareInput(OfKind(kind), dir, "a.log", issues)!;

        Assert.Empty(issues);
        if (kind is "file" or "xlsx")
        {
            Assert.Equal(expected, prepared.Kind);
            Assert.Equal(Path.Combine(dir, "a.log"), prepared.Path);
        }
        else
        {
            // A workflow that reads archives still sees an archive, so its folder and name patterns apply.
            Assert.Equal("zip", prepared.Kind);
            Assert.EndsWith(Path.Combine("wrapped", "a.log.zip"), prepared.Path, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("file")]
    [InlineData("cab")]
    [InlineData("zip")]
    public void A_zip_runs_against_a_workflow_of_any_kind(string kind)
    {
        string zip = _fx.Zip("a.zip", ("logs/app.log", Log, false));
        string dir = InputDir("a.zip", File.ReadAllBytes(zip));
        var issues = new List<ConfigIssue>();

        SandboxRunner.PreparedInput prepared = SandboxRunner.PrepareInput(OfKind(kind), dir, "a.zip", issues)!;

        Assert.Empty(issues);
        Assert.Equal("zip", prepared.Kind);
        Assert.Equal(Path.Combine(dir, "a.zip"), prepared.Path);
    }

    [Fact]
    public void A_cab_a_nested_zip_and_a_workbook_are_recognised_by_their_bytes()
    {
        var issues = new List<ConfigIssue>();

        // A cab: a workflow that reads nested cabs keeps its nesting, any other reads one cab.
        string cabDir = InputDir("a.cab", [.. "MSCF"u8, 0, 0, 0, 0]);
        Assert.Equal("cab", SandboxRunner.PrepareInput(OfKind("zip"), cabDir, "a.cab", issues)!.Kind);
        Assert.Equal("cabWithCab", SandboxRunner.PrepareInput(OfKind("cabWithCab"), cabDir, "a.cab", issues)!.Kind);
        Assert.Equal("cabWithZip", SandboxRunner.PrepareInput(OfKind("cabWithZip"), cabDir, "a.cab", issues)!.Kind);

        // A zip that holds cabs is a nested archive, even for a workflow of plain kind zip.
        string nested = _fx.ZipBytes("n.zip", ("T1_LOGS.cab", [.. "MSCF"u8, 0, 0, 0, 0], true));
        string nestedDir = InputDir("n.zip", File.ReadAllBytes(nested));
        Assert.Equal("zipWithCab", SandboxRunner.PrepareInput(OfKind("zip"), nestedDir, "n.zip", issues)!.Kind);

        // A workbook is a zip with the workbook part in it.
        string book = _fx.Zip("b.xlsx", ("[Content_Types].xml", "<Types/>", false), ("xl/workbook.xml", "<workbook/>", false));
        string bookDir = InputDir("b.xlsx", File.ReadAllBytes(book));
        Assert.Equal("xlsx", SandboxRunner.PrepareInput(OfKind("zip"), bookDir, "b.xlsx", issues)!.Kind);

        Assert.Empty(issues);
    }

    [Fact]
    public void A_gzipped_input_is_unpacked_first_and_then_read_as_what_it_holds()
    {
        string zip = _fx.Zip("a.zip", ("logs/app.log", Log, false));
        var issues = new List<ConfigIssue>();

        // A gzipped log is the log.
        string logDir = InputDir("app.log.gz", Gz(Encoding.UTF8.GetBytes(Log)));
        SandboxRunner.PreparedInput log = SandboxRunner.PrepareInput(OfKind("file"), logDir, "app.log.gz", issues)!;
        Assert.Equal("file", log.Kind);
        Assert.Equal(Log, File.ReadAllText(log.Path));
        Assert.EndsWith(Path.Combine("unpacked", "app.log"), log.Path, StringComparison.Ordinal);

        // A gzipped archive is the archive.
        string zipDir = InputDir("a.zip.gz", Gz(File.ReadAllBytes(zip)));
        Assert.Equal("zip", SandboxRunner.PrepareInput(OfKind("zip"), zipDir, "a.zip.gz", issues)!.Kind);
        Assert.Empty(issues);


        // Bytes that only start like a gzip still run, as the file they are, with a warning.
        string badDir = InputDir("bad.gz", [0x1F, 0x8B, 0x08, 0x00, 1, 2, 3]);
        SandboxRunner.PreparedInput bad = SandboxRunner.PrepareInput(OfKind("file"), badDir, "bad.gz", issues)!;
        Assert.Equal(Path.Combine(badDir, "bad.gz"), bad.Path);
        Assert.Contains(issues, i => i.Message.Contains("gzip", StringComparison.Ordinal));
    }

    [Fact]
    public void An_upload_that_is_not_the_configured_kind_runs_and_says_so()
    {
        // The workflow reads cab archives; the upload is a plain log. It runs, with a warning naming both.
        LoadedConfig<WorkflowConfig> wf = _fx.Workflow(parse: Parse, attributes: """[ "level", "msg" ]""");
        JsonObject json = Json(wf);
        json["extract"]!["kind"] = "cabWithCab";
        string dir = RunDir("paste.log", Encoding.UTF8.GetBytes(Log));

        SandboxResult s = SandboxRunner.Run(new SandboxRequest { Workflow = json, WorkDir = dir, InputName = "paste.log" });

        Assert.True(s.Status == "ok", string.Join("; ", s.Issues.Select(i => i.Message)));
        Assert.Equal(1, s.Lines!.Matched);
        Assert.Contains(s.Issues, i => i.Path == "extract.kind"
            && i.Severity == Fbmcp.Config.Validation.IssueSeverity.Warning
            && i.Message.Contains("cabWithCab", StringComparison.Ordinal));
        // The config the user wrote is untouched.
        Assert.Equal("cabWithCab", (string)json["extract"]!["kind"]!);
    }

    private static byte[] Gz(byte[] content)
    {
        using var mem = new MemoryStream();
        using (var gz = new System.IO.Compression.GZipStream(mem, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
        {
            gz.Write(content);
        }
        return mem.ToArray();
    }

    // The explain session is sandbox-only: nothing outside Fbmcp.Pipeline can ask for it.
    [Fact]
    public void Only_the_sandbox_can_turn_explain_on()
    {
        PropertyInfo hooks = typeof(RunRequest).GetProperty("Sandbox", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.NotNull(hooks);
        Assert.False(hooks.GetMethod!.IsPublic);
        Assert.Null(typeof(RunRequest).GetProperty("Sandbox", BindingFlags.Instance | BindingFlags.Public));
        Assert.False(typeof(SandboxHooks).IsPublic);
        // No config field asks for it.
        Assert.DoesNotContain(typeof(ParseOptionsConfig).GetProperties(), p => p.Name.Contains("Explain", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(typeof(ParseConfig).GetProperties(), p => p.Name.Contains("Explain", StringComparison.OrdinalIgnoreCase));
    }
}
