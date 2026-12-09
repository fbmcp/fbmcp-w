// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text;
using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;

namespace Fbmcp.Pipeline.Tests;

/// <summary>Workflow-defined categories counted per UTC day (docs/features/categories.md).</summary>
public sealed class CategoryTests : IDisposable
{
    private const string Pattern = "%{ts:iso8601} [%{level}] %{thread} %{logger}: %{msg}";

    private readonly Fixture _fx = new();

    public void Dispose() => _fx.Dispose();

    private static string Lines(params (string Ts, string Msg)[] rows)
    {
        var sb = new StringBuilder();
        foreach ((string ts, string msg) in rows)
        {
            sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"{ts} [ERROR] t0 app: {msg}\n");
        }
        return sb.ToString();
    }

    private RunResult Run(LoadedConfig<WorkflowConfig> wf, string zip) =>
        WorkflowRunner.Run(new RunRequest
        {
            Workflow = wf,
            Archives = [zip],
            WorkDir = _fx.WorkDir,
            InstanceId = "lab-01",
            CycleId = "CYCLE1",
            BackupDir = "/backups/lab-01",
        });

    private static string Parse() => $$"""{ "parser": "pattern", "settings": { "pattern": "{{Pattern}}" } }""";

    [Fact]
    public void The_categories_count_each_value_per_utc_day()
    {
        string zip = _fx.Zip("a.zip", ("logs/app.log", Lines(
            ("2026-11-29T10:00:00Z", "System.TimeoutException"),
            ("2026-11-29T10:00:01Z", "System.TimeoutException"),
            ("2026-11-29T10:00:02Z", "System.IOException"),
            ("2026-11-30T10:00:00Z", "System.TimeoutException")), false));
        var wf = _fx.Workflow(parse: Parse(), attributes: """[ "level", "msg" ]""",
            extra: """, "categories": { "entries": [ { "name": "exception", "attr": "msg" } ] }""");

        RunResult r = Run(wf, zip);

        Assert.True(r.Status == RunStatus.Succeeded, r.Error);
        Assert.Equal(
            ["exception/2026-11-29/System.IOException:1", "exception/2026-11-29/System.TimeoutException:2",
             "exception/2026-11-30/System.TimeoutException:1"],
            r.Categories.Select(c => $"{c.Name}/{c.Day}/{c.Value}:{c.Matched}"));
        Assert.Null(r.CategoriesReport); // No reporters: the categories are only in the result.
        Assert.Equal(new DateTimeOffset(2026, 11, 29, 10, 0, 2, TimeSpan.Zero).ToUnixTimeMilliseconds() * 1_000_000,
            r.Categories[0].LastTs);
    }

    [Fact]
    public void A_category_value_can_be_a_regex_capture_with_a_fallback_and_a_length_cap()
    {
        string zip = _fx.Zip("a.zip", ("logs/app.log", Lines(
            ("2026-11-29T10:00:00Z", "timeout after 30s"),
            ("2026-11-29T10:00:01Z", "timeout after 45s"),
            ("2026-11-29T10:00:02Z", "disk full")), false));
        var wf = _fx.Workflow(parse: Parse(), attributes: """[ "level", "msg" ]""",
            extra: """
                , "categories": { "entries": [ { "name": "kind", "attr": "msg", "regex": "^timeout",
                    "fallback": "x", "maxLength": 4 } ] }
                """);

        RunResult r = Run(wf, zip);

        // "timeout" is cut to 4 characters; a value that does not match uses the fallback.
        Assert.Equal(["kind/2026-11-29/time:2", "kind/2026-11-29/x:1"],
            r.Categories.Select(c => $"{c.Name}/{c.Day}/{c.Value}:{c.Matched}"));
    }

    [Fact]
    public void Rules_label_the_regex_capture_and_the_first_match_wins()
    {
        string zip = _fx.Zip("a.zip", ("logs/app.log", Lines(
            ("2026-11-29T10:00:00Z", "msg=connection timed out"),
            ("2026-11-29T10:00:01Z", "msg=connection refused"),
            ("2026-11-29T10:00:02Z", "msg=disk full"),
            ("2026-11-29T10:00:03Z", "timed out, but not captured")), false));
        var wf = _fx.Workflow(parse: Parse(), attributes: """[ "level", "msg" ]""",
            extra: """
                , "categories": { "entries": [ { "name": "symptom", "attr": "msg", "regex": "^msg=(?<value>.*)",
                    "rules": [ { "value": "Timeout", "regex": "timed out" }, { "value": "Network", "regex": "(?i)CONNECT" } ],
                    "fallback": "Other" } ] }
                """);

        RunResult r = Run(wf, zip);

        Assert.True(r.Status == RunStatus.Succeeded, r.Error);
        Assert.Equal(["symptom/2026-11-29/Network:1", "symptom/2026-11-29/Other:2", "symptom/2026-11-29/Timeout:1"],
            r.Categories.Select(c => $"{c.Name}/{c.Day}/{c.Value}:{c.Matched}"));
    }

    [Fact]
    public void Every_distinct_value_is_counted_on_its_own()
    {
        var lines = Enumerable.Range(0, 200).Select(i => ($"2026-11-29T10:{i / 60:00}:{i % 60:00}Z", $"V{i:000}")).ToArray();
        string zip = _fx.Zip("a.zip", ("logs/app.log", Lines(lines), false));
        var wf = _fx.Workflow(parse: Parse(), attributes: """[ "level", "msg" ]""",
            extra: """, "categories": { "entries": [ { "name": "kind", "attr": "msg" } ] }""");

        RunResult r = Run(wf, zip);

        // No cap and no "other" bucket (docs/features/categories.md).
        Assert.Equal(200, r.Categories.Count);
        Assert.All(r.Categories, c => Assert.Equal(1, c.Matched));
        Assert.DoesNotContain(r.Categories, c => c.Value == "other");
    }

    [Fact]
    public void The_categories_go_to_their_own_reporters()
    {
        string zip = _fx.Zip("a.zip", ("logs/app.log", Lines(
            ("2026-11-29T10:00:00Z", "A"),
            ("2026-11-29T10:00:01Z", "B")), false));
        var wf = _fx.Workflow(parse: Parse(), attributes: """[ "level", "msg" ]""",
            extra: """
                , "categories": {
                    "entries": [ { "name": "kind", "attr": "msg" } ],
                    "reporters": [ { "type": "csv", "path": "out/categories.csv" } ] }
                """);

        RunResult r = Run(wf, zip);

        Assert.NotNull(r.CategoriesReport);
        Assert.Equal(2UL, r.CategoriesReport!.RowsOut);
        var table = _fx.CsvTable(Path.Combine(_fx.Root, "workflows", "out", "categories.csv"));
        Assert.Equal(2, table.Count);
        Dictionary<string, string> a = table.Single(t => t["value"] == "A");
        Assert.Equal("kind", a["name"]);
        Assert.Equal("2026-11-29", a["day"]);
        Assert.Equal("1", a["matched"]);
        Assert.Equal("lab-01", a["instance"]);
        Assert.Equal(r.RunId, a["run_id"]);
        Assert.Equal(
            ["instance", "cycle_id", "backup_dir", "workflow", "workflow_revision", "config_hash", "run_id",
             "name", "value", "day", "matched", "first_ts", "last_ts"],
            File.ReadLines(Path.Combine(_fx.Root, "workflows", "out", "categories.csv")).First().Split(','));
    }

    [Fact]
    public void The_categories_are_in_run_json()
    {
        string zip = _fx.Zip("a.zip", ("logs/app.log", Lines(("2026-11-29T10:00:00Z", "A")), false));
        var wf = _fx.Workflow(parse: Parse(), attributes: """[ "level", "msg" ]""",
            extra: """, "categories": { "entries": [ { "name": "kind", "attr": "msg" } ] }""");

        RunResult r = Run(wf, zip);

        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(r.RunDirectory, "run.json")));
        System.Text.Json.JsonElement c = doc.RootElement.GetProperty("result").GetProperty("categories")[0];
        Assert.Equal("kind", c.GetProperty("name").GetString());
        Assert.Equal("A", c.GetProperty("value").GetString());
        Assert.Equal("2026-11-29", c.GetProperty("day").GetString());
        Assert.Equal(1, c.GetProperty("matched").GetInt32());
    }
}
