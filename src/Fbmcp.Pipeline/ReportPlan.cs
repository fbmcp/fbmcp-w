// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Config.Model;
using Fbmcp.Config.Native;
using Fbmcp.Pipeline.Rules;
using Fbmdr;

namespace Fbmcp.Pipeline;

/// <summary>
/// Where a run's records go and what is counted on the way: the sink with its destinations, the summary, the
/// categories, the rules and the measures. The same for every input: archives and files (<see cref="WorkflowRunner"/>)
/// and sources (<see cref="SourceRunner"/>).
/// </summary>
internal sealed class ReportPlan : IDisposable
{
    private readonly WorkflowConfig _workflow;
    private readonly RunRequest _request;
    private readonly RowContext _row;
    private readonly string? _summaryConfig;
    private readonly string? _categoriesConfig;
    private readonly string? _ruleRowsConfig;
    private readonly string? _ruleSummaryConfig;
    private readonly Segments.SegmentTarget? _segmentTarget;
    private readonly OutputLocks _locks;

    public ReportPlan(WorkflowConfig workflow, RunRequest request, RowContext row, List<string> warnings)
    {
        _workflow = workflow;
        _request = request;
        _row = row;
        DeriveEngine? deriveEngine = workflow.Derive is { Count: > 0 } deriveCfg ? new DeriveEngine(deriveCfg, workflow.Parse) : null;
        IReadOnlyList<string> reportAttrs = ReportColumns.Attributes(workflow.Report);
        IReadOnlyList<string>? derivedNames = deriveEngine?.Names;
        string fbmdrConfig = NativeMapping.ToFbmdrConfig(workflow.Report, request.Workflow.ResolvePath, standardColumns: true, derivedNames);
        // Rows for fbmcp-c travel as segments; fbmdr keeps the other destinations (docs/features/segments.md).
        if (request.ReportRun && request.Sandbox is null) RunReport = Segments.SegmentRoute.Runs(fbmdrConfig);
        (Segments.SegmentTarget? segmentTarget, string? otherReporters) = Segments.SegmentRoute.Split(fbmdrConfig);
        _segmentTarget = segmentTarget;
        _summaryConfig = ReportColumns.SummaryFbmdrConfig(workflow, request.Workflow.ResolvePath);
        _categoriesConfig = ReportColumns.CategoriesFbmdrConfig(workflow, request.Workflow.ResolvePath);
        if (otherReporters is not null) CreateOutputFolders(otherReporters);
        if (_summaryConfig is not null) CreateOutputFolders(_summaryConfig);
        if (_categoriesConfig is not null) CreateOutputFolders(_categoriesConfig);
        _ruleRowsConfig = ReportColumns.RuleRowsFbmdrConfig(workflow, request.Workflow.ResolvePath);
        _ruleSummaryConfig = ReportColumns.RuleSummaryFbmdrConfig(workflow, request.Workflow.ResolvePath);
        if (_ruleRowsConfig is not null) CreateOutputFolders(_ruleRowsConfig);
        if (_ruleSummaryConfig is not null) CreateOutputFolders(_ruleSummaryConfig);
        _locks = OutputLocks.Acquire([otherReporters, _summaryConfig, _categoriesConfig, _ruleRowsConfig, _ruleSummaryConfig]);
        try
        {
            Aggregator = new SummaryAggregator(workflow.Summary.GroupBy);
            Categories = new CategoryAggregator(workflow.Categories.Entries);
            RuleCollector = workflow.Rules is { Entries.Count: > 0 } ruleConfig ? new RuleCollector(ruleConfig) : null;
            IReadOnlyList<string> allAttrs = [.. reportAttrs, .. (derivedNames ?? []), .. Categories.Names];
            // Measures go to fbmcp-c next to the segments; the sandbox sends nothing (docs/features/measures.md).
            Measures.MeasureAggregator? measures = request.Sandbox is null
                ? Measures.MeasureAggregator.For(workflow.Dataset, allAttrs) : null;
            if (measures is not null && segmentTarget is null)
            {
                if (Segments.SegmentRoute.Runs(fbmdrConfig) is not null)
                    warnings.Add("dataset measures are not sent: they travel with segments, and FBMCP_SEGMENTS=0 turns segments off");
                measures = null;
            }
            Sink = new ReportSink(otherReporters, workflow.Bridge, row, Aggregator, segmentTarget,
                reportAttrs, Categories, request.FbmdrLicensePath, RuleCollector,
                request.Sandbox?.Explain, measures, deriveEngine,
                workflow.Parse.DecimalComma());
        }
        catch
        {
            _locks.Dispose();
            throw;
        }
    }

    public ReportSink Sink { get; }
    public SummaryAggregator Aggregator { get; }
    public CategoryAggregator Categories { get; }
    public RuleCollector? RuleCollector { get; }

    /// <summary>Where the finished run goes (docs/features/run-report.md), or null.</summary>
    public Segments.SegmentTarget? RunReport { get; }

    /// <summary>
    /// Ends the input: waits for every destination, then writes the summary, the categories and the rules. Seed the
    /// summary groups first (<see cref="SummaryAggregator.Seed"/>), so "nothing found" differs from "not checked".
    /// </summary>
    public ReportOutputs Finish(Action<SummaryAggregator> seed, List<string> warnings)
    {
        ReportStats stats = Sink.Complete();
        foreach (string d in Sink.UniqueDimensions)
        {
            warnings.Add($"dataset.fields.{d}: almost every row has its own value, so its breakdown has a group per row; is it an id?");
        }
        warnings.AddRange(Sink.DecimalWarnings);
        warnings.AddRange(Sink.DeriveWarnings);
        seed(Aggregator);
        IReadOnlyList<SummaryRow> summary = Aggregator.Rows();
        IReadOnlyList<CategoryRow> categories = Categories.Rows();
        ReportResult? summaryReport = _summaryConfig is null ? null
            : WorkflowRunner.ToReportResult(SummaryReport.Write(_summaryConfig, _row, summary, _request.FbmdrLicensePath));
        ReportResult? categoriesReport = _categoriesConfig is null ? null
            : WorkflowRunner.ToReportResult(CategoryReport.Write(_categoriesConfig, _row, categories, _request.FbmdrLicensePath));
        RulesResult? rules = null;
        if (RuleCollector is not null)
        {
            // Rules see every step line only now: instances never span runs (docs/features/rules.md).
            RuleOutputs ruleOutputs = RuleOutputs.Evaluate(RuleCollector);
            rules = new RulesResult
            {
                Rules = ruleOutputs.Counters,
                Summary = ruleOutputs.Summary,
                RowsReport = _ruleRowsConfig is null ? null
                    : WorkflowRunner.ToReportResult(RuleReport.WriteRows(_ruleRowsConfig, _row, ruleOutputs.Instances, _request.FbmdrLicensePath)),
                SummaryReport = _ruleSummaryConfig is null ? null
                    : WorkflowRunner.ToReportResult(RuleReport.WriteSummary(_ruleSummaryConfig, _row, ruleOutputs.Summary, _request.FbmdrLicensePath)),
                // Rule rows go to fbmcp-c with the match rows, as rule segments (docs/features/rules.md).
                Segments = _segmentTarget is null || ruleOutputs.Instances.Count == 0 ? null
                    : WorkflowRunner.ToReporterResult("fbmcp-c rule segments",
                        Segments.RuleSegmentEncoder.Send(_segmentTarget, _row, ruleOutputs.Instances, _workflow.Parse.DecimalComma())),
            };
        }
        return new ReportOutputs(stats, WorkflowRunner.ToReportResult(stats), summary, categories, summaryReport, categoriesReport, rules);
    }

    public void Dispose()
    {
        Sink.Dispose();
        _locks.Dispose();
    }

    /// <summary>fbmdr does not create folders for its output files.</summary>
    private static void CreateOutputFolders(string fbmdrConfig)
    {
        if (JsonNode.Parse(fbmdrConfig)?["reporters"] is not JsonArray reporters) return;
        foreach (JsonObject reporter in reporters.OfType<JsonObject>())
        {
            foreach (string key in new[] { "path", "dead_letter_path" })
            {
                if (reporter[key] is JsonValue v && v.TryGetValue(out string? p) && Path.IsPathFullyQualified(p)
                    && Path.GetDirectoryName(p) is { Length: > 0 } dir)
                {
                    Directory.CreateDirectory(dir);
                }
            }
        }
    }
}

/// <summary>What <see cref="ReportPlan.Finish"/> wrote.</summary>
internal sealed record ReportOutputs(
    ReportStats Stats,
    ReportResult Report,
    IReadOnlyList<SummaryRow> Summary,
    IReadOnlyList<CategoryRow> Categories,
    ReportResult? SummaryReport,
    ReportResult? CategoriesReport,
    RulesResult? Rules);
