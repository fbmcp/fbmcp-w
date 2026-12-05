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
