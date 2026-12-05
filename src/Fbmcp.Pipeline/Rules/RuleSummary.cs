// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;

namespace Fbmcp.Pipeline.Rules;

/// <summary>Groups rule instances by rule, outcome, terminal and the UTC day of their first step.</summary>
internal sealed class RuleSummary
{
    private readonly Dictionary<(string Rule, RuleOutcome Outcome, string Terminal, string Day), Group> _groups = [];

    public void Add(RuleInstance inst)
    {
        string day = NdjsonRecordWriter.ToDateTime(inst.Start.Ts) is { } t
            ? t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : "";
        var key = (inst.Rule.Name, inst.Outcome, inst.Start.Source.Terminal, day);
        if (!_groups.TryGetValue(key, out Group? g))
        {
            _groups[key] = g = new Group { FirstTs = inst.Start.Ts, LastTs = inst.Start.Ts };
        }
        g.Count++;
        g.FirstTs = Math.Min(g.FirstTs, inst.Start.Ts);
        g.LastTs = Math.Max(g.LastTs, inst.Start.Ts);
        if (inst.DurationMs is { } d)
        {
            g.DurSum += d;
            g.DurMin = Math.Min(g.DurMin, d);
            g.DurMax = Math.Max(g.DurMax, d);
            g.Sketch.Add(d);
        }
    }

    /// <summary>The rows, ordered by rule, day, terminal and outcome.</summary>
    public IReadOnlyList<RuleSummaryRow> Rows()
    {
        return [.. _groups
            .OrderBy(e => e.Key.Rule, StringComparer.Ordinal)
            .ThenBy(e => e.Key.Day, StringComparer.Ordinal)
            .ThenBy(e => e.Key.Terminal, StringComparer.Ordinal)
            .ThenBy(e => e.Key.Outcome)
            .Select(e => ToRow(e.Key.Rule, e.Key.Outcome, e.Key.Terminal, e.Key.Day, e.Value))];
    }

    private static RuleSummaryRow ToRow(string rule, RuleOutcome outcome, string terminal, string day, Group g)
    {
        bool timed = g.Sketch.Count > 0;
        (int[] b, long[] n) = g.Sketch.ToArrays();
        return new RuleSummaryRow
        {
            Rule = rule,
            Outcome = Name(outcome),
            Terminal = terminal,
            Day = day,
            Count = g.Count,
            DurCount = g.Sketch.Count,
            DurSumMs = g.DurSum,
            DurMinMs = timed ? g.DurMin : null,
            DurMaxMs = timed ? g.DurMax : null,
            DurP50Ms = Percentile(g, 0.50),
            DurP95Ms = Percentile(g, 0.95),
            DurP99Ms = Percentile(g, 0.99),
            DurSketch = timed ? new RuleSketch(b, n) : null,
            FirstTs = g.FirstTs,
            LastTs = g.LastTs,
        };
    }

    /// <summary>A percentile from the sketch, kept inside the exact minimum and maximum.</summary>
    private static long? Percentile(Group g, double q) =>
        g.Sketch.Quantile(q) is { } v ? Math.Clamp((long)Math.Round(v), g.DurMin, g.DurMax) : null;

    public static string Name(RuleOutcome o) => JsonNamingPolicy.CamelCase.ConvertName(o.ToString());

    private sealed class Group
    {
        public long Count;
        public long DurSum;
        public long DurMin = long.MaxValue;
        public long DurMax = long.MinValue;
        public long FirstTs;
        public long LastTs;
        public readonly DurationSketch Sketch = new();
    }
}
