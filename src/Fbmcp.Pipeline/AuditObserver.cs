// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Audit;

namespace Fbmcp.Pipeline;

/// <summary>
/// Records a run's events in the audit trail (docs/features/audit-trail.md). Per-file results go to the
/// run's own file list; when the run finishes, that list's hash goes into the main trail
/// (a <c>run.files</c> entry), then <c>run.finished</c>. If the trail cannot be written, the
/// exception stops the run. One observer can follow several runs (a cycle): each has its own file list.
/// </summary>
public sealed class AuditObserver : IRunObserver, IDisposable
{
    private readonly AuditTrail _trail;
    private readonly string? _actor;
    private readonly object _gate = new();
    private readonly Dictionary<string, RunFileWriter> _files = new(StringComparer.Ordinal);

    /// <param name="actor">Who started the run, if not the trail's actor (for example a remote caller).</param>
    public AuditObserver(AuditTrail trail, string? actor = null)
    {
        _trail = trail;
        _actor = actor;
    }

    public void OnEvent(RunEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        // CPU and memory readings are telemetry for the portal, every few seconds: not facts to keep in a signed trail.
        if (e.Type == ResourceSampler.EventType) return;
        lock (_gate)
        {
            if (e.Type == RunEventTypes.FileFinished)
            {
                Files(e.RunId).Append(e.Data);
                return;
            }
            if (e.Type == RunEventTypes.RunFinished)
            {
                RunFileWriter files = Files(e.RunId);
                long lines = files.Lines;
                string sha = files.Close();
                files.Dispose();
                _files.Remove(e.RunId);
                _trail.Append(AuditVerifier.RunFilesType, new JsonObject
                {
                    ["file"] = files.RelativePath,
                    ["sha256"] = sha,
                    ["lines"] = lines,
                }, e.RunId, _actor);
            }
            _trail.Append(e.Type, e.Data, e.RunId, _actor);
        }
    }

    private RunFileWriter Files(string runId)
    {
        if (!_files.TryGetValue(runId, out RunFileWriter? files))
        {
            files = _trail.OpenRunFile(runId);
            _files[runId] = files;
        }
        return files;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (RunFileWriter f in _files.Values)
            {
                f.Dispose();
            }
            _files.Clear();
        }
    }
}
