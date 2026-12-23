// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using Fbmcp.Audit;
using Fbmcp.Config.Licensing;
using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;
using Fbmcp.Config.Store;
using Fbmcp.Config.Validation;

namespace Fbmcp.Pipeline;

/// <summary>
/// Reads each workflow source on its schedule (<c>source.schedule.intervalSec</c>, docs/features/sources.md). Apart
/// from cycles: a source has no archives to back up. Each read takes a run slot; a source is never read twice at once.
/// </summary>
public sealed class SourceScheduler
{
    public const string Actor = "schedule";

    /// <summary>How often the workflows are looked at. A schedule is at least a minute.</summary>
    public static readonly TimeSpan Tick = TimeSpan.FromSeconds(15);

    private readonly LoadedConfig<InstanceConfig> _instance;
    private readonly IReadOnlyDictionary<string, string> _environment;
    private readonly AuditTrail _trail;
    private readonly Func<LoadedConfig<WorkflowConfig>, IReadOnlyList<ConfigIssue>>? _nativeCheck;
    private readonly TextWriter? _log;
    private readonly Func<RunRequest, RunRequest>? _adjust;
    private readonly Dictionary<string, DateTimeOffset> _next = new(StringComparer.Ordinal);
    private readonly HashSet<string> _running = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    /// <param name="adjust">Changes each request before it runs, for example the agent's cursor store.</param>
    public SourceScheduler(
        LoadedConfig<InstanceConfig> instance, IReadOnlyDictionary<string, string> environment, AuditTrail trail,
        Func<LoadedConfig<WorkflowConfig>, IReadOnlyList<ConfigIssue>>? nativeCheck, TextWriter? log,
        Func<RunRequest, RunRequest>? adjust = null)
    {
        ArgumentNullException.ThrowIfNull(instance);
        _instance = instance;
        _environment = environment;
        _trail = trail;
        _nativeCheck = nativeCheck;
        _log = log;
        _adjust = adjust;
    }

    /// <summary>A run request for a source workflow, with the instance's settings.</summary>
    public static RunRequest Request(
        LoadedConfig<InstanceConfig> instance, LoadedConfig<WorkflowConfig> workflow, long? revision, IRunObserver? observer)
    {
        ArgumentNullException.ThrowIfNull(instance);
        InstanceConfig r = instance.Resolved!;
        return new RunRequest
        {
            Workflow = workflow,
            Archives = [],
            Revision = revision,
            WorkDir = instance.ResolvePath(r.Runtime.WorkDir),
            AllowedInputRoots = CycleService.AllowedRoots(instance),
            Observer = observer,
            InstanceId = r.InstanceId!,
            BackupDir = instance.ResolvePath(r.Backup.Dir),
            FbmeLicensePath = LicenseResolver.ResolveFbmeLicensePath(instance),
            FbmpLicensePath = LicenseResolver.ResolveFbmpLicensePath(instance),
            FbmdrLicensePath = LicenseResolver.ResolveFbmdrLicensePath(instance),
            FbmaLicensePath = LicenseResolver.ResolveFbmaLicensePath(instance),
            FbmqLicensePath = LicenseResolver.ResolveFbmqLicensePath(instance),
            Runtime = r.Runtime,
            Api = ApiCredential.From(instance),
            ReportRun = true,
        };
    }

    /// <summary>Looks at the workflows every <see cref="Tick"/> and starts the reads that are due, until <paramref name="ct"/> is cancelled.</summary>
    public async Task RunAsync(SemaphoreSlim? slots, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Tick);
        var reads = new List<Task>();
        try
        {
            do
            {
                foreach (Task done in reads.Where(t => t.IsFaulted))
                {
                    // Only a failing audit trail gets here (ReadAsync logs the rest): it stops the service.
                    done.GetAwaiter().GetResult();
                }
                reads.RemoveAll(t => t.IsCompleted);
                IReadOnlyList<LoadedConfig<WorkflowConfig>> due;
                try
                {
                    due = Due(DateTimeOffset.UtcNow);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log($"sources not checked: {ex.Message}");
                    due = [];
                }
                foreach (LoadedConfig<WorkflowConfig> wf in due)
                {
                    reads.Add(ReadAsync(wf, slots, ct));
                }
            }
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping: the reads see the same token.
        }
        await Task.WhenAll(reads).ConfigureAwait(false);
    }

    /// <summary>The scheduled source workflows whose next read is due, marked as running.</summary>
    internal IReadOnlyList<LoadedConfig<WorkflowConfig>> Due(DateTimeOffset now)
    {
        var store = new WorkflowStore(_instance.ResolvePath(_instance.Resolved!.WorkflowsDir));
        var due = new List<LoadedConfig<WorkflowConfig>>();
        foreach (string id in store.ListIds())
        {
            LoadedConfig<WorkflowConfig> wf = store.Load(id, new LoadOptions { Environment = _environment });
            if (wf.Config?.Source?.Schedule is not { IntervalSec: > 0 })
            {
                continue;
            }
            lock (_gate)
            {
                if (_running.Contains(id) || (_next.TryGetValue(id, out DateTimeOffset next) && next > now))
                {
                    continue;
                }
                _running.Add(id);
            }
            due.Add(wf);
        }
        return due;
    }

    private async Task ReadAsync(LoadedConfig<WorkflowConfig> wf, SemaphoreSlim? slots, CancellationToken ct)
    {
        string id = wf.Config!.Id;
        int interval = wf.Config.Source!.Schedule!.IntervalSec;
        try
        {
            if (slots is not null) await slots.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await Task.Run(() => ReadOnce(wf, ct), CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                slots?.Release();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping.
        }
        catch (Exception ex) when (ex is not AuditException and not OutOfMemoryException)
        {
            // One workflow's failure never stops the others; the next read tries again.
            Log($"source {id} failed: {ex.Message}");
        }
        finally
        {
            lock (_gate)
            {
                _running.Remove(id);
                // From the end of this read: a slow source is never read back to back.
                _next[id] = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, interval));
            }
        }
    }

    private void ReadOnce(LoadedConfig<WorkflowConfig> wf, CancellationToken ct)
    {
        string id = wf.Config!.Id;
        IReadOnlyList<ConfigIssue> issues = ConfigValidator.ValidateWorkflow(wf, WorkflowPolicy.From(_instance), _nativeCheck);
        AuditEvents.ConfigValidated(_trail, wf, issues, Actor);
        if (issues.Any(i => i.Severity == IssueSeverity.Error))
        {
            Log($"source {id} skipped: the workflow has errors: " +
                string.Join("; ", issues.Where(i => i.Severity == IssueSeverity.Error).Select(i => i.ToString())));
            return;
        }
        var store = new WorkflowStore(_instance.ResolvePath(_instance.Resolved!.WorkflowsDir));
        long revision = store.Snapshot(id, RevisionOrigins.Local, Actor).Revision;
        using var observer = new AuditObserver(_trail, Actor);
        RunRequest request = Request(_instance, wf, revision, observer);
        if (_adjust is not null) request = _adjust(request);
        RunResult result;
        try
        {
            result = WorkflowRunner.Run(request, ct);
        }
        catch (SourceBusyException ex)
        {
            Log($"source {id} skipped: {ex.Message}");
            return;
        }
        Log($"source {id} run {result.RunId}: {JsonSerializer.SerializeToNode(result.Status, PipelineJsonContext.Default.RunStatus)}, " +
            $"{result.Report?.RowsOut ?? 0} row(s){(result.Error is { } e ? $"; {e}" : "")}");
    }

    private void Log(string message) =>
        _log?.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{DateTimeOffset.UtcNow:yyyy-MM-ddTHH:mm:ssZ} {message}"));
}
