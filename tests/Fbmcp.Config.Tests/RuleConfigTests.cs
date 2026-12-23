// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;
using Fbmcp.Config.Native;
using Fbmcp.Config.Validation;

namespace Fbmcp.Config.Tests;

/// <summary>The rules section of a workflow (docs/features/rules.md).</summary>
public sealed class RuleConfigTests : IDisposable
{
    private readonly TestFiles _files = new();

    public void Dispose() => _files.Dispose();

    private static string WithRules(string rules, string parse = """{ "parser": "lines" }""") =>
        TestFiles.MinimalWorkflow(parse: parse, extra: $$""", "rules": {{rules}}""");

    private List<ConfigIssue> Validate(string json)
    {
        LoadedConfig<WorkflowConfig> wf = _files.LoadWorkflow("wf", json);
        Assert.False(wf.Config is null, string.Join("; ", wf.Issues));
        return [.. wf.Issues, .. ConfigValidator.ValidateWorkflow(wf)];
    }

    private static void HasError(IEnumerable<ConfigIssue> issues, string path, string? text = null) =>
        Assert.Contains(issues, i => i.Severity == IssueSeverity.Error && i.Path == path
                                     && (text is null || i.Message.Contains(text, StringComparison.Ordinal)));

    private const string Payment = """
        { "entries": [
          { "name": "payment", "kind": "sequence", "by": [ "terminal", "attrs.txn" ], "within": "5m",
            "steps": [
              { "name": "start", "filter": { "contains": "PAYMENT START" } },
              { "name": "auth", "filter": { "contains": "AUTH" }, "mode": "expected" },
              { "name": "error", "filter": { "contains": "ERROR" }, "mode": "forbidden" },
              { "name": "end", "filter": { "contains": "PAYMENT END" } } ],
            "capture": [ { "step": "start", "attr": "amount" } ] },
          { "name": "card-read", "kind": "duration", "within": "30s",
            "steps": [ { "filter": { "contains": "CARD INSERTED" } }, { "filter": { "contains": "CARD READ" } } ] },
          { "name": "door", "kind": "duration", "rows": false,
            "steps": [ { "filter": { "contains": "DOOR OPEN" } }, { "filter": { "contains": "DOOR CLOSED" } } ] } ],
          "rowReporters": [ { "type": "null" } ] }
        """;

    [Fact]
    public void A_valid_rules_section_has_no_issues()
    {
        Assert.Empty(Validate(WithRules(Payment)));
    }

    [Fact]
    public void A_workflow_without_rules_keeps_its_hash()
    {
        // Rules is null when left out, so it is not in the canonical text.
        LoadedConfig<WorkflowConfig> wf = _files.LoadWorkflow("wf", TestFiles.MinimalWorkflow());
        Assert.DoesNotContain("rules", wf.Canonical!, StringComparison.Ordinal);
        Assert.Null(wf.Config!.Rules);
    }

    [Fact]
    public void The_defaults_are_filled_in()
    {
        LoadedConfig<WorkflowConfig> wf = _files.LoadWorkflow("wf", WithRules(Payment));
        RuleConfig card = wf.Config!.Rules!.Entries[1];
        Assert.Equal(["terminal"], card.By);
        Assert.Equal(RuleRestart.Restart, card.OnRestart);
        Assert.Equal("step1", card.StepName(0));
        Assert.Equal("step2", card.StepName(1));
        Assert.True(card.WritesRows);
        Assert.False(wf.Config.Rules.Entries[2].WritesRows); // rows: false.
        Assert.Equal("start_amount", wf.Config.Rules.Entries[0].CaptureName(0));
        Assert.Equal(1_000_000, card.MaxHits);
    }

    [Fact]
    public void Kind_defaults_to_sequence_and_count_is_not_a_kind()
    {
        LoadedConfig<WorkflowConfig> wf = _files.LoadWorkflow("wf", WithRules("""
            { "entries": [ { "name": "r", "steps": [ { "filter": { "contains": "a" } }, { "filter": { "contains": "b" } } ] } ] }
            """));
        Assert.Equal(RuleKind.Sequence, wf.Config!.Rules!.Entries[0].Kind);
        Assert.True(wf.Config.Rules.Entries[0].WritesRows);

        // Counting lines is what the main filter, the summary and the categories already do.
        LoadedConfig<WorkflowConfig> count = _files.LoadWorkflow("wf", WithRules("""
            { "entries": [ { "name": "r", "kind": "count", "steps": [ { "filter": { "contains": "a" } } ] } ] }
            """));
        Assert.Contains(count.Issues, i => i.Severity == IssueSeverity.Error);
    }

    private static string WithConditions(string conditions) => TestFiles.MinimalWorkflow(
        parse: """{ "parser": "lines" }""",
        extra: $$""", "rules": { "conditions": {{conditions}} }, "categories": { "entries": [ { "name": "occupancy", "attr": "occupancy" }, { "name": "property", "attr": "property" } ] }""");

    [Fact]
    public void A_condition_rule_and_its_display_are_valid_without_event_rules()
    {
        Assert.DoesNotContain(Validate(WithConditions("""
            [ { "name": "quiet", "field": "occupancy", "by": "property", "weekdays": [ "sat", "sun" ],
                "start": { "op": "below", "value": 0.4 }, "end": { "op": "above", "value": 0.7 }, "minBuckets": 2,
                "display": { "question": "When were we quiet?", "caseOne": "quiet period", "layout": "periods",
                             "outcomes": { "completed": { "label": "Quiet", "tone": "bad" } },
                             "impact": { "label": "Occupancy", "field": "occupancy", "lastYear": true } } } ]
            """)), i => i.Severity == IssueSeverity.Error);
    }

    [Fact]
    public void Condition_rules_refuse_unknown_fields_and_limits_that_never_hold()
    {
        List<ConfigIssue> issues = Validate(WithConditions("""
            [ { "name": "a", "field": "missing", "start": { "op": "below", "value": 1 } },
              { "name": "a", "field": "occupancy", "start": { "op": "below", "value": 0.4 }, "end": { "op": "above", "value": 0.2 } },
              { "name": "b", "field": "occupancy", "start": { "op": "above", "value": 0, "compareTo": "usual" }, "end": { "op": "above", "value": 1 } },
              { "name": "c", "field": "occupancy", "bucket": "month", "weekdays": [ "sat" ], "start": { "op": "above", "value": 2, "compareTo": "usual" },
                "display": { "splitBy": "property", "layout": "change" } } ]
            """));
        HasError(issues, "rules.conditions[0].field", "is not stored");
        HasError(issues, "rules.conditions[1].name", "appears twice");
        HasError(issues, "rules.conditions[1].end.value", "wrong side");
        HasError(issues, "rules.conditions[2].start.value", "above 0");
        HasError(issues, "rules.conditions[2].end.op", "other side");
        HasError(issues, "rules.conditions[3].weekdays");
        HasError(issues, "rules.conditions[3].start.compareTo");
        HasError(issues, "rules.conditions[3].display.splitBy");
        HasError(issues, "rules.conditions[3].display.layout");
    }

    [Fact]
    public void A_display_names_captured_columns_and_real_outcomes()
    {
        List<ConfigIssue> issues = Validate(WithRules("""
            { "entries": [ { "name": "r", "steps": [ { "name": "a", "filter": { "contains": "a" } }, { "name": "b", "filter": { "contains": "b" } } ],
                "capture": [ { "step": "a", "attr": "price" } ],
                "display": { "splitBy": "district", "layout": "change", "minLength": "2 days",
                             "outcomes": { "done": { "label": "Done" } },
                             "impact": { "label": "Price", "kind": "change", "field": "b_price", "from": "a_price" } } } ] }
            """));
        HasError(issues, "rules.entries[0].display.splitBy", "add it to capture");
        HasError(issues, "rules.entries[0].display.minLength");
        HasError(issues, "rules.entries[0].display.outcomes.done");
        HasError(issues, "rules.entries[0].display.impact.field", "b_price");
        Assert.DoesNotContain(issues, i => i.Path == "rules.entries[0].display.impact.from");
    }

    [Theory]
    [InlineData("500ms", 500_000_000L)]
    [InlineData("30s", 30_000_000_000L)]
    [InlineData("5m", 300_000_000_000L)]
    [InlineData("2h", 7_200_000_000_000L)]
    public void Durations_parse(string text, long ns)
    {
        Assert.True(RuleDuration.TryParse(text, out long got));
        Assert.Equal(ns, got);
    }

    [Theory]
    [InlineData("")]
    [InlineData("5")]
    [InlineData("0s")]
    [InlineData("-5s")]
    [InlineData("1.5s")]
    [InlineData("5d")]
    [InlineData("99999999999999h")]
    public void Bad_durations_do_not_parse(string text) => Assert.False(RuleDuration.TryParse(text, out _));

    [Fact]
    public void Each_kind_checks_its_steps()
    {
        var issues = Validate(WithRules("""
            { "entries": [
              { "name": "d", "kind": "duration", "steps": [ { "filter": { "contains": "a" } } ] },
              { "name": "s", "kind": "sequence", "steps": [ { "filter": { "contains": "a" } } ] },
              { "name": "e", "kind": "sequence", "steps": [
                  { "filter": { "contains": "a" } }, { "filter": { "contains": "b" }, "mode": "expected" } ] },
              { "name": "f", "kind": "duration", "steps": [
                  { "filter": { "contains": "a" } }, { "filter": { "contains": "x" }, "mode": "forbidden" },
                  { "filter": { "contains": "b" } } ] } ] }
            """));
        HasError(issues, "rules.entries[0].steps", "exactly 2 required");
        HasError(issues, "rules.entries[1].steps", "2-32 steps");
        HasError(issues, "rules.entries[2].steps", "first and the last step must be required");
        Assert.DoesNotContain(issues, i => i.Path.StartsWith("rules.entries[3]", StringComparison.Ordinal));
    }

    [Fact]
    public void Names_keys_durations_and_captures_are_checked()
    {
        var issues = Validate(WithRules("""
            { "entries": [
              { "name": "Bad Name", "steps": [ { "filter": { "contains": "a" } }, { "filter": { "contains": "b" } } ] },
              { "name": "dup", "steps": [ { "filter": { "contains": "a" } }, { "filter": { "contains": "b" } } ] },
              { "name": "dup", "steps": [ { "filter": { "contains": "a" } }, { "filter": { "contains": "b" } } ] },
              { "name": "x", "kind": "duration", "by": [ "day", "attrs.t", "attrs.t" ], "within": "soon", "maxHits": 0,
                "steps": [ { "name": "go", "filter": { "contains": "a" } }, { "name": "go", "filter": { "contains": "b" } } ],
                "capture": [ { "step": "nope", "attr": "" }, { "step": "go", "attr": "v", "as": "duration_ms" },
                             { "step": "go", "attr": "w", "as": "go_ms" } ] },
              { "name": "y", "kind": "duration",
                "steps": [ { "filter": { "and": [] } }, { "filter": { "contains": "b" } } ] } ],
              "rowReporters": [ "csv" ] }
            """));
        HasError(issues, "rules.entries[0].name", "lower-case");
        HasError(issues, "rules.entries[2].name", "twice");
        HasError(issues, "rules.entries[3].by[0]", "not a key");
        HasError(issues, "rules.entries[3].by[2]", "twice");
        HasError(issues, "rules.entries[3].within", "not a positive duration");
        HasError(issues, "rules.entries[3].maxHits");
        HasError(issues, "rules.entries[3].steps[1].name", "twice");
        HasError(issues, "rules.entries[3].capture[0].step");
        HasError(issues, "rules.entries[3].capture[0].attr");
        HasError(issues, "rules.entries[3].capture[1].as", "rule row column");
        HasError(issues, "rules.entries[3].capture[2].as", "step column");
        HasError(issues, "rules.entries[4].steps[0].filter.and", "must not be empty");
        HasError(issues, "rules.rowReporters[0]");
    }

    [Fact]
    public void At_most_63_step_filters_in_all()
    {
        string steps = string.Join(",", Enumerable.Range(0, 32).Select(i => $$"""{ "filter": { "contains": "s{{i}}" } }"""));
        string rule(string name) => $$"""{ "name": "{{name}}", "kind": "sequence", "steps": [ {{steps}} ] }""";
        HasError(Validate(WithRules($$"""{ "entries": [ {{rule("a")}}, {{rule("b")}} ] }""")), "rules.entries", "at most 63");
        Assert.Empty(Validate(WithRules($$"""{ "entries": [ {{rule("a")}} ] }""")));
    }

    [Fact]
    public void The_rule_row_columns_are_the_union_over_rules()
    {
        LoadedConfig<WorkflowConfig> wf = _files.LoadWorkflow("wf", WithRules(Payment));
        var columns = ReportColumns.RuleRowColumns(wf.Config!.Rules!).Select(c => c.Name).ToList();
        Assert.Equal(
            ["start_ms", "start_file", "start_line", "start_raw", "auth_ms", "auth_file", "auth_line", "auth_raw",
             "error_ms", "error_file", "error_line", "error_raw", "end_ms", "end_file", "end_line", "end_raw",
             "start_amount", "step1_ms", "step1_file", "step1_line", "step1_raw", "step2_ms", "step2_file",
             "step2_line", "step2_raw"],
            columns); // "door" writes no rows, so it adds no columns.
        Assert.NotNull(ReportColumns.RuleRowsFbmdrConfig(wf.Config));
        Assert.Null(ReportColumns.RuleSummaryFbmdrConfig(wf.Config)); // No summary reporters.
    }

    [Fact]
    public void Native_validation_builds_the_tagged_session()
    {
        LoadedConfig<WorkflowConfig> ok = _files.LoadWorkflow("wf", WithRules(Payment));
        Assert.Empty(NativeValidator.ValidateWorkflow(ok));

        LoadedConfig<WorkflowConfig> bad = _files.LoadWorkflow("wf", WithRules("""
            { "entries": [ { "name": "r", "kind": "duration",
              "steps": [ { "filter": { "contains": "a" } }, { "filter": { "regex": "([" } } ] } ] }
            """));
        Assert.Contains(NativeValidator.ValidateWorkflow(bad), i => i.Path == "rules.entries[0].steps[1].filter");
    }

    [Fact]
    public void Step_filters_become_tags_in_config_order()
    {
        LoadedConfig<WorkflowConfig> wf = _files.LoadWorkflow("wf", WithRules(Payment));
        using RuleTags tags = NativeMapping.CompileRuleTags(wf.Config!.Rules);
        Assert.Equal(8, tags.Filters!.Count);
        Assert.Equal([(0, 0), (0, 1), (0, 2), (0, 3), (1, 0), (1, 1), (2, 0), (2, 1)], tags.Owners);
        using RuleTags none = NativeMapping.CompileRuleTags(null);
        Assert.Null(none.Filters);
    }
}
