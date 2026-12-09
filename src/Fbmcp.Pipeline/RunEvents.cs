// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;

namespace Fbmcp.Pipeline;

/// <summary>Event types a run emits. The audit trail (phase 4) records them.</summary>
public static class RunEventTypes
{
    public const string RunStarted = "run.started";
    public const string ArchiveChecked = "archive.checked";
    public const string TerminalResolved = "terminal.resolved";
    public const string StageStarted = "stage.started";
    public const string StageFinished = "stage.finished";
    public const string FileFinished = "file.finished";
    public const string RunFinished = "run.finished";

    /// <summary>A snapshot run told fbmcp-c to keep it (commit) or drop it (abort) (docs/features/datasets.md).</summary>
    public const string SnapshotEnded = "snapshot.ended";

    /// <summary>A run not started from a work item reported its result to fbmcp-c; <c>error</c> is set when that failed (docs/features/run-report.md).</summary>
    public const string RunReported = "run.reported";
}

/// <summary>One thing that happened in a run. <see cref="Data"/> never holds secrets.</summary>
public sealed record RunEvent(string Type, string RunId, DateTimeOffset Time, JsonObject Data);

/// <summary>Gets the events of a run. Implementations must be thread-safe.</summary>
public interface IRunObserver
{
    void OnEvent(RunEvent e);
}

/// <summary>Collects events in memory. For tests and small tools.</summary>
public sealed class CollectingObserver : IRunObserver
{
    private readonly List<RunEvent> _events = [];

    public IReadOnlyList<RunEvent> Events
    {
        get
        {
            lock (_events)
            {
                return [.. _events];
            }
        }
    }

    public void OnEvent(RunEvent e)
    {
        lock (_events)
        {
            _events.Add(e);
        }
    }
}
