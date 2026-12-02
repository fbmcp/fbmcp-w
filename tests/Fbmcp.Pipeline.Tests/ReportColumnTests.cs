// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Config.Native;
using Fbmcp.Config.Store;

namespace Fbmcp.Pipeline.Tests;

/// <summary>The standard columns, the summary, and shared outputs (docs/plan.md, 10.3-10.5).</summary>
public sealed class ReportColumnTests : IDisposable
{
    private const string Terminal = """, "terminal": { "source": "archiveName", "pattern": "^T(\\d+)_" }""";

    private readonly Fixture _fx = new();

    public void Dispose()
    {
        OutputLocks.Timeout = TimeSpan.FromHours(1);
        _fx.Dispose();
    }

    private RunResult Run(Config.Loading.LoadedConfig<Config.Model.WorkflowConfig> wf, IReadOnlyList<string> archives) =>
        WorkflowRunner.Run(new RunRequest
        {
            Workflow = wf,
            Archives = archives,
            WorkDir = _fx.WorkDir,
            Revision = 7,
            InstanceId = "lab-01",
            CycleId = "CYCLE1",
            BackupDir = "/backups/lab-01",
        });

    [Fact]
    public void Every_row_starts_with_the_standard_columns()
    {
        string zip = _fx.Zip("T12_a.zip", ("logs/app.log", Fixture.LogLines(3), false));
        var wf = _fx.Workflow(fields: """[ { "name": "file", "path": "$.attrs.msg" }, { "name": "level", "path": "$.attrs.level" } ]""", extra: Terminal);

        RunResult r = Run(wf, [zip]);

        Assert.True(r.Status == RunStatus.Succeeded, r.Error);
        string header = File.ReadLines(_fx.Csv).First();
        Assert.Equal(string.Join(',', ReportColumns.Standard.Select(c => c.Name)) + ",level", header);

        Dictionary<string, string> row = _fx.CsvTable()[0];
        Assert.Equal("lab-01", row["instance"]);
        Assert.Equal("CYCLE1", row["cycle_id"]);
        Assert.Equal("/backups/lab-01", row["backup_dir"]);
        Assert.Equal("wf", row["workflow"]);
        Assert.Equal("7", row["workflow_revision"]);
        Assert.Equal(wf.Hash, row["config_hash"]);
        Assert.Equal(r.RunId, row["run_id"]);
        Assert.Equal("12", row["terminal"]);
        Assert.Equal(zip, row["archive"]);
        Assert.Equal("logs/app.log", row["file"]); // The standard column wins over the workflow's own "file".
        Assert.Equal("1", row["line"]);
        Assert.StartsWith("2026-11-29T10:00:00Z [ERROR]", row["raw"], StringComparison.Ordinal);

        Assert.Equal("lab-01", r.InstanceId);
        Assert.Equal("CYCLE1", r.CycleId);
        Assert.Equal("/backups/lab-01", r.BackupDir);
    }

    [Fact]
    public void Date_time_and_ts_are_reported_only_when_configured()
    {
        string zip = _fx.Zip("a.zip", ("logs/app.log", Fixture.LogLines(1), false));
        var plain = _fx.Workflow(fields: """[ { "name": "level", "path": "$.attrs.level" } ]""");
        Run(plain, [zip]);
        Dictionary<string, string> row = _fx.CsvTable()[0];
        Assert.False(row.ContainsKey("ts"));
        Assert.False(row.ContainsKey("date"));
        Assert.False(row.ContainsKey("time"));

        File.Delete(_fx.Csv);
        var timed = _fx.Workflow(fields: """[ { "name": "date" }, { "name": "time" }, { "name": "ts", "type": "timestamp", "format": "epoch_ns" } ]""");
        Run(timed, [zip]);
        row = _fx.CsvTable()[0];
        Assert.Equal("2026-11-29", row["date"]);
        Assert.Equal("10:00:00.000", row["time"]);
        Assert.StartsWith("2026-11-29", row["ts"], StringComparison.Ordinal);
    }

    [Fact]
    public void The_summary_counts_matches_per_terminal_and_day_and_lists_terminals_without_matches()
    {
        string a = _fx.Zip("T1_a.zip", ("logs/app.log", Fixture.LogLines(30), false)); // 10 ERROR
        string b = _fx.Zip("T2_b.zip", ("logs/app.log", Fixture.LogLines(30), false)); // 10 ERROR
        string c = _fx.Zip("T3_c.zip", ("logs/app.log", "2026-11-29T10:00:00Z [INFO] t0 app: fine\n", false));
        var wf = _fx.Workflow(
            parse: $$"""{ "parser": "pattern", "settings": { "pattern": "{{Fixture.Pattern}}" }, "filter": { "attribute": "level", "equals": "ERROR" } }""",
            fields: """[ { "name": "level", "path": "$.attrs.level" } ]""",
            extra: Terminal + """, "summary": { "reporters": [ { "type": "csv", "path": "out/summary.csv" } ] }""");

        RunResult r = Run(wf, [a, b, c]);

        Assert.True(r.Status == RunStatus.Succeeded, r.Error);
        Assert.Equal(20UL, r.Report!.RowsOut);
        // The default groupBy is terminal and day; a terminal without matches has an empty day.
        Assert.Equal(["1/2026-11-29:10", "2/2026-11-29:10", "3/:0"],
            r.Summary.Select(s => $"{s.Group["terminal"]}/{s.Group["day"]}:{s.Matched}"));
        Assert.Null(r.Summary.Single(s => s.Group["terminal"] == "3").FirstTs);
        Assert.Equal(new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds() * 1_000_000, r.Summary[0].FirstTs);
        Assert.Equal(new DateTimeOffset(2026, 11, 29, 10, 0, 27, TimeSpan.Zero).ToUnixTimeMilliseconds() * 1_000_000, r.Summary[0].LastTs);

        var summary = _fx.CsvTable(Path.Combine(_fx.Root, "workflows", "out", "summary.csv"));
        Assert.Equal(3, summary.Count);
        Assert.Equal(3UL, r.SummaryReport!.RowsOut);
        Dictionary<string, string> t1 = summary.Single(s => s["terminal"] == "1");
        Assert.Equal("10", t1["matched"]);
        Assert.Equal("lab-01", t1["instance"]);
        Assert.Equal(r.RunId, t1["run_id"]);
        Assert.Equal("wf", t1["workflow"]);
        Assert.StartsWith("2026-11-29", t1["first_ts"], StringComparison.Ordinal);
        Assert.Equal("0", summary.Single(s => s["terminal"] == "3")["matched"]);
        Assert.Equal(
            ["instance", "cycle_id", "backup_dir", "workflow", "workflow_revision", "config_hash", "run_id", "terminal", "day", "matched", "first_ts", "last_ts"],
            File.ReadLines(Path.Combine(_fx.Root, "workflows", "out", "summary.csv")).First().Split(','));
    }

    [Fact]
    public void The_summary_can_group_by_attributes_and_day()
    {
        string zip = _fx.Zip("a.zip", ("logs/app.log", Fixture.LogLines(30), false));
        var wf = _fx.Workflow(fields: """[ { "name": "level", "path": "$.attrs.level" } ]""",
            extra: """, "summary": { "groupBy": [ "attrs.level", "day" ] }""");

        RunResult r = Run(wf, [zip]);

        Assert.Null(r.SummaryReport); // No summary reporters: the summary is only in the result.
        Assert.Equal(["ERROR/2026-11-29:10", "INFO/2026-11-29:16", "WARN/2026-11-29:4"],
            r.Summary.Select(s => $"{s.Group["level"]}/{s.Group["day"]}:{s.Matched}"));
    }

    [Fact]
    public void Grouping_by_day_drops_the_empty_row_of_a_terminal_with_matches()
    {
        string a = _fx.Zip("T1_a.zip", ("logs/app.log",
            "2026-11-29T23:59:59Z [ERROR] t0 app: one\n2026-11-30T00:00:01Z [ERROR] t0 app: two\n2026-11-30T00:00:02Z [ERROR] t0 app: three\n", false));
        string b = _fx.Zip("T2_b.zip", ("logs/app.log", "2026-11-29T10:00:00Z [INFO] t0 app: fine\n", false));
        var wf = _fx.Workflow(
            parse: $$"""{ "parser": "pattern", "settings": { "pattern": "{{Fixture.Pattern}}" }, "filter": { "attribute": "level", "equals": "ERROR" } }""",
            fields: """[ { "name": "level", "path": "$.attrs.level" } ]""",
            extra: Terminal);

        RunResult r = Run(wf, [a, b]);

        Assert.True(r.Status == RunStatus.Succeeded, r.Error);
        Assert.Equal(["1/2026-11-29:1", "1/2026-11-30:2", "2/:0"],
            r.Summary.Select(s => $"{s.Group["terminal"]}/{s.Group["day"]}:{s.Matched}"));
    }

    [Fact]
    public void Grouping_by_file_and_day_lists_files_without_matches()
    {
        string zip = _fx.Zip("a.zip",
            ("logs/a.log", Fixture.LogLines(3), false),
            ("logs/b.log", "2026-11-29T10:00:00Z [INFO] t0 app: fine\n", false));
        var wf = _fx.Workflow(
            parse: $$"""{ "parser": "pattern", "settings": { "pattern": "{{Fixture.Pattern}}" }, "filter": { "attribute": "level", "equals": "ERROR" } }""",
            fields: """[ { "name": "level", "path": "$.attrs.level" } ]""",
            extra: """, "summary": { "groupBy": [ "file", "day" ] }""");

        RunResult r = Run(wf, [zip]);

        Assert.Equal(["logs/a.log/2026-11-29:1", "logs/b.log/:0"],
            r.Summary.Select(s => $"{s.Group["file"]}/{s.Group["day"]}:{s.Matched}"));
    }

    [Fact]
    public void Grouping_by_file_lists_files_without_matches()
    {
        string zip = _fx.Zip("a.zip",
            ("logs/a.log", Fixture.LogLines(3), false),
            ("logs/b.log", "2026-11-29T10:00:00Z [INFO] t0 app: fine\n", false));
        var wf = _fx.Workflow(
            parse: $$"""{ "parser": "pattern", "settings": { "pattern": "{{Fixture.Pattern}}" }, "filter": { "attribute": "level", "equals": "ERROR" } }""",
            fields: """[ { "name": "level", "path": "$.attrs.level" } ]""",
            extra: """, "summary": { "groupBy": [ "archive", "file" ] }""");

        RunResult r = Run(wf, [zip]);

        Assert.Equal(["logs/a.log:1", "logs/b.log:0"], r.Summary.Select(s => $"{s.Group["file"]}:{s.Matched}"));
    }

    [Fact]
    public void The_summary_is_in_run_json()
    {
        string zip = _fx.Zip("T5_a.zip", ("logs/app.log", Fixture.LogLines(3), false));
        RunResult r = Run(_fx.Workflow(fields: """[ { "name": "level", "path": "$.attrs.level" } ]""", extra: Terminal), [zip]);

        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(r.RunDirectory, WorkflowRunner.RunFileName)));
        var result = doc.RootElement.GetProperty("result");
        Assert.Equal(3, result.GetProperty("summary")[0].GetProperty("matched").GetInt32());
        Assert.Equal("5", result.GetProperty("summary")[0].GetProperty("group").GetProperty("terminal").GetString());
        Assert.Equal("5", result.GetProperty("terminals")[0].GetProperty("terminal").GetString());
        Assert.Equal("lab-01", result.GetProperty("instanceId").GetString());
    }

    [Fact]
    public void A_run_waits_for_another_writer_of_the_same_output()
    {
        string zip = _fx.Zip("a.zip", ("logs/app.log", Fixture.LogLines(3), false));
        var wf = _fx.Workflow(fields: """[ { "name": "level", "path": "$.attrs.level" } ]""");
        Directory.CreateDirectory(Path.GetDirectoryName(_fx.Csv)!);
        OutputLocks.Timeout = TimeSpan.FromMilliseconds(200);

        using (FileLock.Acquire(_fx.Csv + ".lock", TimeSpan.FromSeconds(5)))
        {
            RunResult blocked = Run(wf, [zip]);
            Assert.Equal(RunStatus.Failed, blocked.Status);
            Assert.Contains(".lock", blocked.Error, StringComparison.Ordinal);
        }

        Assert.Equal(RunStatus.Succeeded, Run(wf, [zip]).Status);
    }

    [Fact]
    public void Standard_columns_come_first_and_replace_fields_of_the_same_name()
    {
        var fields = (System.Text.Json.Nodes.JsonArray)System.Text.Json.Nodes.JsonNode.Parse(
            """[ { "name": "level" }, { "name": "raw", "path": "$.attrs.x" } ]""")!;

        var result = ReportColumns.WithStandard(fields);

        Assert.Equal([.. ReportColumns.Standard.Select(c => c.Name), "level"], result.Select(f => f!["name"]!.GetValue<string>()));
        Assert.Equal("$.raw", result.Single(f => f!["name"]!.GetValue<string>() == "raw")!["path"]!.GetValue<string>());
    }
}
