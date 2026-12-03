// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Config.Native;

namespace Fbmcp.Pipeline.Tests;

/// <summary>The standard columns of every reported row (docs/features/bridge.md).</summary>
public sealed class ReportedRowTests : IDisposable
{
    private readonly Fixture _fx = new();

    public void Dispose() => _fx.Dispose();

    [Fact]
    public void Every_reported_row_carries_its_details()
    {
        string zip = _fx.Zip("a.zip", ("logs/app.log", Fixture.LogLines(3), false));
        var wf = _fx.Workflow(attributes: """[ "level" ]""");

        RunResult r = WorkflowRunner.Run(new RunRequest { Workflow = wf, Archives = [zip], WorkDir = _fx.WorkDir, InstanceId = "lab-01" });

        Assert.True(r.Status == RunStatus.Succeeded, r.Error);
        List<Dictionary<string, string>> rows = _fx.CsvTable();
        Assert.Equal(3, rows.Count);
        foreach (Dictionary<string, string> row in rows)
        {
            Assert.Equal("", row["inner_archive"]);
            Assert.Equal("2026-11-29", row["event_date"]);
            Assert.Contains($"[{row["level"]}]", row["raw"], StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Parallel_wave_rows_and_summary_agree()
    {
        string zip = _fx.Zip("big.zip", ("logs/app.log", Fixture.LogLines(300), false));
        var wf = _fx.Workflow(attributes: """[ "level" ]""");

        RunResult r = WorkflowRunner.Run(new RunRequest { Workflow = wf, Archives = [zip], WorkDir = _fx.WorkDir, InstanceId = "lab-01" });

        Assert.True(r.Status == RunStatus.Succeeded, r.Error);
        List<Dictionary<string, string>> rows = _fx.CsvTable();
        Assert.Equal(300, rows.Count);
        Assert.Single(r.Summary);
        Assert.Equal(300, r.Summary[0].Matched);
        Assert.Equal(Enumerable.Range(1, 300).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)), rows.Select(x => x["line"]));
    }

    [Fact]
    public void The_standard_columns_end_with_the_event_details() =>
        Assert.Equal(ReportColumns.Standard.Select(c => c.Name).TakeLast(4),
            ["event_ts", "event_date", "event_time", "inner_archive"]);
}
