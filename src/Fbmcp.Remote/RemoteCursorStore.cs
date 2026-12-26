// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Pipeline;

namespace Fbmcp.Remote;

/// <summary>
/// Source cursors kept in fbmcp-c (docs/features/sources.md). A claim takes the source's read lease and renews it at
/// a third of its length while the run reads; saving the cursor ends the lease, and so does disposing an unsaved
/// claim. fbmcp-c is the only store: a local file could be ahead of it or behind it.
/// </summary>
public sealed class RemoteCursorStore(IRemoteApi api, TextWriter? log = null) : ISourceCursorStore
{
    private readonly IRemoteApi _api = api;
    private readonly TextWriter? _log = log;

    /// <summary>How long a cursor save waits for fbmcp-c to store the run's last rows (409), in all.</summary>
    internal TimeSpan SaveWait { get; init; } = TimeSpan.FromSeconds(30);

    public ISourceClaim Claim(string workflowId, string fingerprint, string runId)
    {
        SourceLease lease;
        try
        {
            lease = Wait(_api.TakeSourceLeaseAsync(workflowId, new SourceLeaseRequest { RunId = runId }, CancellationToken.None));
        }
        catch (RemoteApiException ex) when (ex.Status == 409)
        {
            throw new SourceBusyException($"another agent is reading this source; this read was skipped ({ex.Message})", ex);
        }
        catch (RemoteApiException ex)
        {
            throw new IOException($"the source's cursor could not be read from fbmcp-c: {ex.Message}", ex);
        }
        SourceCursorDocument? stored = lease.Cursor is { } c && c.Fingerprint == fingerprint ? c : null;
        return new RemoteClaim(this, workflowId, fingerprint, runId, stored, lease.LeaseSeconds);
    }

    private static T Wait<T>(Task<T> task) => task.GetAwaiter().GetResult();

    private static void Wait(Task task) => task.GetAwaiter().GetResult();

    private sealed class RemoteClaim : ISourceClaim
    {
        private readonly RemoteCursorStore _store;
        private readonly string _workflowId;
        private readonly string _fingerprint;
        private readonly string _runId;
        private readonly Timer _renew;
        private readonly object _gate = new();
        private bool _stopped;
        private bool _ended;

        public RemoteClaim(RemoteCursorStore store, string workflowId, string fingerprint, string runId, SourceCursorDocument? stored, int leaseSeconds)
        {
            _store = store;
            _workflowId = workflowId;
            _fingerprint = fingerprint;
            _runId = runId;
            Cursor = stored?.Cursor;
            SavedAt = stored?.SavedAt;
            TimeSpan every = TimeSpan.FromSeconds(Math.Max(10, leaseSeconds / 3));
            _renew = new Timer(_ => Renew(), null, every, every);
        }

        public string? Cursor { get; }

        public DateTimeOffset? SavedAt { get; }

        private void Renew()
        {
            // Under the gate: a renewal never runs after the lease was saved or released, or it would take it again.
            lock (_gate)
            {
                if (_stopped) return;
                try
                {
                    Wait(_store._api.TakeSourceLeaseAsync(_workflowId, new SourceLeaseRequest { RunId = _runId }, CancellationToken.None));
                }
                catch (Exception ex)
                {
                    // Never out of a timer callback. The save then finds the lease lost and keeps the old cursor.
                    _store._log?.WriteLine($"source {_workflowId} run {_runId}: the read lease was not renewed: {ex.Message}");
                }
            }
        }

        /// <summary>Stops renewing; waits for a renewal in flight.</summary>
        private void StopRenewing()
        {
            lock (_gate)
            {
                _stopped = true;
            }
            _renew.Change(Timeout.Infinite, Timeout.Infinite);
        }

        public string? Save(string cursor, long? rows)
        {
            StopRenewing();
            var save = new SourceCursorSave { RunId = _runId, Fingerprint = _fingerprint, Cursor = cursor, Rows = rows };
            DateTimeOffset until = DateTimeOffset.UtcNow + _store.SaveWait;
            TimeSpan delay = TimeSpan.FromMilliseconds(100);
            try
            {
                while (true)
                {
                    if (Wait(_store._api.SaveSourceCursorAsync(_workflowId, save, CancellationToken.None)))
                    {
                        _ended = true;
                        return null;
                    }
                    // 409: the run's last rows may still be in fbmcp-c's transaction.
                    if (DateTimeOffset.UtcNow + delay > until)
                    {
                        return "fbmcp-c has not stored every row of the run";
                    }
                    Thread.Sleep(delay);
                    delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 5000));
                }
            }
            catch (RemoteApiException ex) when (ex.Status == 412)
            {
                _ended = true; // Another read holds the source now.
                return "the run lost the source's read lease";
            }
            catch (RemoteApiException ex)
            {
                return ex.Message;
            }
        }

        public void Dispose()
        {
            StopRenewing();
            _renew.Dispose();
            if (_ended)
            {
                return;
            }
            _ended = true;
            try
            {
                Wait(_store._api.ReleaseSourceLeaseAsync(_workflowId, _runId, CancellationToken.None));
            }
            catch (RemoteApiException ex)
            {
                // The lease ends on its own.
                _store._log?.WriteLine($"source {_workflowId} run {_runId}: the read lease was not released: {ex.Message}");
            }
        }
    }
}
