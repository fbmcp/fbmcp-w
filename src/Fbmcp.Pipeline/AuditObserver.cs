// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Audit;

namespace Fbmcp.Pipeline;

/// <summary>
/// Records a run's events in the audit trail (docs/plan.md, 7). Per-file results go to the
/// run's own file list; when the run finishes, that list's hash goes into the main trail
/// (a <c>run.files</c> entry), then <c>run.finished</c>. If the trail cannot be written, the
/// exception stops the run.
/// </summary>
public sealed class AuditObserver : IRunObserver, IDisposable
{
    private readonly AuditTrail _trail;
    private readonly string? _actor;
    private readonly object _gate = new();
    private RunFileWriter? _files;

    /// <param name="actor">Who started the run, if not the trail's actor (for example a remote caller).</param>
    public AuditObserver(AuditTrail trail, string? actor = null)
    {
        _trail = trail;
        _actor = actor;
    }

    public void OnEvent(RunEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        lock (_gate)
        {
            if (e.Type == RunEventTypes.FileFinished)
            {
                _files ??= _trail.OpenRunFile(e.RunId);
                _files.Append(e.Data);
                return;
            }
            if (e.Type == RunEventTypes.RunFinished)
            {
                _files ??= _trail.OpenRunFile(e.RunId);
                long lines = _files.Lines;
                string sha = _files.Close();
                _trail.Append(AuditVerifier.RunFilesType, new JsonObject
                {
                    ["file"] = _files.RelativePath,
                    ["sha256"] = sha,
                    ["lines"] = lines,
                }, e.RunId, _actor);
            }
            _trail.Append(e.Type, e.Data, e.RunId, _actor);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _files?.Dispose();
        }
    }
}
