// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using Fbmcp.Config.Model;
using Fbmdr;

namespace Fbmcp.Pipeline.Rules;

/// <summary>The rules' outputs of a run: every instance, the summary rows and the counters.</summary>
internal sealed class RuleOutputs
{
    public List<RuleInstance> Instances { get; } = [];
    public IReadOnlyList<RuleSummaryRow> Summary { get; private set; } = [];
    public IReadOnlyList<RuleCounters> Counters { get; private set; } = [];

    /// <summary>Evaluates every rule on the lines <paramref name="collector"/> buffered.</summary>
    public static RuleOutputs Evaluate(RuleCollector collector)
    {
        var outputs = new RuleOutputs();
        var summary = new RuleSummary();
        var counters = new List<RuleCounters>();
        IReadOnlyList<RuleConfig> rules = collector.Rules;
        for (int r = 0; r < rules.Count; r++)
        {
            List<RuleInstance> instances = RuleEngine.Evaluate(rules[r], collector.Hits(r), collector.LastTs, out long dropped);
            foreach (RuleInstance inst in instances)
            {
                summary.Add(inst);
            }
            RuleCounts counts = collector.Counts(r);
            counters.Add(new RuleCounters
            {
                Name = rules[r].Name,
                Kind = JsonNamingPolicy.CamelCase.ConvertName(rules[r].Kind.ToString()),
                Hits = counts.Hits,
                Instances = instances.Count,
                Dropped = dropped,
                Untimed = counts.Untimed,
                Unkeyed = counts.Unkeyed,
                Truncated = counts.Truncated,
            });
            if (rules[r].WritesRows)
            {
                outputs.Instances.AddRange(instances);
            }
            collector.Hits(r).Clear();
        }
        outputs.Summary = summary.Rows();
        outputs.Counters = counters;
        return outputs;
    }
}

/// <summary>Writes rule rows (one per instance) and rule summary rows to their fbmdr reporters.</summary>
internal static class RuleReport
{
    private static readonly JsonWriterOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// A rule row: the first step's line as a detail row (docs/features/bridge.md), plus
    /// <c>rule</c>, <c>outcome</c>, <c>failed_step</c>, <c>end_ts</c>, <c>duration_ms</c>, <c>open_ms</c>, and in <c>attrs</c> each
    /// seen step's time from the start, file, line and text, and the captures.
    /// </summary>
    public static void WriteRow(Utf8JsonWriter w, RuleInstance inst, byte[] run)
    {
        RuleHit start = inst.Start;
        w.WriteStartObject();
        w.WriteNumber("ts"u8, start.Ts);
        w.WriteBoolean("has_time"u8, true);
        if (NdjsonRecordWriter.ToDateTime(start.Ts) is { } t)
        {
            w.WriteString("date"u8, t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            w.WriteString("time"u8, t.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture));
        }
        w.WriteNumber("line"u8, start.Line);
        w.WriteString("raw"u8, start.Raw ?? "");
        w.WritePropertyName("run"u8);
        w.WriteRawValue(run, skipInputValidation: true);
        WriteSource(w, start.Source);
        w.WriteString("rule"u8, inst.Rule.Name);
        w.WriteString("outcome"u8, RuleSummary.Name(inst.Outcome));
        if (inst.FailedStep is { } f) w.WriteString("failed_step"u8, f);
        if (inst.EndTs is { } end) w.WriteNumber("end_ts"u8, end);
        if (inst.DurationMs is { } d) w.WriteNumber("duration_ms"u8, d);
        if (inst.OpenMs is { } so) w.WriteNumber("open_ms"u8, so);

        w.WriteStartObject("attrs"u8);
        RuleConfig rule = inst.Rule;
        for (int s = 0; s < inst.Steps.Length; s++)
        {
            if (inst.Steps[s] is not { } h) continue;
            string step = rule.StepName(s);
            w.WriteNumber(step + "_ms", (h.Ts - start.Ts) / 1_000_000);
            w.WriteString(step + "_file", h.Source.Path);
            w.WriteNumber(step + "_line", h.Line);
            if (rule.KeepStepText) w.WriteString(step + "_raw", h.Raw ?? "");
        }
        for (int c = 0; c < inst.Captures.Length; c++)
        {
            if (inst.Captures[c] is { } v) w.WriteString(rule.CaptureName(c), v);
        }
        w.WriteEndObject();
        w.WriteEndObject();
    }

    private static void WriteSource(Utf8JsonWriter w, FileSource source)
    {
        w.WriteStartObject("source"u8);
        w.WriteString("archive"u8, source.Archive);
        w.WriteString("inner"u8, source.InnerArchive);
        w.WriteString("path"u8, source.Path);
        w.WriteString("terminal"u8, source.Terminal);
        w.WriteEndObject();
    }

    public static ReportStats WriteRows(string fbmdrConfig, RowContext row, IReadOnlyList<RuleInstance> instances, string? fbmdrLicensePath = null)
    {
        byte[] run = row.ToJson();
        var buffer = new ArrayBufferWriter<byte>();
        foreach (RuleInstance inst in instances)
        {
            using (var w = new Utf8JsonWriter(buffer, Options))
            {
                WriteRow(w, inst, run);
            }
            buffer.Write("\n"u8);
        }
        using FbmdrContext context = FbmdrContexts.Create(fbmdrConfig, fbmdrLicensePath);
        return context.ReportBuffer(buffer.WrittenSpan);
    }

    public static ReportStats WriteSummary(string fbmdrConfig, RowContext row, IReadOnlyList<RuleSummaryRow> rows, string? fbmdrLicensePath = null)
    {
        byte[] run = row.ToJson();
        var buffer = new ArrayBufferWriter<byte>();
        foreach (RuleSummaryRow r in rows)
        {
            using (var w = new Utf8JsonWriter(buffer, Options))
            {
                w.WriteStartObject();
                w.WritePropertyName("run"u8);
                w.WriteRawValue(run, skipInputValidation: true);
                w.WriteString("rule"u8, r.Rule);
                w.WriteString("outcome"u8, r.Outcome);
                w.WriteString("terminal"u8, r.Terminal);
                w.WriteString("day"u8, r.Day);
                w.WriteNumber("count"u8, r.Count);
                w.WriteNumber("dur_count"u8, r.DurCount);
                w.WriteNumber("dur_sum_ms"u8, r.DurSumMs);
                Optional(w, "dur_min_ms"u8, r.DurMinMs);
                Optional(w, "dur_max_ms"u8, r.DurMaxMs);
                Optional(w, "dur_p50_ms"u8, r.DurP50Ms);
                Optional(w, "dur_p95_ms"u8, r.DurP95Ms);
                Optional(w, "dur_p99_ms"u8, r.DurP99Ms);
                if (r.DurSketch is { } sk) w.WriteString("dur_sketch"u8, SketchJson(sk));
                else w.WriteNull("dur_sketch"u8);
                w.WriteNumber("first_ts"u8, r.FirstTs);
                w.WriteNumber("last_ts"u8, r.LastTs);
                w.WriteEndObject();
            }
            buffer.Write("\n"u8);
        }
        using FbmdrContext context = FbmdrContexts.Create(fbmdrConfig, fbmdrLicensePath);
        return context.ReportBuffer(buffer.WrittenSpan);
    }

    /// <summary>The sketch as compact JSON: <c>{"b":[…],"n":[…]}</c>.</summary>
    public static string SketchJson(RuleSketch sketch)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteStartArray("b"u8);
            foreach (int b in sketch.B) w.WriteNumberValue(b);
            w.WriteEndArray();
            w.WriteStartArray("n"u8);
            foreach (long n in sketch.N) w.WriteNumberValue(n);
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void Optional(Utf8JsonWriter w, ReadOnlySpan<byte> name, long? value)
    {
        if (value is { } v) w.WriteNumber(name, v);
        else w.WriteNull(name);
    }
}
