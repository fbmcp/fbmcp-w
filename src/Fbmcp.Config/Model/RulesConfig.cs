// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Fbmcp.Config.Model;

/// <summary>
/// Business rules on a workflow (docs/features/rules.md): counts, durations and sequences of step lines, found
/// next to the main filter. Null when the workflow has none, so its hash stays as before.
/// </summary>
public sealed record RulesConfig
{
    [Description("The rules. Each rule's steps are fbmp filters tested on every line next to parse.filter.")]
    public IReadOnlyList<RuleConfig> Entries { get; set; } = [];

    [Description("Condition rules: when a stored value was outside its limits. fbmcp-c works them out from the rows it keeps; the agent only checks their settings.")]
    public IReadOnlyList<ConditionRuleConfig> Conditions { get; set; } = [];

    [Description("fbmdr reporters for the rule rows (one per instance), in fbmdr's own schema. Empty: no rule rows are reported.")]
    public JsonArray RowReporters { get; set; } = [];

    [Description("fbmdr reporters for the rule summaries, in fbmdr's own schema. Empty: the summaries are only in the run result.")]
    public JsonArray SummaryReporters { get; set; } = [];
}

public sealed record RuleConfig
{
    [Description("Unique within the workflow: lower-case letters, digits, '_' and '-', at most 64, starting with a letter.")]
    public string Name { get; set; } = "";

    [Description("duration: the time from a start step to an end step. sequence: 2-32 steps in order.")]
    public RuleKind Kind { get; set; } = RuleKind.Sequence;

    [Description("Shown in the portal.")]
    public string? Description { get; set; }

    [Description("The correlation key: which lines belong to the same instance. terminal, archive, file, or attrs.<key>. A line without an attrs key is not used (counted as unkeyed).")]
    public IReadOnlyList<string> By { get; set; } = ["terminal"];

    [Description("The longest an instance may stay open, for example \"30s\" or \"5m\" (units ms, s, m, h). Past it, the instance ends as timeout. Null: no limit.")]
    public string? Within { get; set; }

    [Description("When step 1 comes again while an instance is open for the same key. restart: the open one is abandoned. parallel: both stay open; the next step goes to the oldest. ignore: the new start is ignored.")]
    public RuleRestart OnRestart { get; set; } = RuleRestart.Restart;

    [Description("The steps, in order. The first and the last must be required.")]
    public IReadOnlyList<RuleStepConfig> Steps { get; set; } = [];

    [Description("Attributes copied from a step's line into the rule row.")]
    public IReadOnlyList<RuleCaptureConfig> Capture { get; set; } = [];

    [Description("Whether each instance becomes a rule row. Null: true.")]
    public bool? Rows { get; set; }

    [Description("Whether the rule row keeps each step line's text (at most 512 characters each).")]
    public bool KeepStepText { get; set; } = true;

    [Description("The most step lines kept for this rule in one run. Past it, further lines are dropped and the result says truncated.")]
    public int MaxHits { get; set; } = 1_000_000;

    [Description("Whether an instance still open when the run ends is reported, as outcome open with its length so far (open_ms). False: it is dropped.")]
    public bool ReportOpen { get; set; }

    [Description("How the portal shows the rule. Everything in it is optional.")]
    public RuleDisplayConfig? Display { get; set; }

    /// <summary>Whether instances become rule rows, after the default.</summary>
    [JsonIgnore]
    public bool WritesRows => Rows ?? true;

    /// <summary>The name of step <paramref name="i"/>, after the default <c>step1</c>, <c>step2</c>, ….</summary>
    public string StepName(int i) =>
        Steps[i].Name is { Length: > 0 } n ? n : "step" + (i + 1).ToString(CultureInfo.InvariantCulture);

    /// <summary>The column of capture <paramref name="i"/>, after the default <c>&lt;step&gt;_&lt;attr&gt;</c>.</summary>
    public string CaptureName(int i) =>
        Capture[i].As is { Length: > 0 } a ? a : Capture[i].Step + "_" + Capture[i].Attr;
}

public sealed record RuleStepConfig
{
    [Description("Unique within the rule; same pattern as rule names. Default: step1, step2, ….")]
    public string? Name { get; set; }

    [Description("The fbmp filter of the step's line, in the same format as parse.filter.")]
    public FilterNode Filter { get; set; } = new();

    [Description("required: the instance waits for this line. expected: missing when the next required step comes → failed. forbidden: seen before the next required step → failed.")]
    public RuleStepMode Mode { get; set; } = RuleStepMode.Required;
}

public sealed record RuleCaptureConfig
{
    [Description("The step whose line the attribute is read from.")]
    public string Step { get; set; } = "";

    [Description("The parsed attribute to copy.")]
    public string Attr { get; set; } = "";

    [Description("The column name. Default: <step>_<attr>.")]
    public string? As { get; set; }
}

/// <summary>
/// A condition rule (docs/features/rules.md): one case per stretch of time in which a value stays past its limit.
/// fbmcp-c evaluates it on the stored rows, so it covers past data and spans runs.
/// </summary>
public sealed record ConditionRuleConfig
{
    [Description("Unique among the workflow's rules and conditions: lower-case letters, digits, '_' and '-', at most 64, starting with a letter.")]
    public string Name { get; set; } = "";

    [Description("Shown in the portal.")]
    public string? Description { get; set; }

    [Description("The numeric field to watch. Null only with agg count, which counts rows.")]
    public string? Field { get; set; }

    [Description("How the rows of one bucket become one value.")]
    public ConditionAgg Agg { get; set; } = ConditionAgg.Avg;

    [Description("The field each case belongs to, for example property_id: every value is watched on its own. '@source' is the terminal. Null: one series for the whole workflow.")]
    public string? By { get; set; }

    [Description("The width of one step in time.")]
    public ConditionBucket Bucket { get; set; } = ConditionBucket.Day;

    [Description("Only these days of the week (UTC) are watched. Empty: every day. Needs bucket hour or day.")]
    public IReadOnlyList<ConditionWeekday> Weekdays { get; set; } = [];

    [Description("Only rows with these field values are watched, for example { \"channel\": \"Direct\" }.")]
    public IReadOnlyDictionary<string, string> Where { get; set; } = new Dictionary<string, string>();

    [Description("The limit that starts a case.")]
    public ConditionLimit Start { get; set; } = new();

    [Description("The limit that ends it. Null: the case ends when the start limit no longer holds.")]
    public ConditionLimit? End { get; set; }

    [Description("With compareTo usual: how many earlier days the usual value (their median) is taken from.")]
    public int UsualDays { get; set; } = 30;

    [Description("The fewest buckets a case must last to count.")]
    public int MinBuckets { get; set; } = 1;

    [Description("How the portal shows the rule. Everything in it is optional.")]
    public RuleDisplayConfig? Display { get; set; }
}

public sealed record ConditionLimit
{
    [Description("Whether the value must be below or above the limit.")]
    public ConditionOp Op { get; set; } = ConditionOp.Below;

    [Description("The limit. With compareTo usual or lastYear it is a factor: 2 is twice the usual value.")]
    public double Value { get; set; }

    [Description("What value is compared with: fixed is the number itself, usual the median of the days before, lastYear the same dates a year earlier.")]
    public ConditionBase CompareTo { get; set; } = ConditionBase.Fixed;
}

/// <summary>How the portal words and draws one rule. Names and tones also decide what alerts and reports call a problem.</summary>
public sealed record RuleDisplayConfig
{
    [Description("The section's title, as a question, for example \"When were terminals out of service?\".")]
    public string? Question { get; set; }

    [Description("What one case is called, for example \"outage\".")]
    public string? CaseOne { get; set; }

    [Description("What several cases are called, for example \"outages\".")]
    public string? CaseMany { get; set; }

    [Description("A name and a meaning per outcome (completed, failed, timeout, abandoned, open).")]
    public IReadOnlyDictionary<string, RuleOutcomeDisplay> Outcomes { get; set; } = new Dictionary<string, RuleOutcomeDisplay>();

    [Description("The field results are grouped by: terminal, or a field of the rule's rows. A personal field is refused.")]
    public string? SplitBy { get; set; }

    [Description("A number shown beside each case.")]
    public RuleImpactConfig? Impact { get; set; }

    [Description("periods: cases on a timeline. groups: results per value of splitBy. trend: change over time. change: before and after. Null: chosen from the rule.")]
    public RuleLayout? Layout { get; set; }

    [Description("always; problems: only while a bad result is in the range; never.")]
    public RuleShow Show { get; set; } = RuleShow.Always;

    [Description("Cases shorter than this are left out of the section, for example \"1h\". Same units as within.")]
    public string? MinLength { get; set; }
}

public sealed record RuleOutcomeDisplay
{
    [Description("The outcome in plain words, for example \"Repeated\".")]
    public string? Label { get; set; }

    [Description("What the outcome means. Alerts and reports count the bad ones. Null: failed and timeout are bad, open is as completed, the others neutral.")]
    public RuleTone? Tone { get; set; }

    [Description("Leave cases with this outcome out of the section, alerts and reports.")]
    public bool Hide { get; set; }
}

public sealed record RuleImpactConfig
{
    [Description("The impact in plain words, for example \"Room revenue\".")]
    public string Label { get; set; } = "";

    [Description("sum: the field added up over the case. change: from one captured number to another, in percent.")]
    public RuleImpactKind Kind { get; set; } = RuleImpactKind.Sum;

    [Description("sum: the field to add up. change: the column with the later number.")]
    public string Field { get; set; } = "";

    [Description("change: the column with the earlier number.")]
    public string? From { get; set; }

    [Description("sum, on condition rules: also show the same dates a year earlier.")]
    public bool LastYear { get; set; }

    [Description("Shown after the number, for example \"EUR\".")]
    public string? Unit { get; set; }
}

/// <summary>Parses rule durations such as <c>500ms</c>, <c>30s</c>, <c>5m</c>, <c>2h</c>.</summary>
public static class RuleDuration
{
    /// <summary>The duration in nanoseconds, or false when the text is not a positive duration.</summary>
    public static bool TryParse(string? text, out long nanoseconds)
    {
        nanoseconds = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        string t = text.Trim();
        (string unit, long ns) = t.EndsWith("ms", StringComparison.Ordinal) ? ("ms", 1_000_000L)
            : t.EndsWith('s') ? ("s", 1_000_000_000L)
            : t.EndsWith('m') ? ("m", 60_000_000_000L)
            : t.EndsWith('h') ? ("h", 3_600_000_000_000L)
            : ("", 0L);
        if (ns == 0
            || !long.TryParse(t[..^unit.Length], NumberStyles.None, CultureInfo.InvariantCulture, out long value)
            || value <= 0
            || value > long.MaxValue / ns)
        {
            return false;
        }
        nanoseconds = value * ns;
        return true;
    }
}
