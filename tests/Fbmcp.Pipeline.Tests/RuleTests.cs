// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text;
using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;
using Fbmcp.Pipeline.Rules;

namespace Fbmcp.Pipeline.Tests;

/// <summary>The rule engine on hand-made step lines (docs/features/rules.md, "Matching semantics").</summary>
public sealed class RuleEngineTests
{
    private static readonly FileSource Src = new("a.zip", "", "logs/app.log", "T42");
    private static readonly long T0 = new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds() * 1_000_000;

    private static RuleHit Hit(double seconds, uint steps, string key = "k", ulong line = 0, FileSource? src = null) => new()
    {
        Key = key,
        Ts = T0 + (long)(seconds * 1_000_000_000),
        Source = src ?? Src,
        Line = line == 0 ? (ulong)(seconds * 10) + 1 : line,
        Steps = steps,
    };

    private static RuleConfig Rule(RuleKind kind, string? within = null, RuleRestart onRestart = RuleRestart.Restart,
        params (string Name, RuleStepMode Mode)[] steps) => new()
    {
        Name = "r",
        Kind = kind,
        Within = within,
        OnRestart = onRestart,
        Steps = [.. steps.Select(s => new RuleStepConfig { Name = s.Name, Mode = s.Mode })],
    };

    private static RuleConfig Duration(string? within = null, RuleRestart onRestart = RuleRestart.Restart) =>
        Rule(RuleKind.Duration, within, onRestart, ("start", RuleStepMode.Required), ("end", RuleStepMode.Required));

    /// <summary>Each instance as "outcome[/failed_step]@start+duration".</summary>
    private static List<string> Run(RuleConfig rule, IEnumerable<RuleHit> hits, out long dropped, double? lastSeconds = null)
    {
        var last = new Dictionary<string, long>();
        if (lastSeconds is { } l) last["T42"] = T0 + (long)(l * 1_000_000_000);
        return [.. RuleEngine.Evaluate(rule, [.. hits], last, out dropped).Select(i =>
            $"{RuleSummary.Name(i.Outcome)}{(i.FailedStep is null ? "" : "/" + i.FailedStep)}@{(i.Start.Ts - T0) / 1_000_000_000}"
            + (i.DurationMs is { } d ? $"+{d}" : ""))];
    }

    [Fact]
    public void A_duration_runs_from_start_to_end_whatever_order_the_lines_arrive_in()
    {
        // The end line first: lines are sorted by time before the rule looks at them.
        List<string> got = Run(Duration(), [Hit(3.5, 0b10), Hit(1, 0b01)], out long dropped);
        Assert.Equal(["completed@1+2500"], got);
        Assert.Equal(0, dropped);
    }

    [Fact]
    public void Equal_times_are_ordered_by_file_then_line()
    {
        var older = new FileSource("a.zip", "", "logs/app.1.log", "T42");
        var newer = new FileSource("a.zip", "", "logs/app.2.log", "T42");
        // Same second: the start in app.1.log comes before the end in app.2.log, even listed the other way.
        Assert.Equal(["completed@1+0"], Run(Duration(), [Hit(1, 0b10, src: newer, line: 1), Hit(1, 0b01, src: older, line: 9)], out _));
    }

    [Fact]
    public void Keys_keep_interleaved_transactions_apart()
    {
        // Two transactions overlap. Keyed, each completes; keyed by terminal only, the second start abandons the first.
        RuleHit[] keyed = [Hit(0, 1, "7"), Hit(1, 1, "8"), Hit(4, 2, "8"), Hit(5, 2, "7")];
        Assert.Equal(["completed@0+5000", "completed@1+3000"], Run(Duration(), keyed, out _));

        RuleHit[] unkeyed = [Hit(0, 1), Hit(1, 1), Hit(4, 2), Hit(5, 2)];
        Assert.Equal(["abandoned@0", "completed@1+3000"], Run(Duration(), unkeyed, out _));
    }

    [Fact]
    public void On_restart_parallel_keeps_both_and_ignore_keeps_the_first()
    {
        RuleHit[] hits = [Hit(0, 1), Hit(1, 1), Hit(4, 2), Hit(5, 2)];
        // parallel: each end goes to the oldest open instance.
        Assert.Equal(["completed@0+4000", "completed@1+4000"], Run(Duration(onRestart: RuleRestart.Parallel), hits, out _));
        // ignore: the second start is dropped; the second end has no instance.
        Assert.Equal(["completed@0+4000"], Run(Duration(onRestart: RuleRestart.Ignore), hits, out _));
    }

    [Fact]
    public void An_instance_times_out_when_a_later_line_passes_within()
    {
        // 10 s limit: the end at 12 s comes too late; the start at 12 s begins a new instance that completes.
        List<string> got = Run(Duration("10s"), [Hit(0, 1), Hit(12, 0b11), Hit(15, 2)], out long dropped);
        Assert.Equal(["timeout@0", "completed@12+3000"], got);
        Assert.Equal(0, dropped);
    }

    [Fact]
    public void At_the_end_an_open_instance_times_out_only_when_the_terminal_went_on_past_within()
    {
        // The run saw the terminal until 20 s: the start at 0 s (10 s limit) timed out; the one at 15 s is dropped.
        List<string> got = Run(Duration("10s", RuleRestart.Parallel), [Hit(0, 1), Hit(15, 1)], out long dropped, lastSeconds: 20);
        Assert.Equal(["timeout@0"], got);
        Assert.Equal(1, dropped);

        // Without within nothing can time out: both are dropped.
        Assert.Empty(Run(Duration(onRestart: RuleRestart.Parallel), [Hit(0, 1), Hit(15, 1)], out dropped, lastSeconds: 99));
        Assert.Equal(2, dropped);
    }

    [Fact]
    public void An_open_instance_is_reported_only_when_the_rule_asks_for_it()
    {
        RuleConfig rule = Duration("100s", RuleRestart.Ignore) with { ReportOpen = true };
        List<RuleInstance> got = RuleEngine.Evaluate(rule, [Hit(5, 1)], new Dictionary<string, long> { ["T42"] = T0 + 65_000_000_000 }, out long dropped);
        RuleInstance open = Assert.Single(got);
        Assert.Equal((RuleOutcome.Open, 60_000L, null, 0L), (open.Outcome, open.OpenMs, open.DurationMs, dropped));

        // Past its limit it is a timeout, reported or not.
        Assert.Equal(["timeout@5"], Run(rule, [Hit(5, 1)], out _, lastSeconds: 300));
    }

    [Fact]
    public void A_missing_expected_step_or_a_forbidden_step_fails_the_instance()
    {
        RuleConfig rule = Rule(RuleKind.Sequence, null, RuleRestart.Restart,
            ("start", RuleStepMode.Required), ("auth", RuleStepMode.Expected), ("error", RuleStepMode.Forbidden),
            ("end", RuleStepMode.Required));
        // Steps: bit 0 start, 1 auth, 2 error, 3 end.
        Assert.Equal(["completed@0+5000"], Run(rule, [Hit(0, 1), Hit(2, 0b10), Hit(5, 0b1000)], out _));
        Assert.Equal(["failed/auth@0+5000"], Run(rule, [Hit(0, 1), Hit(5, 0b1000)], out _));
        // The forbidden step was seen first, so it is the failed step even though auth is missing too.
        Assert.Equal(["failed/error@0+5000"], Run(rule, [Hit(0, 1), Hit(3, 0b100), Hit(5, 0b1000)], out _));
    }

    [Fact]
    public void A_line_advances_an_instance_by_one_step_at_most()
    {
        // The line at 2 s matches b and c: b, the first step waited for, takes it. c then needs its own line.
        RuleConfig rule = Rule(RuleKind.Sequence, null, RuleRestart.Restart,
            ("a", RuleStepMode.Required), ("b", RuleStepMode.Required), ("c", RuleStepMode.Required));
        Assert.Empty(Run(rule, [Hit(0, 0b001), Hit(2, 0b110)], out long dropped));
        Assert.Equal(1, dropped);
        Assert.Equal(["completed@0+3000"], Run(rule, [Hit(0, 0b001), Hit(2, 0b110), Hit(3, 0b100)], out _));
    }

    [Fact]
    public void A_line_matching_the_end_and_the_start_ends_one_instance_and_starts_the_next()
    {
        // "tick" lines: each is both the end of the previous interval and the start of the next.
        List<string> got = Run(Duration(), [Hit(0, 0b11), Hit(2, 0b11), Hit(7, 0b11)], out long dropped);
        Assert.Equal(["completed@0+2000", "completed@2+5000"], got);
        Assert.Equal(1, dropped);
    }
}

/// <summary>The duration sketch's buckets and percentiles (docs/features/rules.md).</summary>
public sealed class DurationSketchTests
{
    /// <summary>Golden vectors: also checked by fbmcp-c's implementation.</summary>
    [Theory]
    [InlineData(0L, -1)]
    [InlineData(1L, 0)]
    [InlineData(2L, 35)]
    [InlineData(3L, 55)]
    [InlineData(10L, 116)]
    [InlineData(59L, 205)]
    [InlineData(60L, 206)]
    [InlineData(61L, 207)]
    [InlineData(100L, 232)]
    [InlineData(1000L, 348)]
    [InlineData(5000L, 430)]
    [InlineData(60000L, 555)]
    [InlineData(3600000L, 762)]
    [InlineData(86400000L, 922)]
    public void Buckets_match_the_golden_vectors(long ms, int bucket) => Assert.Equal(bucket, DurationSketch.Bucket(ms));

    [Fact]
    public void Percentiles_are_within_one_percent()
    {
        var rng = new Random(7);
        var values = new List<long>();
        var sketch = new DurationSketch();
        for (int i = 0; i < 20000; i++)
        {
            long ms = (long)Math.Exp(rng.NextDouble() * 14) + 1; // 1 ms to about 20 minutes.
            values.Add(ms);
            sketch.Add(ms);
        }
        values.Sort();
        foreach (double q in new[] { 0.5, 0.95, 0.99 })
        {
            long exact = values[(int)Math.Ceiling(q * values.Count) - 1];
            double got = sketch.Quantile(q)!.Value;
            Assert.InRange(got, exact * 0.99, exact * 1.01);
        }
    }

    [Fact]
    public void Merging_adds_counts_per_bucket()
    {
        var a = new DurationSketch();
        var b = new DurationSketch();
        a.Add(0);
        a.Add(1000);
        b.Add(1001);
        b.Add(5000);
        a.Merge(b);
        (int[] buckets, long[] counts) = a.ToArrays();
        Assert.Equal([-1, 348, 430], buckets);
        Assert.Equal([1L, 2, 1], counts);
        Assert.Equal(4, a.Count);
        Assert.Equal("""{"b":[-1,348,430],"n":[1,2,1]}""", RuleReport.SketchJson(new RuleSketch(buckets, counts)));
        Assert.Null(new DurationSketch().Quantile(0.5));
    }
}

/// <summary>Rules in a whole run: step lines from fbmp tags, rule rows and summaries (docs/features/rules.md).</summary>
public sealed class RuleRunTests : IDisposable
{
    private readonly Fixture _fx = new();

    public void Dispose() => _fx.Dispose();

    private static string Line(string time, string msg, string? txn = null, string level = "INFO", string? amount = null)
    {
        var sb = new StringBuilder("{");
        if (time.Length > 0) sb.Append("\"time\":\"2026-11-29T" + time + "Z\",");
        sb.Append("\"level\":\"" + level + "\",\"msg\":\"" + msg + "\"");
        if (txn is not null) sb.Append(",\"txn\":\"" + txn + "\"");
        if (amount is not null) sb.Append(",\"amount\":\"" + amount + "\"");
        return sb.Append("}\n").ToString();
    }

    /// <summary>The example of docs/features/rules.md.</summary>
    private static readonly string PaymentLog =
        Line("10:00:00", "PAYMENT START", "7", amount: "20")
        + Line("10:00:01", "PAYMENT START", "8", amount: "5")
        + Line("10:00:02", "AUTH OK", "7")
        + Line("10:00:03", "printer jam", "8", level: "ERROR")
        + Line("10:00:04", "PAYMENT END", "8")
        + Line("10:00:05", "PAYMENT END", "7")
        + Line("10:09:00", "PAYMENT START", "9", amount: "1");

    private const string PaymentRules = """
        ,
        "rules": { "entries": [
          { "name": "payment", "kind": "sequence", "by": [ "terminal", "attrs.txn" ], "within": "5m",
            "steps": [
              { "name": "start", "filter": { "contains": "PAYMENT START" } },
              { "name": "auth", "filter": { "contains": "AUTH" }, "mode": "expected" },
              { "name": "error", "filter": { "attribute": "level", "equals": "ERROR" }, "mode": "forbidden" },
              { "name": "end", "filter": { "contains": "PAYMENT END" } } ],
            "capture": [ { "step": "start", "attr": "amount" } ] },
          { "name": "starts", "kind": "duration", "rows": false,
            "steps": [ { "filter": { "contains": "PAYMENT START" } }, { "filter": { "contains": "PAYMENT END" } } ] } ],
          "rowReporters": [ { "type": "csv", "path": "out/rules.csv" } ],
          "summaryReporters": [ { "type": "csv", "path": "out/rule-summary.csv" } ] }
        """;

    private const string ErrorsOnly = """{ "parser": "jsonl", "filter": { "attribute": "level", "equals": "ERROR" } }""";

    private string RulesCsv => Path.Combine(_fx.Root, "workflows", "out", "rules.csv");

    private string SummaryCsv => Path.Combine(_fx.Root, "workflows", "out", "rule-summary.csv");

    [Fact]
    public void The_payment_example_gives_its_outcomes_rows_and_summary()
    {
        string zip = _fx.Zip("a.zip", ("logs/app.log", PaymentLog, false));
        LoadedConfig<WorkflowConfig> wf = _fx.Workflow(parse: ErrorsOnly, attributes: """[ "level", "msg" ]""", extra: PaymentRules);

        RunResult r = _fx.Run(wf, [zip]);

        Assert.True(r.Status == RunStatus.Succeeded, r.Error);
        // The main filter keeps only the ERROR line: rule step lines are not rows and not counted.
        Assert.Single(_fx.CsvTable());
        Assert.Equal(1UL, r.Files.Single().RecordsMatched);
        Assert.Equal(1, r.Summary.Sum(s => s.Matched));

        RulesResult rules = r.Rules!;
        RuleCounters payment = rules.Rules.Single(c => c.Name == "payment");
        Assert.Equal(("sequence", 7L, 2L, 1L), (payment.Kind, payment.Hits, payment.Instances, payment.Dropped));
        // Restart: START 8 abandons START 7, END 8 completes it; START 9 is still open at the end (dropped).
        Assert.Equal((2L, 1L), (rules.Rules.Single(c => c.Name == "starts").Instances, rules.Rules.Single(c => c.Name == "starts").Dropped));

        List<Dictionary<string, string>> rows = _fx.CsvTable(RulesCsv);
        Assert.Equal(2, rows.Count); // "starts" has rows: false.
        Dictionary<string, string> b = rows.Single(x => x["outcome"] == "failed");
        Assert.Equal(("payment", "error", "3000", "5"), (b["rule"], b["failed_step"], b["duration_ms"], b["start_amount"]));
        Assert.Equal("", b["auth_ms"]);
        Assert.Equal("2000", b["error_ms"]);
        Dictionary<string, string> a = rows.Single(x => x["outcome"] == "completed");
        Assert.Equal(("5000", "2000", "logs/app.log", "3"), (a["duration_ms"], a["auth_ms"], a["auth_file"], a["auth_line"]));
        Assert.Contains("AUTH OK", a["auth_raw"], StringComparison.Ordinal);
        Assert.Contains("PAYMENT START", a["raw"], StringComparison.Ordinal);
        Assert.Equal("1", a["line"]);

        Assert.Equal(
            ["payment/completed:1:5000", "payment/failed:1:3000", "starts/completed:1:3000", "starts/abandoned:1:"],
            rules.Summary.Select(s => $"{s.Rule}/{s.Outcome}:{s.Count}:{s.DurP50Ms}"));
        RuleSummaryRow done = rules.Summary[0];
        Assert.Equal(("2026-11-29", 5000L, 5000L, 5000L), (done.Day, done.DurMinMs!.Value, done.DurMaxMs!.Value, done.DurP99Ms!.Value));
        Assert.Equal([430], done.DurSketch!.B);

        List<Dictionary<string, string>> summary = _fx.CsvTable(SummaryCsv);
        Assert.Equal(4, summary.Count);
        Assert.Equal("""{"b":[430],"n":[1]}""", summary[0]["dur_sketch"]);
        Assert.Equal("wf", summary[0]["workflow"]);
        Assert.Equal(4UL, rules.SummaryReport!.RowsOut);
        Assert.Equal(2UL, rules.RowsReport!.RowsOut);
    }

    [Fact]
    public void Rules_do_not_change_the_rows_or_the_counts()
    {
        string zip = _fx.Zip("a.zip", ("logs/app.log", PaymentLog + PaymentLog.Replace("10:", "11:", StringComparison.Ordinal), false));
        LoadedConfig<WorkflowConfig> plain = _fx.Workflow(parse: ErrorsOnly, attributes: """[ "level", "msg" ]""");
        RunResult before = _fx.Run(plain, [zip]);
        List<string> rowsBefore = _fx.CsvRows();

        LoadedConfig<WorkflowConfig> ruled = _fx.Workflow(parse: ErrorsOnly, attributes: """[ "level", "msg" ]""", extra: PaymentRules);
        RunResult after = _fx.Run(ruled, [zip]);

        Assert.Null(before.Rules);
        Assert.NotNull(after.Rules);
        Assert.Equal(rowsBefore, _fx.CsvRows());
        Assert.Equal(before.Files.Single().RecordsMatched, after.Files.Single().RecordsMatched);
        Assert.Equal(before.Summary.Select(s => s.Matched), after.Summary.Select(s => s.Matched));
        Assert.Equal(before.Report!.RowsOut, after.Report!.RowsOut);
    }

    [Fact]
    public void Rule_rows_are_written_when_the_main_report_gets_many_rows()
    {
        // Over 256 records: the NDJSON writer's parallel path skips step-only lines as well.
        var sb = new StringBuilder();
        for (int i = 0; i < 600; i++)
        {
            var t = new TimeSpan(10, 0, 0).Add(TimeSpan.FromSeconds(i));
            sb.Append(Line(t.ToString(@"hh\:mm\:ss", System.Globalization.CultureInfo.InvariantCulture),
                i % 2 == 0 ? "PAYMENT START" : "PAYMENT END", (i / 2).ToString(System.Globalization.CultureInfo.InvariantCulture),
                level: i % 3 == 0 ? "ERROR" : "INFO"));
        }
        string zip = _fx.Zip("a.zip", ("logs/app.log", sb.ToString(), false));
        LoadedConfig<WorkflowConfig> wf = _fx.Workflow(parse: ErrorsOnly, attributes: """[ "level", "msg" ]""", extra: """
            ,
            "rules": { "entries": [ { "name": "pay", "kind": "duration", "by": [ "attrs.txn" ],
              "steps": [ { "filter": { "contains": "PAYMENT START" } }, { "filter": { "contains": "PAYMENT END" } } ] } ] }
            """);

        RunResult r = _fx.Run(wf, [zip]);

        Assert.True(r.Status == RunStatus.Succeeded, r.Error);
        Assert.Equal(200, _fx.CsvTable().Count);
        Assert.Equal(200UL, r.Files.Single().RecordsMatched);
        Assert.Equal(300, r.Rules!.Summary.Single().Count);
        Assert.Equal(1000, r.Rules.Summary.Single().DurP50Ms);
    }

    [Fact]
    public void A_transaction_split_over_rotated_files_is_found()
    {
        // The end is in app.1.log, which sorts first; the start is in app.log.
        string zip = _fx.Zip("a.zip",
            ("logs/app.1.log", Line("10:00:07", "PAYMENT END", "7"), false),
            ("logs/app.log", Line("10:00:00", "PAYMENT START", "7"), false));
        LoadedConfig<WorkflowConfig> wf = _fx.Workflow(parse: ErrorsOnly, attributes: """[ "level", "msg" ]""", extra: PaymentRules);

        RunResult r = _fx.Run(wf, [zip]);

        RuleSummaryRow row = r.Rules!.Summary.First(s => s.Rule == "payment");
        Assert.Equal(("failed", 7000L), (row.Outcome, row.DurSumMs)); // auth is missing: failed.
        Dictionary<string, string> csv = _fx.CsvTable(RulesCsv).Single();
        Assert.Equal(("logs/app.log", "logs/app.1.log"), (csv["file"], csv["end_file"]));
    }

    [Fact]
    public void Untimed_unkeyed_and_truncated_lines_are_counted_not_used()
    {
        string zip = _fx.Zip("a.zip", ("logs/app.log",
            Line("", "PAYMENT START", "1")              // No time: untimed.
            + Line("10:00:00", "PAYMENT START")         // No txn: unkeyed for payment, counted by starts.
            + Line("10:00:01", "PAYMENT START", "2")
            + Line("10:00:02", "PAYMENT START", "3"), false));
        string extra = PaymentRules.Replace(
            """{ "name": "starts", "kind": "duration",""", """{ "name": "starts", "kind": "duration", "maxHits": 2,""", StringComparison.Ordinal);
        LoadedConfig<WorkflowConfig> wf = _fx.Workflow(parse: ErrorsOnly, attributes: """[ "level", "msg" ]""", extra: extra);

        RunResult r = _fx.Run(wf, [zip]);

        RuleCounters payment = r.Rules!.Rules.Single(c => c.Name == "payment");
        Assert.Equal((1L, 1L, 0L, 2L), (payment.Untimed, payment.Unkeyed, payment.Truncated, payment.Dropped));
        RuleCounters starts = r.Rules.Rules.Single(c => c.Name == "starts");
        // Two lines kept: the second start abandons the first, and is still open at the end.
        Assert.Equal((1L, 0L, 1L, 1L, 1L), (starts.Untimed, starts.Unkeyed, starts.Truncated, starts.Instances, starts.Dropped));
    }
}
