// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmp;

namespace Fbmcp.Pipeline.Sandbox;

/// <summary>
/// Gets every record of an fbmp explain session from <see cref="ReportSink"/> and keeps a verdict per line: matched,
/// kept only for a rule step, not matched (with the condition that rejected it), or malformed. Keeps at most
/// <see cref="MaxLines"/> lines in detail; the counters cover all of them. fbmp delivers at most
/// <see cref="MaxRecords"/> records (the session's record limit). Sandbox only.
/// </summary>
internal sealed class ExplainCollector
{
    /// <summary>Longest line text kept, in characters.</summary>
    public const int MaxText = 2000;

    private readonly object _gate = new();
    private readonly List<SandboxLine> _lines = [];
    private FilterExplainer? _explainer;
    private IReadOnlyList<string> _stepNames = [];
    private long _total, _matched, _stepOnly, _notMatched, _malformed;

    public ExplainCollector(int maxLines, int maxRecords = 0)
    {
        MaxLines = Math.Max(0, maxLines);
        MaxRecords = Math.Max(0, maxRecords);
    }

    public int MaxLines { get; }

    /// <summary>The records fbmp delivers at most (0: no limit).</summary>
    public int MaxRecords { get; }

    /// <summary>Called by the runner once the session is built.</summary>
    /// <param name="stepNames">The name of tag <c>k</c> (mask bit <c>k + 1</c>), e.g. <c>login › start</c>.</param>
    public void Bind(FilterExplainer explainer, IReadOnlyList<string> stepNames)
    {
        _explainer = explainer;
        _stepNames = stepNames;
    }

    public void Add(IReadOnlyList<FbmpBatchView> batches, FileSource source)
    {
        FilterExplainer explainer = _explainer ?? throw new InvalidOperationException("Bind first.");
        lock (_gate)
        {
            for (int b = 0; b < batches.Count; b++)
            {
                FbmpBatchView batch = batches[b];
                int n = batch.Count;
                for (int i = 0; i < n; i++)
                {
                    _total++;
                    ulong mask = batch.TagMask(i);
                    string verdict;
                    ExplainCondition? failed = null;
                    if ((batch.Flags(i) & 1) != 0 && mask == 0)
                    {
                        verdict = SandboxVerdicts.Malformed;
                        _malformed++;
                    }
                    else if ((mask & 1) != 0)
                    {
                        verdict = SandboxVerdicts.Matched;
                        _matched++;
                    }
                    else
                    {
                        int row = i;
                        failed = explainer.FirstFailure(k => batch.ProbePassed(row, k));
                        if (mask != 0)
                        {
                            verdict = SandboxVerdicts.StepOnly;
                            _stepOnly++;
                        }
                        else
                        {
                            verdict = SandboxVerdicts.NotMatched;
                            _notMatched++;
                        }
                    }
                    if (_lines.Count >= MaxLines)
                    {
                        continue;
                    }
                    var steps = new List<string>();
                    for (int k = 0; k < _stepNames.Count && k < 63; k++)
                    {
                        if (((mask >> (k + 1)) & 1) != 0)
                        {
                            steps.Add(_stepNames[k]);
                        }
                    }
                    string text = System.Text.Encoding.UTF8.GetString(batch.Raw(i));
                    _lines.Add(new SandboxLine
                    {
                        File = source.Path,
                        InnerArchive = source.InnerArchive.Length > 0 ? source.InnerArchive : null,
                        Line = batch.LineNumber(i),
                        Text = text.Length > MaxText ? text[..MaxText] : text,
                        TextTruncated = text.Length > MaxText,
                        Verdict = verdict,
                        FailedCondition = failed?.Index,
                        RuleSteps = steps,
                    });
                }
            }
        }
    }

    /// <param name="recordsSeen">The records fbmp read, over all files: more than were delivered when it stopped.</param>
    /// <param name="filesNotRead">Files that were not read because fbmp stopped.</param>
    public SandboxLines Result(long recordsSeen = 0, int filesNotRead = 0)
    {
        lock (_gate)
        {
            return new SandboxLines
            {
                Limited = MaxRecords > 0 && _total >= MaxRecords && (recordsSeen > _total || filesNotRead > 0),
                MaxRecords = MaxRecords,
                Total = _total,
                Matched = _matched,
                StepOnly = _stepOnly,
                NotMatched = _notMatched,
                Malformed = _malformed,
                Truncated = _total > _lines.Count,
                Conditions = _explainer?.Conditions ?? [],
                Lines = [.. _lines],
            };
        }
    }
}

/// <summary>The verdict of a sandbox line.</summary>
public static class SandboxVerdicts
{
    /// <summary>Passed <c>parse.filter</c>: a row.</summary>
    public const string Matched = "matched";

    /// <summary>Failed the filter but matched a rule step: used by the rules, not a row.</summary>
    public const string StepOnly = "stepOnly";

    /// <summary>Failed the filter and every rule step.</summary>
    public const string NotMatched = "notMatched";

    /// <summary>The parser could not read it.</summary>
    public const string Malformed = "malformed";
}

/// <summary>Every input line's verdict (the first <c>MaxLines</c> in detail) and the filter's conditions.</summary>
public sealed record SandboxLines
{
    public long Total { get; init; }
    public long Matched { get; init; }
    public long StepOnly { get; init; }
    public long NotMatched { get; init; }
    public long Malformed { get; init; }

    /// <summary>True when <see cref="Lines"/> holds fewer lines than <see cref="Total"/>.</summary>
    public bool Truncated { get; init; }

    /// <summary>
    /// True when the input had more than <see cref="MaxRecords"/> records: only the first ones were read, and every
    /// counter, row and flow is about them.
    /// </summary>
    public bool Limited { get; init; }

    /// <summary>The sandbox's record limit (0: none).</summary>
    public int MaxRecords { get; init; }

    /// <summary>The conditions and groups of <c>parse.filter</c>; <see cref="SandboxLine.FailedCondition"/> indexes it.</summary>
    public IReadOnlyList<ExplainCondition> Conditions { get; init; } = [];

    public IReadOnlyList<SandboxLine> Lines { get; init; } = [];
}

public sealed record SandboxLine
{
    /// <summary>The file's path inside its archive.</summary>
    public string File { get; init; } = "";
    public string? InnerArchive { get; init; }
    public ulong Line { get; init; }
    public string Text { get; init; } = "";
    public bool TextTruncated { get; init; }

    /// <summary>One of <see cref="SandboxVerdicts"/>.</summary>
    public string Verdict { get; init; } = "";

    /// <summary>The condition that rejected the line (index into <see cref="SandboxLines.Conditions"/>), or null.</summary>
    public int? FailedCondition { get; init; }

    /// <summary>The rule steps the line matched, as <c>rule › step</c>.</summary>
    public IReadOnlyList<string> RuleSteps { get; init; } = [];
}
