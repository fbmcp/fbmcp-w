// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text;
using Fbmcp.Audit;
using Fbmcp.Config.Model;

namespace Fbmcp.Pipeline.Tests;

/// <summary>Cycles: every workflow on the archives, then the backup (docs/features/cycles-and-backups.md).</summary>
public sealed class CycleTests : IDisposable
{
    private readonly Fixture _fx = new();

    public void Dispose() => _fx.Dispose();

    private string Backup => Path.Combine(_fx.Root, "backup");

    private CycleWorkflow Errors() => new(_fx.Workflow(
        id: "errors",
        parse: $$"""{ "parser": "pattern", "settings": { "pattern": "{{Fixture.Pattern}}" }, "filter": { "attribute": "level", "equals": "ERROR" } }""",
        attributes: """[ "level" ]""",
        reporters: """[ { "type": "csv", "path": "out/errors.csv" } ]""",
        extra: """, "terminal": { "source": "archiveName", "pattern": "^T(\\d+)_" }"""), 1);

    private CycleWorkflow Warnings() => new(_fx.Workflow(
        id: "warnings",
        parse: $$"""{ "parser": "pattern", "settings": { "pattern": "{{Fixture.Pattern}}" }, "filter": { "attribute": "level", "equals": "WARN" } }""",
        attributes: """[ "level" ]""",
        reporters: """[ { "type": "csv", "path": "out/warnings.csv" } ]""",
        extra: """, "terminal": { "source": "archiveName", "pattern": "^T(\\d+)_" }"""), 3);

    private CycleRequest Request(IReadOnlyList<string> archives, BackupMode mode = BackupMode.Copy, IRunObserver? observer = null,
        params CycleWorkflow[] workflows) => new()
        {
            InstanceId = "lab-01",
            BackupDir = Backup,
            BackupMode = mode,
            Workflows = workflows,
            Archives = archives,
            WorkDir = _fx.WorkDir,
            Observer = observer,
        };

    private string Csv(string name) => Path.Combine(_fx.Root, "workflows", "out", name);

    private string DayFolder(CycleResult c, bool failed = false) =>
        Path.Combine(Backup, failed ? "failed" : "", c.StartedAt.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), c.CycleId);

    [Fact]
    public void Two_workflows_with_different_filters_analyze_the_same_archives()
    {
        string a = _fx.Zip("T1_a.zip", ("logs/app.log", Fixture.LogLines(30), false)); // 10 ERROR, 4 WARN
        string b = _fx.Zip("T2_b.zip", ("logs/app.log", Fixture.LogLines(15), false)); // 5 ERROR, 2 WARN

        CycleResult c = CycleRunner.Run(Request([a, b], workflows: [Errors(), Warnings()]));

        Assert.True(c.Status == RunStatus.Succeeded, c.Error + string.Join("; ", c.Runs.Select(r => r.Error)));
        Assert.Equal(["errors", "warnings"], c.Runs.Select(r => r.WorkflowId));
        Assert.Equal([15L, 6L], c.Runs.Select(r => r.RowsOut));

        var errors = _fx.CsvTable(Csv("errors.csv"));
        var warnings = _fx.CsvTable(Csv("warnings.csv"));
        Assert.All(errors, row => Assert.Equal("ERROR", row["level"]));
        Assert.All(warnings, row => Assert.Equal("WARN", row["level"]));
        Assert.All(errors.Concat(warnings), row =>
        {
            Assert.Equal(c.CycleId, row["cycle_id"]);
            Assert.Equal("lab-01", row["instance"]);
            Assert.Equal(Backup, row["backup_dir"]);
        });
        Assert.Equal(["1", "2"], errors.Select(r => r["terminal"]).Distinct().Order());
        Assert.NotEqual(errors[0]["run_id"], warnings[0]["run_id"]);
        Assert.Equal("1", errors[0]["workflow_revision"]);
        Assert.Equal("3", warnings[0]["workflow_revision"]);

        // Copy mode: both archives are in the day's cycle folder, and still in the input folder.
        Assert.All(c.Backups, bk => Assert.Equal("copied", bk.Status));
        Assert.True(File.Exists(Path.Combine(DayFolder(c), "T1_a.zip")));
        Assert.True(File.Exists(Path.Combine(DayFolder(c), "T2_b.zip")));
        Assert.True(File.Exists(a));
        Assert.Equal(InputGuard.Sha256(a), InputGuard.Sha256(Path.Combine(DayFolder(c), "T1_a.zip")));
        Assert.True(File.Exists(Path.Combine(c.CycleDirectory, CycleRunner.CycleFileName)));
    }

    [Fact]
    public void Move_mode_removes_the_originals_after_the_checked_copy()
    {
        string a = _fx.Zip("T1_a.zip", ("logs/app.log", Fixture.LogLines(3), false));
        string sha = InputGuard.Sha256(a);

        CycleResult c = CycleRunner.Run(Request([a], BackupMode.Move, workflows: [Errors()]));

        Assert.Equal("moved", c.Backups[0].Status);
        Assert.False(File.Exists(a));
        Assert.Equal(sha, InputGuard.Sha256(c.Backups[0].Destination!));
        Assert.Equal(sha, c.Backups[0].Sha256);
    }

    [Fact]
    public void Archives_that_failed_in_a_workflow_go_to_the_failed_folder()
    {
        string good = _fx.Zip("T1_good.zip", ("logs/app.log", Fixture.LogLines(3), false));
        string noTerminal = _fx.Zip("other.zip", ("logs/app.log", Fixture.LogLines(3), false));
        string broken = _fx.Input("T3_broken.zip");
        File.WriteAllText(broken, "not a zip");

        CycleResult c = CycleRunner.Run(Request([good, noTerminal, broken], BackupMode.Move, workflows: [Errors()]));

        Assert.Equal(RunStatus.PartiallySucceeded, c.Status);
        Assert.False(c.Backups.Single(b => b.Archive == good).AnalysisFailed);
        Assert.True(c.Backups.Single(b => b.Archive == noTerminal).AnalysisFailed);
        Assert.True(c.Backups.Single(b => b.Archive == broken).AnalysisFailed);
        Assert.True(File.Exists(Path.Combine(DayFolder(c), "T1_good.zip")));
        Assert.True(File.Exists(Path.Combine(DayFolder(c, failed: true), "other.zip")));
        Assert.True(File.Exists(Path.Combine(DayFolder(c, failed: true), "T3_broken.zip")));
    }

    private CycleWorkflow Sheet(string id, string sheet) => new(_fx.Workflow(
        id: id,
        extract: $$"""{ "kind": "xlsx", "sheets": [ "{{sheet}}" ] }""",
        parse: """{ "parser": "csv" }""",
        attributes: """[ "Name" ]""",
        reporters: """[ { "type": "null" } ]"""), 1);

    // A snapshot workflow must never run on inputs it cannot read: an empty run would replace its data with nothing.
    [Fact]
    public void Each_workflow_gets_only_the_inputs_it_reads_and_one_with_none_is_skipped()
    {
        string zip = _fx.Zip("T1_a.zip", ("logs/app.log", Fixture.LogLines(3), false));
        string book = InputKindTests.Workbook(Path.Combine(_fx.Root, "students.xlsx"), sheets: ("Students", "<row r=\"1\"/>"));
        var seen = new List<(string Workflow, IReadOnlyList<string> Inputs)>();
        var observer = new CollectingObserver();

        CycleResult c = CycleRunner.Run(
            Request([zip, book], observer: observer, workflows: [Errors(), Sheet("students", "Students"), Sheet("grades", "Grades")]),
            r =>
            {
                seen.Add((r.Workflow.Config!.Id, r.Archives));
                return new RunResult { RunId = RunIds.New(), WorkflowId = r.Workflow.Config.Id, Status = RunStatus.Succeeded };
            });

        Assert.Equal(["errors", "students"], seen.Select(s => s.Workflow));
        Assert.Equal([Path.GetFullPath(zip)], seen[0].Inputs);
        Assert.Equal([Path.GetFullPath(book)], seen[1].Inputs);
        RunEvent skipped = Assert.Single(observer.Events, e => e.Type == CycleEventTypes.WorkflowSkipped);
        Assert.Equal("grades", skipped.Data["workflowId"]!.GetValue<string>());
        Assert.Equal(2, c.Backups.Count(b => b.Destination is not null));
    }

    [Fact]
    public void An_archive_that_changed_after_the_analysis_is_not_backed_up()
    {
        string a = _fx.Zip("T1_a.zip", ("logs/app.log", Fixture.LogLines(3), false));
        var trail = new AuditTrail(Path.Combine(_fx.Root, "audit"), Encoding.UTF8.GetBytes(new string('k', 32)), "tester", "host");
        using var observer = new AuditObserver(trail);

        CycleResult c = CycleRunner.Run(Request([a], BackupMode.Move, observer, Errors()), r =>
        {
            RunResult result = WorkflowRunner.Run(r);
            File.AppendAllText(a, "changed"); // Written to while the cycle runs.
            return result;
        });

        Assert.Equal(RunStatus.PartiallySucceeded, c.Status);
        Assert.Null(c.Backups[0].Destination);
        Assert.Contains("changed after it was analyzed", c.Backups[0].Error, StringComparison.Ordinal);
        Assert.True(File.Exists(a));
        Assert.Empty(Directory.EnumerateFiles(Backup, "*", SearchOption.AllDirectories));

        var types = File.ReadLines(Directory.EnumerateFiles(Path.Combine(_fx.Root, "audit"), "*.ndjson").Single())
            .Select(l => System.Text.Json.JsonDocument.Parse(l).RootElement.GetProperty("type").GetString()).ToList();
        Assert.Equal("cycle.started", types[0]);
        Assert.Contains("terminal.resolved", types);
        Assert.Contains(CycleEventTypes.ArchiveBackupFailed, types);
        Assert.Equal("cycle.finished", types[^1]);
        Assert.True(AuditVerifier.Verify(Path.Combine(_fx.Root, "audit"), Encoding.UTF8.GetBytes(new string('k', 32))).Ok);
    }

    [Fact]
    public void A_cancelled_cycle_backs_nothing_up()
    {
        string a = _fx.Zip("T1_a.zip", ("logs/app.log", Fixture.LogLines(3), false));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        CycleResult c = CycleRunner.Run(Request([a], BackupMode.Move, workflows: [Errors()]), cancellationToken: cts.Token);

        Assert.Equal(RunStatus.Cancelled, c.Status);
        Assert.Empty(c.Backups);
        Assert.True(File.Exists(a));
    }

    [Fact]
    public void The_same_name_twice_in_one_cycle_gets_a_suffix()
    {
        string a = _fx.Zip("T1_a.zip", ("logs/app.log", Fixture.LogLines(3), false));
        string other = Path.Combine(_fx.Root, "other");
        Directory.CreateDirectory(other);
        string b = Path.Combine(other, "T1_a.zip");
        File.Copy(a, b);

        CycleResult c = CycleRunner.Run(Request([a, b], workflows: [Errors()]));

        Assert.Equal(["T1_a (2).zip", "T1_a.zip"], c.Backups.Select(x => Path.GetFileName(x.Destination!)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_input_scan_takes_settled_matching_archives_not_backed_up_before()
    {
        string input = Path.Combine(_fx.Root, "inbox");
        Directory.CreateDirectory(input);
        string cab = Path.Combine(input, "T1_a.ZIP");
        File.Copy(_fx.Zip("T1_a.zip", ("logs/app.log", Fixture.LogLines(3), false)), cab);
        File.WriteAllText(Path.Combine(input, "notes.txt"), "x");
        File.WriteAllText(Path.Combine(input, "fresh.zip"), "x");
        File.SetLastWriteTimeUtc(cab, DateTime.UtcNow.AddMinutes(-5));
        var cycle = new CycleConfig { Patterns = ["*.zip"], SettleSec = 60 };

        Assert.Equal([cab], CycleRunner.Scan(input, cycle, _fx.WorkDir));

        CycleResult c = CycleRunner.Run(Request([cab], workflows: [Errors()]) with { FromInputDir = true });
        Assert.Equal("copied", c.Backups[0].Status);

        // Copy mode keeps the file, but it is remembered and not taken again.
        Assert.True(File.Exists(cab));
        Assert.Empty(CycleRunner.Scan(input, cycle, _fx.WorkDir));

        // A changed file is new work.
        File.AppendAllText(cab, " ");
        File.SetLastWriteTimeUtc(cab, DateTime.UtcNow.AddMinutes(-4));
        Assert.Equal([cab], CycleRunner.Scan(input, cycle, _fx.WorkDir));
    }

    private CycleWorkflow Plain(string id, string match) => new(_fx.Workflow(
        id: id,
        extract: $$"""{ "kind": "file", "match": {{match}} }""",
        parse: """{ "parser": "lines" }""",
        attributes: "[]",
        reporters: """[ { "type": "null" } ]"""), 1);

    [Fact]
    public void Files_are_told_apart_by_their_first_bytes()
    {
        string Write(string name, byte[] bytes)
        {
            string p = Path.Combine(_fx.Root, name);
            File.WriteAllBytes(p, bytes);
            return p;
        }
        Assert.Equal(InputType.Cab, InputFiles.Classify(Write("logs.bin", [.. "MSCF"u8, 0, 0])));
        Assert.Equal(InputType.Zip, InputFiles.Classify(Write("logs.zip", [.. "PK"u8, 3, 4])));
        Assert.Equal(InputType.Workbook, InputFiles.Classify(Write("grades.xlsx", [.. "PK"u8, 3, 4])));
        Assert.Equal(InputType.Plain, InputFiles.Classify(Write("grades.csv", "id,grade\n"u8.ToArray())));
        Assert.Equal(InputType.Plain, InputFiles.Classify(Write("empty.log", [])));
        Assert.Equal(InputType.Executable, InputFiles.Classify(Write("tool.dat", [.. "MZ"u8, 0x90, 0])));
        Assert.Equal(InputType.Executable, InputFiles.Classify(Write("run.txt", "#!/bin/sh\n"u8.ToArray())));
        Assert.Equal(InputType.Executable, InputFiles.Classify(Write("lib", [0x7f, .. "ELF"u8])));
        Assert.Equal(InputType.Executable, InputFiles.Classify(Write("setup.exe", "text"u8.ToArray())));
        Assert.Equal(InputType.Junk, InputFiles.Classify(Write("~$grades.xlsx", [.. "PK"u8])));
        Assert.Equal(InputType.Junk, InputFiles.Classify(Write(".DS_Store", [1])));
        Assert.Equal(InputType.Junk, InputFiles.Classify(Write("grades.csv.partial", [1])));
    }

    [Fact]
    public void The_input_folder_takes_any_file_but_programs_and_leftovers()
    {
        string input = Path.Combine(_fx.Root, "inbox");
        Directory.CreateDirectory(input);
        string[] names = ["a.csv", "b.log", "c.exe", "~$d.xlsx", "e.tmp"];
        foreach (string n in names)
        {
            File.WriteAllText(Path.Combine(input, n), "x");
            File.SetLastWriteTimeUtc(Path.Combine(input, n), DateTime.UtcNow.AddMinutes(-5));
        }

        IReadOnlyList<string> found = CycleRunner.Scan(input, new CycleConfig { SettleSec = 60 }, _fx.WorkDir);

        Assert.Equal([Path.Combine(input, "a.csv"), Path.Combine(input, "b.log")], found);
    }

    // Two file workflows in one folder must never read each other's files: a snapshot would be replaced by the wrong rows.
    [Fact]
    public void Plain_files_go_to_the_file_workflows_whose_match_takes_them()
    {
        string zip = _fx.Zip("T1_a.zip", ("logs/app.log", Fixture.LogLines(3), false));
        string csv = Path.Combine(_fx.Root, "grades.csv");
        string log = Path.Combine(_fx.Root, "app.log");
        File.WriteAllText(csv, "id,grade\n");
        File.WriteAllText(log, "hello\n");
        var seen = new Dictionary<string, IReadOnlyList<string>>();

        CycleRunner.Run(
            Request([zip, csv, log], workflows: [Errors(), Plain("csvs", """{ "globs": [ "*.csv" ] }"""), Plain("logs", """{ "extensions": [ ".log" ] }""")]),
            r =>
            {
                seen[r.Workflow.Config!.Id] = r.Archives;
                return new RunResult { RunId = RunIds.New(), WorkflowId = r.Workflow.Config.Id, Status = RunStatus.Succeeded };
            });

        Assert.Equal([Path.GetFullPath(zip)], seen["errors"]);
        Assert.Equal([Path.GetFullPath(csv)], seen["csvs"]);
        Assert.Equal([Path.GetFullPath(log)], seen["logs"]);
    }
}
