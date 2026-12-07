// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text;
using Fbmcp.Config.Model;
using Fbmp;

namespace Fbmcp.Pipeline.Rules;

/// <summary>One line that matched at least one step of a rule (docs/features/rules.md).</summary>
internal sealed class RuleHit
{
    /// <summary>The correlation key's values, joined.</summary>
    public string Key = "";
    public long Ts;
    public FileSource Source = null!;
    public ulong Line;

    /// <summary>The rule's steps the line matched: bit s is step s.</summary>
    public uint Steps;

    /// <summary>The line's text, at most <see cref="RuleCollector.MaxText"/> characters; null when no row needs it.</summary>
    public string? Raw;

    /// <summary>Per capture of the rule: the attribute's value when the line matched the capture's step.</summary>
    public string?[]? Captures;

    /// <summary>The order lines are evaluated in: time, then file, then line.</summary>
    public static int Compare(RuleHit a, RuleHit b)
    {
        int c = a.Ts.CompareTo(b.Ts);
        if (c != 0) return c;
        c = string.CompareOrdinal(a.Source.Archive, b.Source.Archive);
        if (c != 0) return c;
        c = string.CompareOrdinal(a.Source.InnerArchive, b.Source.InnerArchive);
        if (c != 0) return c;
        c = string.CompareOrdinal(a.Source.Path, b.Source.Path);
        return c != 0 ? c : a.Line.CompareTo(b.Line);
    }
}

/// <summary>A rule's counters of lines it could not use.</summary>
internal sealed class RuleCounts
{
    public long Hits;
    public long Untimed;
    public long Unkeyed;
    public long Truncated;
}

/// <summary>
/// Buffers the lines that matched rule steps, read from fbmp's tag masks: mask bit 0 is parse.filter, bit k + 1 is
/// step filter k in config order (<see cref="Fbmcp.Config.Native.NativeMapping.CompileRuleTags"/>). Also keeps the
/// latest time seen per terminal, which ends timed-out instances at the end of the run. Not thread-safe: the report
/// sink calls it under its lock.
/// </summary>
internal sealed class RuleCollector
{
    /// <summary>The most characters kept of a step line's text.</summary>
    public const int MaxText = 512;

    private readonly Plan[] _plans;
    private readonly Dictionary<string, long> _lastTs = new(StringComparer.Ordinal);

    public RuleCollector(RulesConfig rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        _plans = new Plan[rules.Entries.Count];
        int bit = 1;
        for (int r = 0; r < _plans.Length; r++)
        {
            _plans[r] = new Plan(rules.Entries[r], bit);
            bit += rules.Entries[r].Steps.Count;
        }
    }

    public IReadOnlyList<RuleConfig> Rules => [.. _plans.Select(p => p.Rule)];

    public List<RuleHit> Hits(int rule) => _plans[rule].Hits;

    public RuleCounts Counts(int rule) => _plans[rule].Counts;

    /// <summary>The latest time seen on any kept line, per terminal.</summary>
    public IReadOnlyDictionary<string, long> LastTs => _lastTs;

    /// <summary>Reads the step lines of one file's batches.</summary>
    public void Add(IReadOnlyList<FbmpBatchView> batches, FileSource source)
    {
        long last = long.MinValue;
        for (int b = 0; b < batches.Count; b++)
        {
            FbmpBatchView batch = batches[b];
            if (!batch.HasTags)
            {
                continue;
            }
            int n = batch.Count;
            for (int i = 0; i < n; i++)
            {
                ulong mask = batch.TagMask(i);
                if (mask == 0)
                {
                    // Kept by an explain session only (the sandbox): it passed nothing, so it must not move the
                    // last time either, or flows would time out differently than in a real run.
                    continue;
                }
                bool hasTime = batch.HasTime(i);
                if (hasTime && batch.TimestampNs(i) > last) last = batch.TimestampNs(i);
                if (mask >> 1 == 0)
                {
                    continue;
                }
                foreach (Plan p in _plans)
                {
                    uint steps = (uint)((mask >> p.FirstBit) & p.StepMask);
                    if (steps != 0)
                    {
                        p.Add(in batch, i, hasTime, steps, source);
                    }
                }
            }
        }
        if (last != long.MinValue && (!_lastTs.TryGetValue(source.Terminal, out long seen) || last > seen))
        {
            _lastTs[source.Terminal] = last;
        }
    }

    /// <summary>The value of attribute <paramref name="key"/> of record <paramref name="i"/>, or null.</summary>
    internal static string? Attr(in FbmpBatchView batch, int i, byte[] key)
    {
        int begin = batch.AttrBegin(i), n = batch.AttrCount(i);
        for (int k = 0; k < n; k++)
        {
            if (batch.AttrKey(begin + k).SequenceEqual(key))
            {
                return Encoding.UTF8.GetString(batch.AttrValue(begin + k));
            }
        }
        return null;
    }

    internal static string Text(ReadOnlySpan<byte> utf8)
    {
        string s = Encoding.UTF8.GetString(utf8.Length > MaxText * 4 ? utf8[..(MaxText * 4)] : utf8);
        return s.Length > MaxText ? s[..MaxText] : s;
    }

    private sealed class Plan
    {
        private readonly (int Kind, byte[]? Attr)[] _by; // Kind: 0 terminal, 1 archive, 2 file, 3 attribute.
        private readonly (int Step, byte[] Attr)[] _captures;
        private readonly bool _keepRaw;
        private readonly StringBuilder _key = new();

        public Plan(RuleConfig rule, int firstBit)
        {
            Rule = rule;
            FirstBit = firstBit;
            StepMask = rule.Steps.Count >= 64 ? ulong.MaxValue : (1UL << rule.Steps.Count) - 1;
            _by = [.. rule.By.Select(k => k switch
            {
                "terminal" => (0, (byte[]?)null),
                "archive" => (1, null),
                "file" => (2, null),
                _ => (3, Encoding.UTF8.GetBytes(k["attrs.".Length..])),
            })];
            var names = Enumerable.Range(0, rule.Steps.Count).Select(rule.StepName).ToList();
            _captures = [.. rule.Capture.Select(c => (names.IndexOf(c.Step), Encoding.UTF8.GetBytes(c.Attr)))];
            _keepRaw = rule.WritesRows;
        }

        public RuleConfig Rule { get; }
        public int FirstBit { get; }
        public ulong StepMask { get; }
        public List<RuleHit> Hits { get; } = [];
        public RuleCounts Counts { get; } = new();

        public void Add(in FbmpBatchView batch, int i, bool hasTime, uint steps, FileSource source)
        {
            if (!hasTime)
            {
                Counts.Untimed++;
                return;
            }
            string? key = Key(in batch, i, source);
            if (key is null)
            {
                Counts.Unkeyed++;
                return;
            }
            if (Hits.Count >= Rule.MaxHits)
            {
                Counts.Truncated++;
                return;
            }
            string?[]? captures = null;
            for (int c = 0; c < _captures.Length; c++)
            {
                if (_captures[c].Step >= 0 && (steps & (1u << _captures[c].Step)) != 0)
                {
                    captures ??= new string?[_captures.Length];
                    captures[c] = Attr(in batch, i, _captures[c].Attr);
                }
            }
            Counts.Hits++;
            Hits.Add(new RuleHit
            {
                Key = key,
                Ts = batch.TimestampNs(i),
                Source = source,
                Line = batch.LineNumber(i),
                Steps = steps,
                Raw = _keepRaw ? Text(batch.Raw(i)) : null,
                Captures = captures,
            });
        }

        /// <summary>The key's values joined by U+001F, or null when an attribute is missing.</summary>
        private string? Key(in FbmpBatchView batch, int i, FileSource source)
        {
            if (_by.Length == 0) return "";
            _key.Clear();
            for (int k = 0; k < _by.Length; k++)
            {
                if (k > 0) _key.Append('\u001f');
                switch (_by[k].Kind)
                {
                    case 0: _key.Append(source.Terminal); break;
                    case 1: _key.Append(source.Archive).Append('\u001e').Append(source.InnerArchive); break;
                    case 2: _key.Append(source.Archive).Append('\u001e').Append(source.InnerArchive).Append('\u001e').Append(source.Path); break;
                    default:
                        string? v = Attr(in batch, i, _by[k].Attr!);
                        if (v is null) return null;
                        _key.Append(v);
                        break;
                }
            }
            return _key.ToString();
        }
    }
}
