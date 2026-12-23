// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Serialization;
using Fbmcp.Config.Model;

namespace Fbmcp.Pipeline.Rules;

/// <summary>How a rule instance ended (docs/features/rules.md).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RuleOutcome>))]
public enum RuleOutcome
{
    /// <summary>Every required step was seen; no expected step missing, no forbidden step seen.</summary>
    [JsonStringEnumMemberName("completed")] Completed,

    /// <summary>The last step was seen, but an expected step was missing or a forbidden step appeared.</summary>
    [JsonStringEnumMemberName("failed")] Failed,

    /// <summary><c>within</c> passed before the last step.</summary>
    [JsonStringEnumMemberName("timeout")] Timeout,

    /// <summary>Step 1 came again with <c>onRestart: restart</c>.</summary>
    [JsonStringEnumMemberName("abandoned")] Abandoned,

    /// <summary>Still waiting for its last step when the run ended, with <c>reportOpen</c>.</summary>
    [JsonStringEnumMemberName("open")] Open,
}

/// <summary>One instance of a rule: the steps it saw and how it ended.</summary>
internal sealed class RuleInstance
{
    public required RuleConfig Rule { get; init; }
    public RuleOutcome Outcome { get; set; }

    /// <summary>The expected step that was missing or the forbidden step that was seen first; null otherwise.</summary>
    public string? FailedStep { get; set; }

    /// <summary>The line of each step, by step index; null for steps not seen.</summary>
    public required RuleHit?[] Steps { get; init; }

    /// <summary>The captured values, by capture index.</summary>
    public required string?[] Captures { get; init; }

    public RuleHit Start => Steps[0]!;

    /// <summary>The last step's time, for completed and failed instances.</summary>
    public long? EndTs { get; set; }

    /// <summary>For open instances: from the first step to the last time the run saw the terminal, in whole milliseconds.</summary>
    public long? OpenMs { get; set; }

    /// <summary>From the first to the last step in whole milliseconds, for completed and failed instances.</summary>
    public long? DurationMs => EndTs is { } end ? (end - Start.Ts) / 1_000_000 : null;
}

/// <summary>
/// Turns a rule's step lines into instances (docs/features/rules.md, "Matching semantics"). The lines of each key are
/// evaluated in time order; an instance waits for its required steps in turn, marks expected steps seen and forbidden
/// steps failed inside the window before the next required step, and times out after <c>within</c>.
/// </summary>
internal static class RuleEngine
{
    /// <param name="lastTs">The latest time the run saw per terminal: an instance still open at the end times out when
    /// its <c>within</c> ended before it, and is reported open (<c>reportOpen</c>) or dropped otherwise.</param>
    /// <param name="dropped">Instances still open at the end of the run that had not timed out and are not reported.</param>
    public static List<RuleInstance> Evaluate(
        RuleConfig rule, List<RuleHit> hits, IReadOnlyDictionary<string, long> lastTs, out long dropped)
    {
        dropped = 0;
        var done = new List<RuleInstance>();
        long? within = RuleDuration.TryParse(rule.Within, out long ns) ? ns : null;
        int[] required = [.. Enumerable.Range(0, rule.Steps.Count).Where(s => rule.Steps[s].Mode == RuleStepMode.Required)];

        foreach (List<RuleHit> keyHits in hits.GroupBy(h => h.Key, StringComparer.Ordinal).Select(g => g.ToList()))
        {
            keyHits.Sort(RuleHit.Compare);
            var open = new List<Open>();
            foreach (RuleHit h in keyHits)
            {
                // Instances whose time ran out end before this line is looked at.
                if (within is { } w)
                {
                    open.RemoveAll(o =>
                    {
                        if (h.Ts - o.Instance.Start.Ts <= w) return false;
                        o.Instance.Outcome = RuleOutcome.Timeout;
                        done.Add(o.Instance);
                        return true;
                    });
                }

                // The line goes to the oldest instance that waits for one of its steps; at most one step.
                for (int i = 0; i < open.Count; i++)
                {
                    if (Advance(rule, required, open[i], h))
                    {
                        if (open[i].Next == required.Length)
                        {
                            Open o = open[i];
                            o.Instance.EndTs = h.Ts;
                            o.Instance.Outcome = o.Instance.FailedStep is null ? RuleOutcome.Completed : RuleOutcome.Failed;
                            done.Add(o.Instance);
                            open.RemoveAt(i);
                        }
                        break;
                    }
                }

                // A line that matches step 1 starts an instance, even when it also advanced one.
                if ((h.Steps & 1) == 0)
                {
                    continue;
                }
                if (open.Count > 0)
                {
                    if (rule.OnRestart == RuleRestart.Ignore)
                    {
                        continue;
                    }
                    if (rule.OnRestart == RuleRestart.Restart)
                    {
                        foreach (Open o in open)
                        {
                            o.Instance.Outcome = RuleOutcome.Abandoned;
                            done.Add(o.Instance);
                        }
                        open.Clear();
                    }
                }
                var steps = new RuleHit?[rule.Steps.Count];
                steps[0] = h;
                open.Add(new Open(new RuleInstance { Rule = rule, Steps = steps, Captures = Captures(rule, h, 0, null) }));
            }

            foreach (Open o in open)
            {
                bool seen = lastTs.TryGetValue(o.Instance.Start.Source.Terminal, out long last);
                if (within is { } w && seen && o.Instance.Start.Ts + w < last)
                {
                    o.Instance.Outcome = RuleOutcome.Timeout;
                    done.Add(o.Instance);
                }
                else if (rule.ReportOpen)
                {
                    o.Instance.Outcome = RuleOutcome.Open;
                    o.Instance.OpenMs = seen ? Math.Max(0, last - o.Instance.Start.Ts) / 1_000_000 : 0;
                    done.Add(o.Instance);
                }
                else
                {
                    dropped++;
                }
            }
        }
        done.Sort((a, b) => RuleHit.Compare(a.Start, b.Start));
        return done;
    }

    /// <summary>
    /// Gives line <paramref name="h"/> to instance <paramref name="o"/>: the first step in the window before the next
    /// required step that the line matches and that still counts. False when no step took it.
    /// </summary>
    private static bool Advance(RuleConfig rule, int[] required, Open o, RuleHit h)
    {
        int end = required[o.Next];
        for (int s = required[o.Next - 1] + 1; s <= end; s++)
        {
            if ((h.Steps & (1u << s)) == 0)
            {
                continue;
            }
            RuleInstance inst = o.Instance;
            switch (rule.Steps[s].Mode)
            {
                case RuleStepMode.Expected when inst.Steps[s] is not null:
                    continue; // Already seen: a later step may take the line.
                case RuleStepMode.Expected:
                    break;
                case RuleStepMode.Forbidden:
                    inst.FailedStep ??= rule.StepName(s);
                    if (inst.Steps[s] is not null) return true;
                    break;
                default:
                    for (int e = required[o.Next - 1] + 1; e < end; e++)
                    {
                        if (rule.Steps[e].Mode == RuleStepMode.Expected && inst.Steps[e] is null)
                        {
                            inst.FailedStep ??= rule.StepName(e);
                        }
                    }
                    o.Next++;
                    break;
            }
            inst.Steps[s] = h;
            Captures(rule, h, s, inst.Captures);
            return true;
        }
        return false;
    }

    /// <summary>Copies the captures of step <paramref name="step"/> from <paramref name="h"/> into <paramref name="into"/>.</summary>
    private static string?[] Captures(RuleConfig rule, RuleHit h, int step, string?[]? into)
    {
        into ??= new string?[rule.Capture.Count];
        if (h.Captures is null) return into;
        string name = rule.StepName(step);
        for (int c = 0; c < rule.Capture.Count; c++)
        {
            if (rule.Capture[c].Step == name && h.Captures[c] is { } v)
            {
                into[c] = v;
            }
        }
        return into;
    }

    private sealed class Open(RuleInstance instance)
    {
        public RuleInstance Instance { get; } = instance;

        /// <summary>The index in the required steps of the step the instance waits for.</summary>
        public int Next { get; set; } = 1;
    }
}
