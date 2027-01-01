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
/// Reads each workflow source on its schedule (<c>source.schedule</c>). Apart
/// from cycles: a source has no archives to back up. Each read takes a run slot (a plug only once it has fetched);
/// a source is never read twice at once. When a source was read last comes from its cursor, so a restart keeps the schedule.
/// </summary>
public sealed class SourceScheduler
{
    public const string Actor = "schedule";

    /// <summary>How often the workflows are looked at. A schedule is at least a minute.</summary>
    public static readonly TimeSpan Tick = TimeSpan.FromSeconds(15);

    /// <summary>A read that failed is tried again after this, or at the next read when that is sooner.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromHours(1);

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

    /// <summary>Catches up with a workflow's latest config before each read, for an agent.</summary>
    public Func<string, CancellationToken, Task>? Refresh { get; set; }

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
            if (wf.Config?.Source?.Schedule is null)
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
        SourceScheduleConfig schedule = wf.Config.Source!.Schedule!;
        // Unless the read says otherwise: a failure must not cost a monthly source a month.
        TimeSpan wait = Shorter(Until(schedule), RetryAfter);
        SemaphoreSlim? fetchSlots = wf.Config.Source.Kind == SourceKind.Plug ? slots : null;
        if (fetchSlots is not null) slots = null;
        try
        {
            if (slots is not null) await slots.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (Refresh is not null)
                {
                    await Refresh(id, ct).ConfigureAwait(false);
                    var store = new WorkflowStore(_instance.ResolvePath(_instance.Resolved!.WorkflowsDir));
                    if (!File.Exists(store.PathOf(id))) return;
                    wf = store.Load(id, new LoadOptions { Environment = _environment });
                    if (wf.Config?.Source?.Schedule is not { } latest) return;
                    schedule = latest;
                    wait = Shorter(Until(schedule), RetryAfter);
                }
                wait = await Task.Run(() => ReadOnce(wf, schedule, wait, fetchSlots, ct), CancellationToken.None).ConfigureAwait(false);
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
                _next[id] = DateTimeOffset.UtcNow + wait;
            }
        }
    }

    /// <summary>A slot of <paramref name="slots"/>, given back when disposed.</summary>
    private sealed class Slot(SemaphoreSlim slots) : IDisposable
    {
        private SemaphoreSlim? _slots = slots;

        public void Dispose() => Interlocked.Exchange(ref _slots, null)?.Release();
    }

    /// <summary>Reads the source once and returns how long to wait before the next read.</summary>
    private TimeSpan ReadOnce(LoadedConfig<WorkflowConfig> wf, SourceScheduleConfig schedule, TimeSpan retry, SemaphoreSlim? fetchSlots, CancellationToken ct)
    {
        string id = wf.Config!.Id;
        IReadOnlyList<ConfigIssue> issues = ConfigValidator.ValidateWorkflow(wf, WorkflowPolicy.From(_instance), _nativeCheck);
        AuditEvents.ConfigValidated(_trail, wf, issues, Actor);
        if (issues.Any(i => i.Severity == IssueSeverity.Error))
        {
            Log($"source {id} skipped: the workflow has errors: " +
                string.Join("; ", issues.Where(i => i.Severity == IssueSeverity.Error).Select(i => i.ToString())));
            return retry;
        }
        var store = new WorkflowStore(_instance.ResolvePath(_instance.Resolved!.WorkflowsDir));
        long revision = store.Snapshot(id, RevisionOrigins.Local, Actor).Revision;
        using var observer = new AuditObserver(_trail, Actor);
        RunRequest request = Request(_instance, wf, revision, observer) with
        {
            SourceSchedule = schedule,
            TakeSlot = fetchSlots is null ? null : token =>
            {
                fetchSlots.Wait(token);
                return new Slot(fetchSlots);
            },
        };
        if (_adjust is not null) request = _adjust(request);
        RunResult result;
        try
        {
            result = WorkflowRunner.Run(request, ct);
        }
        catch (SourceBusyException ex)
        {
            Log($"source {id} skipped: {ex.Message}");
            return retry;
        }
        catch (SourceNotDueException ex)
        {
            TimeSpan left = ex.Due - DateTimeOffset.UtcNow;
            return left <= TimeSpan.Zero ? TimeSpan.Zero : Shorter(left, RetryAfter);
        }
        Log($"source {id} run {result.RunId}: {JsonSerializer.SerializeToNode(result.Status, PipelineJsonContext.Default.RunStatus)}, " +
            $"{result.Report?.RowsOut ?? 0} row(s){(result.Error is { } e ? $"; {e}" : "")}");
        if (result.Status != RunStatus.Succeeded) return retry;
        // More to fetch: at the next tick. Without a stored cursor the next read would fetch the same again.
        if (result.Source is { More: true } source) return source.CursorSaved ? TimeSpan.Zero : retry;
        // A stored cursor says when the source is due, so it is looked at every hour: a changed source or a cursor
        // reset in the portal is then read soon, and not a month later.
        TimeSpan next = Until(schedule);
        return result.Source is { CursorSaved: true } ? Shorter(next, RetryAfter) : next;
    }

    /// <summary>From now, the end of a read, to the next one.</summary>
    private static TimeSpan Until(SourceScheduleConfig schedule)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return schedule.DueAfter(now) - now;
    }

    private static TimeSpan Shorter(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private void Log(string message) =>
        _log?.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{DateTimeOffset.UtcNow:yyyy-MM-ddTHH:mm:ssZ} {message}"));
}
