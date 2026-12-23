// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Fbmcp.Config.Model;
using Fbmcp.Pipeline.Rules;

namespace Fbmcp.Pipeline.Segments;

/// <summary>
/// Encodes one rule's instances as rule segments (fbmcp-c docs/segment-format.md): one row per instance, the first step's
/// line, with the rule row columns as attributes (docs/features/rules.md). The layout is the match segments' FC2\0
/// layout, every value stored as text; the metadata ends with the rule section: per minute of the first step and outcome, the
/// instances, and the durations' count, sum, minimum, maximum and sketch buckets. The rule's name travels in the request
/// header, so a request holds one rule.
/// </summary>
internal static class RuleSegmentEncoder
{
    private const byte TagNull = 0, TagString = 2;
    private const long NsPerMinute = 60_000_000_000L;
    private const long NsPerDay = 86_400_000_000_000L;

    /// <summary>The attributes of a rule's segments, in column order.</summary>
    public static IReadOnlyList<string> Attributes(RuleConfig rule)
    {
        var attrs = new List<string> { "outcome", "failed_step", "end_ts", "duration_ms", "open_ms" };
        for (int s = 0; s < rule.Steps.Count; s++)
        {
            string step = rule.StepName(s);
            attrs.Add(step + "_ms");
            attrs.Add(step + "_file");
            attrs.Add(step + "_line");
            if (rule.KeepStepText) attrs.Add(step + "_raw");
        }
        for (int c = 0; c < rule.Capture.Count; c++) attrs.Add(rule.CaptureName(c));
        return attrs;
    }

    /// <summary>The segments of one rule's instances: at most 1,000 rows of one file and one UTC day each.</summary>
    public static IEnumerable<EncodedSegment> Encode(RuleConfig rule, IEnumerable<RuleInstance> instances, bool decimalComma = false)
    {
        IReadOnlyList<string> attrs = Attributes(rule);
        var groups = instances
            .GroupBy(i => (i.Start.Source, Day: SegmentEncoder.FloorDiv(i.Start.Ts, NsPerDay)))
            .OrderBy(g => g.Key.Source.Terminal, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Source.Archive, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Source.InnerArchive, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Source.Path, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Day);
        foreach (var g in groups)
        {
            List<RuleInstance> rows = [.. g.OrderBy(i => i.Start.Ts).ThenBy(i => i.Start.Line)];
            for (int at = 0; at < rows.Count; at += SegmentEncoder.MaxRows)
            {
                yield return Segment(rule, attrs, g.Key.Source, rows.GetRange(at, Math.Min(SegmentEncoder.MaxRows, rows.Count - at)), decimalComma);
            }
        }
    }

    /// <summary>A rule row's attribute values, in <see cref="Attributes"/> order; null for none.</summary>
    internal static string?[] Values(RuleInstance inst, int count)
    {
        RuleConfig rule = inst.Rule;
        var v = new string?[count];
        int k = 0;
        v[k++] = RuleSummary.Name(inst.Outcome);
        v[k++] = inst.FailedStep;
        v[k++] = inst.EndTs?.ToString(CultureInfo.InvariantCulture);
        v[k++] = inst.DurationMs?.ToString(CultureInfo.InvariantCulture);
        v[k++] = inst.OpenMs?.ToString(CultureInfo.InvariantCulture);
        for (int s = 0; s < rule.Steps.Count; s++)
        {
            RuleHit? h = inst.Steps[s];
            v[k++] = h is null ? null : ((h.Ts - inst.Start.Ts) / 1_000_000).ToString(CultureInfo.InvariantCulture);
            v[k++] = h?.Source.Path;
            v[k++] = h?.Line.ToString(CultureInfo.InvariantCulture);
            if (rule.KeepStepText) v[k++] = h is null ? null : h.Raw ?? "";
        }
        for (int c = 0; c < rule.Capture.Count; c++) v[k++] = inst.Captures[c];
        return v;
    }

    private static EncodedSegment Segment(RuleConfig rule, IReadOnlyList<string> attrs, FileSource source, List<RuleInstance> rows, bool decimalComma)
    {
        int n = rows.Count, a = attrs.Count;
        var bits = new ByteWriter(n / 8 + 1);
        var ts = new ByteWriter(n * 4);
        var lines = new ByteWriter(n * 2);
        var flags = new ByteWriter(n);
        var rawLens = new ByteWriter(n * 2);
        var raw = new ByteWriter(n * 128);
        var cols = new ByteWriter[a];
        var sets = new List<string?>?[a];
        for (int i = 0; i < a; i++)
        {
            cols[i] = new ByteWriter(n * 8);
            sets[i] = [];
        }
        var minutes = new SortedDictionary<long, int>();
        var numbers = new SortedDictionary<(int Attr, long Minute), NumberAcc>();
        var stats = new SortedDictionary<(long Minute, string Outcome), StatAcc>();
        long prevTs = 0, prevLine = 0;
        byte acc = 0;

        for (int pos = 0; pos < n; pos++)
        {
            RuleInstance inst = rows[pos];
            RuleHit start = inst.Start;
            acc |= (byte)(1 << (pos & 7));
            if ((pos & 7) == 7)
            {
                bits.Byte(acc);
                acc = 0;
            }
            ts.Zig(start.Ts - prevTs);
            prevTs = start.Ts;
            long line = (long)start.Line;
            lines.Zig(line - prevLine);
            prevLine = line;
            flags.Byte(0);
            byte[] text = Encoding.UTF8.GetBytes(start.Raw ?? "");
            rawLens.Var((ulong)text.Length);
            raw.Bytes(text);

            long minute = SegmentEncoder.FloorDiv(start.Ts, NsPerMinute);
            minutes[minute] = minutes.GetValueOrDefault(minute) + 1;

            string?[] values = Values(inst, a);
            for (int i = 0; i < a; i++)
            {
                string? value = values[i];
                if (value is null)
                {
                    cols[i].Byte(TagNull);
                }
                else
                {
                    cols[i].Byte(TagString);
                    cols[i].Str(value);
                }
                Track(sets, i, value);
                if (value is { Length: > 0 and < 64 } && SegmentEncoder.TryNumber(Encoding.UTF8.GetBytes(value), decimalComma, out double number))
                {
                    if (!numbers.TryGetValue((i, minute), out NumberAcc? nacc)) numbers[(i, minute)] = nacc = new NumberAcc(number, start.Ts, pos);
                    nacc.Add(number, start.Ts, pos);
                }
            }

            string outcome = RuleSummary.Name(inst.Outcome);
            if (!stats.TryGetValue((minute, outcome), out StatAcc? sacc)) stats[(minute, outcome)] = sacc = new StatAcc();
            sacc.Add(inst.DurationMs);
        }
        if ((n & 7) != 0) bits.Byte(acc);

        var timeWriter = new ByteWriter(bits.Length + ts.Length);
        timeWriter.Bytes(bits.Span);
        timeWriter.Bytes(ts.Span);
        var metaWriter = new ByteWriter(lines.Length + flags.Length);
        metaWriter.Bytes(lines.Span);
        metaWriter.Bytes(flags.Span);
        var rawWriter = new ByteWriter(rawLens.Length + raw.Length);
        rawWriter.Bytes(rawLens.Span);
        rawWriter.Bytes(raw.Span);
        var attrCols = new Fc2AttrColumn[a];
        for (int i = 0; i < a; i++)
        {
            attrCols[i] = new Fc2AttrColumn(SegmentEncoder.ColStandard, cols[i].Span.ToArray(), 0, 0);
        }
        var fc2 = new Fc2Columns(
            n, HasTime: true, timeWriter.Span.ToArray(), metaWriter.Span.ToArray(), rawWriter.Span.ToArray(), attrCols, decimalComma);

        var w = new ByteWriter(1024);
        w.Str(source.Terminal);
        w.Str(source.Archive);
        w.Str(source.InnerArchive);
        w.Str(source.Path);
        w.Var((ulong)n);
        w.Var((ulong)n); // Every instance has a time.
        w.Zig(rows.Min(r => r.Start.Ts));
        w.Zig(rows.Max(r => r.Start.Ts));
        w.Var((ulong)a);
        for (int i = 0; i < a; i++)
        {
            w.Str(attrs[i]);
            if (sets[i] is not { } set)
            {
                w.Byte(0);
                continue;
            }
            w.Byte(1);
            w.Var((ulong)set.Count);
            foreach (string? v in set)
            {
                if (v is null)
                {
                    w.Byte(0);
                }
                else
                {
                    w.Byte(1);
                    w.Str(v);
                }
            }
        }
        w.Var((ulong)minutes.Count);
        foreach (KeyValuePair<long, int> m in minutes)
        {
            w.Zig(m.Key);
            w.Var((ulong)m.Value);
        }
        w.Var((ulong)numbers.Count);
        foreach (KeyValuePair<(int Attr, long Minute), NumberAcc> x in numbers)
        {
            NumberAcc s = x.Value;
            w.Var((ulong)x.Key.Attr);
            w.Zig(x.Key.Minute);
            w.Var((ulong)s.Count);
            w.F64(s.Min);
            w.F64(s.Max);
            w.F64(s.Sum);
            w.Zig(s.FirstTs);
            w.Var((ulong)s.FirstPos);
            w.F64(s.First);
            w.Zig(s.LastTs);
            w.Var((ulong)s.LastPos);
            w.F64(s.Last);
        }
        // The rule section.
        w.Var((ulong)stats.Count);
        foreach (KeyValuePair<(long Minute, string Outcome), StatAcc> x in stats)
        {
            StatAcc s = x.Value;
            (int[] b, long[] c) = s.Sketch.ToArrays();
            w.Zig(x.Key.Minute);
            w.Str(x.Key.Outcome);
            w.Var((ulong)s.Count);
            w.Var((ulong)s.Sketch.Count);
            w.Zig(s.Sum);
            w.Zig(s.Sketch.Count > 0 ? s.Min : 0);
            w.Zig(s.Sketch.Count > 0 ? s.Max : 0);
            w.Var((ulong)b.Length);
            for (int i = 0; i < b.Length; i++)
            {
                w.Zig(b[i]);
                w.Var((ulong)c[i]);
            }
        }
        return new EncodedSegment(w.Span.ToArray(), fc2, n);
    }

    private static void Track(List<string?>?[] sets, int a, string? value)
    {
        if (sets[a] is not { } set || set.Contains(value)) return;
        if (set.Count >= SegmentEncoder.MaxValueSet) sets[a] = null;
        else set.Add(value);
    }

    /// <summary>
    /// Sends a run's rule rows to fbmcp-c: one sender per rule (the header names the rule), every request numbered
    /// from one counter, which fbmcp-c keeps apart from the match segments' numbers.
    /// </summary>
    public static Fbmdr.ReporterStats Send(SegmentTarget target, RowContext run, IReadOnlyList<RuleInstance> instances, bool decimalComma)
    {
        var counter = new StrongBox<long>();
        ulong rows = 0, bytes = 0, requests = 0, failures = 0;
        foreach (IGrouping<RuleConfig, RuleInstance> rule in instances.GroupBy(i => i.Rule))
        {
            using var sender = new SegmentSender(target, run, rule.Key.Name, counter);
            foreach (EncodedSegment s in Encode(rule.Key, rule, decimalComma)) sender.Add(s);
            Fbmdr.ReporterStats st = sender.Complete();
            rows += st.RowsWritten;
            bytes += st.BytesWritten;
            requests += st.Requests;
            failures += st.Failures;
        }
        return new Fbmdr.ReporterStats { RowsWritten = rows, BytesWritten = bytes, Requests = requests, Failures = failures };
    }

    private sealed class NumberAcc(double v, long ts, int pos)
    {
        public int Count;
        public double Min = v, Max = v, Sum, First = v, Last = v;
        public long FirstTs = ts, LastTs = ts;
        public int FirstPos = pos, LastPos = pos;

        public void Add(double value, long t, int p)
        {
            Count++;
            Sum += value;
            if (value < Min) Min = value;
            if (value > Max) Max = value;
            if (t < FirstTs) (FirstTs, FirstPos, First) = (t, p, value);
            if (t >= LastTs) (LastTs, LastPos, Last) = (t, p, value);
        }
    }

    private sealed class StatAcc
    {
        public int Count;
        public long Sum;
        public long Min = long.MaxValue, Max = long.MinValue;
        public readonly DurationSketch Sketch = new();

        public void Add(long? durationMs)
        {
            Count++;
            if (durationMs is not { } d) return;
            Sum += d;
            Min = Math.Min(Min, d);
            Max = Math.Max(Max, d);
            Sketch.Add(d);
        }
    }
}
