// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Config.Model;
using Fbmcp.Pipeline.Measures;

namespace Fbmcp.Pipeline.Tests;

/// <summary>Dataset measures (docs/features/measures.md). The sketch JSON here is also asserted by fbmcp-c's copy.</summary>
public sealed class MeasureTests
{
    /// <summary>1..65, 0, -1 and -100 in buckets.</summary>
    internal const string BucketedJson =
        """{"b":[0,35,55,70,81,90,98,105,110,116,121,125,129,133,136,140,143,145,148,151,153,156,158,160,162,164,166,168,170,171,173,175,176,178,179,180,182,183,185,186,187,188,189,191,192,193,194,195,196,197,198,199,200,201,202,203,204,205,206,207,208,209,210],"n":[1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,2,1,1,1,1,2],"nb":[0,232],"nn":[1,1],"z":1}""";

    private static ValueSketch Of(params double[] values)
    {
        var s = new ValueSketch();
        foreach (double v in values) s.Add(v);
        return s;
    }

    private static double[] Range(int from, int count) => [.. Enumerable.Range(from, count).Select(i => (double)i)];

    [Fact]
    public void A_sketch_is_exact_up_to_64_values()
    {
        ValueSketch s = Of(3, 1.5, 3, -2, 0, -0.0);
        Assert.True(s.IsExact);
        Assert.Equal("""{"v":[-2,0,1.5,3],"n":[1,2,1,2]}""", s.ToJson());
        Assert.Equal(0, s.Quantile(0.5));
        Assert.Equal(3, s.Quantile(1));
        Assert.Equal(-2, s.Quantile(0));
        Assert.True(Of(Range(1, 64)).IsExact);
    }

    [Fact]
    public void A_sketch_switches_to_buckets_past_64_values()
    {
        ValueSketch s = Of([.. Range(1, 65), 0, -1, -100]);
        Assert.False(s.IsExact);
        Assert.Equal(68, s.Count);
        // Fixed bytes: fbmcp-c's MeasureSketchTests asserts the same JSON.
        Assert.Equal(BucketedJson, s.ToJson());
    }

    [Fact]
    public void Bucket_values_are_within_one_percent()
    {
        foreach (double v in new[] { 0.001, 0.5, 1, 7, 99.5, 12345.678, 1e12 })
        {
            double b = ValueSketch.BucketValue(ValueSketch.Bucket(v));
            Assert.InRange(Math.Abs(b - v) / v, 0, 0.01);
        }
    }

    [Fact]
    public void Merging_exact_sketches_stays_exact_while_it_can()
    {
        ValueSketch a = Of(1, 2, 2), b = Of(2, 3);
        a.Merge(b);
        Assert.Equal("""{"v":[1,2,3],"n":[1,3,1]}""", a.ToJson());

        ValueSketch c = Of(Range(0, 40)), d = Of(Range(40, 40));
        c.Merge(d);
        Assert.False(c.IsExact);
        Assert.Equal(Of(Range(0, 80)).ToJson(), c.ToJson());
    }

    [Fact]
    public void Merging_bucketed_sketches_adds_counts_in_any_order()
    {
        ValueSketch exact = Of(5, -5), bucketed = Of(Range(1, 100));
        ValueSketch left = Of(5, -5);
        left.Merge(bucketed);
        ValueSketch right = Of(Range(1, 100));
        right.Merge(exact);
        Assert.Equal(left.ToJson(), right.ToJson());
        Assert.Equal(102, left.Count);
        Assert.Equal(Of([.. Range(1, 100), 5, -5]).ToJson(), left.ToJson());

        ValueSketch x = Of(Range(1, 100)), y = Of(Range(50, 100));
        x.Merge(y);
        Assert.Equal(Of([.. Range(1, 100), .. Range(50, 100)]).ToJson(), x.ToJson());
    }

    [Fact]
    public void Groups_are_per_day_dimension_value_and_every_row()
    {
        var m = new MeasureAggregator(["grade"], ["subject"]);
        Add(m, "2026-12-01", "School A", "Math", "8");
        Add(m, "2026-12-01", "School A", "Math", "6");
        Add(m, "2026-12-01", "School B", "Art", "n/a");
        Add(m, "", "School B", "Art", null);
        List<MeasureRow> rows = m.Drain();

        MeasureRow all = rows.Single(r => r is { Day: "2026-12-01", Dimension: "", Measure: "grade" });
        Assert.Equal((2L, 1L, 14.0, 6.0, 8.0), (all.N, all.Invalid, all.Sum, all.Min!.Value, all.Max!.Value));
        Assert.Equal(3, rows.Single(r => r is { Day: "2026-12-01", Dimension: "", Measure: "" }).N);
        Assert.Equal(1, rows.Single(r => r is { Day: "", Dimension: "", Measure: "" }).N);
        Assert.Equal(2, rows.Single(r => r is { Day: "2026-12-01", Dimension: "subject", Value: "Math", Measure: "grade" }).N);
        MeasureRow art = rows.Single(r => r is { Day: "2026-12-01", Dimension: "subject", Value: "Art", Measure: "grade" });
        Assert.Equal((0L, 1L), (art.N, art.Invalid));
        Assert.Null(art.Sketch);
        Assert.Equal(2, rows.Single(r => r is { Day: "2026-12-01", Dimension: MeasureAggregator.Source, Value: "School A", Measure: "" }).N);
        // A row without the measure adds no grade row to its groups.
        Assert.DoesNotContain(rows, r => r is { Day: "", Measure: "grade" });
        Assert.Empty(m.Drain());
    }

    [Fact]
    public void Groups_are_flushed_past_the_limit_and_nothing_is_capped()
    {
        var flushed = new List<MeasureRow>();
        var m = new MeasureAggregator(["grade"], ["student"]) { FlushBytes = 100_000, OnFlush = flushed.AddRange };
        for (int i = 0; i < 5000; i++) Add(m, "2026-12-01", "S", "student-" + i, "1");
        m.Flush();
        Assert.Equal(5000, flushed.Count(r => r is { Dimension: "student", Measure: "" }));
        Assert.Equal(5000, flushed.Where(r => r is { Dimension: "", Measure: "" }).Sum(r => r.N));
        Assert.Equal(["student"], m.UniqueDimensions());
    }

    [Fact]
    public void Groups_with_many_different_numbers_are_flushed_sooner()
    {
        int Flushes(Func<int, double> number)
        {
            int flushes = 0;
            var m = new MeasureAggregator(["amount"], ["terminal"]) { FlushBytes = 300_000, OnFlush = _ => flushes++ };
            for (int i = 0; i < 20_000; i++) Add(m, "2026-12-01", "S", "T" + (i % 50), number(i).ToString(System.Globalization.CultureInfo.InvariantCulture));
            Assert.InRange(m.HeldBytes, 0, 300_000);
            return flushes;
        }
        // The same 50 groups: few distinct numbers fit; thousands of distinct amounts fill the budget.
        Assert.Equal(0, Flushes(i => i % 5));
        Assert.True(Flushes(i => 1 + i * 1.37) > 0);
    }

    [Fact]
    public void A_dimension_with_few_values_is_not_called_an_id()
    {
        var m = new MeasureAggregator([], ["subject"]);
        for (int i = 0; i < 5000; i++) Add(m, "", "S", "subject-" + (i % 7), null, measures: 0);
        Assert.Empty(m.UniqueDimensions());
    }

    [Fact]
    public void Only_dataset_measures_and_dimensions_in_the_report_are_used()
    {
        var d = new DatasetConfig
        {
            Fields = new() { ["grade"] = FieldRole.Measure, ["subject"] = FieldRole.Dimension, ["name"] = FieldRole.Personal, ["gone"] = FieldRole.Dimension },
        };
        MeasureAggregator m = MeasureAggregator.For(d, ["grade", "subject", "name"])!;
        Assert.Equal(["grade"], m.Measures);
        Assert.Equal(["subject"], m.Dimensions);
        Assert.Null(MeasureAggregator.For(new DatasetConfig { Fields = new() { ["name"] = FieldRole.Personal } }, ["name"]));
        Assert.Null(MeasureAggregator.For(null, ["grade"]));

        // The subject is added up like a dimension, even with role id, but never when it is personal.
        var s = d with { Fields = new(d.Fields) { ["student_id"] = FieldRole.Id }, Subject = new DatasetSubjectConfig { Field = "student_id", Label = "Student" } };
        Assert.Equal(["student_id", "subject"], MeasureAggregator.For(s, ["grade", "subject", "student_id"])!.Dimensions);
        Assert.Equal(["subject"], MeasureAggregator.For(s with { Subject = new DatasetSubjectConfig { Field = "name", Label = "x" } }, ["grade", "subject", "name"])!.Dimensions);
    }

    [Fact]
    public void The_request_body_carries_the_run_on_every_row()
    {
        var run = new RowContext { RunId = "01JRUN", Instance = "agent", Workflow = "wf", Revision = 3, ConfigHash = "h", CycleId = "" };
        MeasureRow[] rows =
        [
            new("2026-12-01", "", "", "", 4, 0, 0, null, null, null),
            new("2026-12-01", "subject", "Math", "grade", 2, 1, 14, 6, 8, Of(6, 8)),
        ];
        JsonObject body = JsonNode.Parse(MeasureSender.Body(7, run, rows, 0, 2))!.AsObject();
        Assert.Equal(7, (long)body["request"]!);
        JsonObject count = body["rows"]![0]!.AsObject(), grade = body["rows"]![1]!.AsObject();
        Assert.Equal("01JRUN", (string?)count["run_id"]);
        Assert.Equal(3, (long)count["workflow_revision"]!);
        Assert.Null(count["sum"]);
        Assert.Equal("""{"v":[6,8],"n":[1,1]}""", grade["sketch"]!.ToJsonString());
        Assert.Equal(1, (long)grade["invalid"]!);
    }

    private static void Add(MeasureAggregator m, string day, string source, string? dim, string? grade, int measures = 1)
    {
        MeasureAggregator.Cell[] cells = new MeasureAggregator.Cell[measures];
        double[] numbers = new double[measures];
        if (measures > 0 && grade is not null)
        {
            bool ok = double.TryParse(grade, System.Globalization.CultureInfo.InvariantCulture, out numbers[0]);
            cells[0] = ok ? MeasureAggregator.Cell.Number : MeasureAggregator.Cell.Invalid;
        }
        m.Add(day, source, [dim], cells, numbers);
    }
}
