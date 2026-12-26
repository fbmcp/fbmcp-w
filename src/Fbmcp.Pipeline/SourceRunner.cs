// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbma;
using Fbmcp.Config.Model;
using Fbmcp.Config.Native;
using Fbmcp.Config.Validation;
using Fbmdr;
using Fbmq;

namespace Fbmcp.Pipeline;

/// <summary>
/// Runs a workflow whose input is a source (docs/features/sources.md): fbma reads an API, fbmq a database, or fbmp the
/// CSV files a plug fetched (<see cref="PlugRunner"/>), and every batch goes to the same report path as parsed files
/// (<see cref="ReportPlan"/>). A read that is cut short is
/// a failed run, and only a succeeded run moves the cursor, after every record was delivered.
/// </summary>
internal static class SourceRunner
{
    /// <summary>One read of a workflow's source at a time in this process: two would read the same records.</summary>
    private static readonly ConcurrentDictionary<string, object> Running = new(StringComparer.Ordinal);

    /// <summary>The batch owner for <see cref="ReportSink.Write"/>: the relay's copies live for the write.</summary>
    private sealed class NoOwner : IDisposable
    {
        public static readonly NoOwner Instance = new();

        public void Dispose()
        {
        }
    }

    public static RunResult Run(RunRequest request, WorkflowConfig workflow, CancellationToken cancellationToken)
    {
        SourceConfig source = workflow.Source!;
        SourceConfig written = request.Workflow.Config!.Source!;
        string runId = request.RunId ?? RunIds.New();
        (string name, string path, string fingerprint) = Identify(source, written);

        // The source is claimed before the run begins: when another read holds it, there is no run at all, only
        // a SourceBusyException for the caller (a scheduled read skips it). Bad input still makes a failed run.
        string? inputError =
            request.Archives.Count > 0 ? "a workflow with a source takes no archives"
            : request.Sandbox is not null ? "the sandbox does not read sources yet"
            : null;
        object gate = new();
        if (!Running.TryAdd(workflow.Id, gate))
        {
            throw new SourceBusyException($"a read of workflow {workflow.Id}'s source is already running in this process");
        }
        ISourceCursorStore store = request.Cursors ?? new LocalCursorStore(request.WorkDir);
        ISourceClaim? claim = null;
        try
        {
            if (inputError is null) claim = store.Claim(workflow.Id, fingerprint, runId);
        }
        catch (SourceBusyException)
        {
            Running.TryRemove(new KeyValuePair<string, object>(workflow.Id, gate));
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException)
        {
            inputError = ex.Message; // fbmcp-c cannot be reached: a failed run that read nothing.
        }

        bool plugMore = false;
        string? after = claim?.Cursor;
        if (source.Kind == SourceKind.Plug) (after, plugMore) = PlugCursor.Unpack(after);
        if (request.SourceSchedule is { } schedule && !plugMore && claim?.SavedAt is { } saved
            && schedule.DueAfter(saved) is var due && due > DateTimeOffset.UtcNow)
        {
            claim.Dispose();
            Running.TryRemove(new KeyValuePair<string, object>(workflow.Id, gate));
            throw new SourceNotDueException(due);
        }

        string runDir = Path.Combine(Path.GetFullPath(request.WorkDir), "runs", runId);
        string plugDir = Path.Combine(runDir, "plug");
        Fbmcp.Audit.PrivateDirectory.Create(runDir);
        var events = new WorkflowRunner.Events(request.Observer, runId);
        var warnings = new List<string>();
        var files = new List<FileResult>();
        var row = new RowContext
        {
            Instance = request.InstanceId,
            CycleId = request.CycleId,
            BackupDir = request.BackupDir,
            Workflow = workflow.Id,
            Revision = request.Revision,
            ConfigHash = request.Workflow.Hash ?? "",
            RunId = runId,
        };
        string kind = source.Kind switch { SourceKind.Api => "api", SourceKind.Db => "db", _ => "plug" };
        string? error = null;
        ReportOutputs? outputs = null;
        Segments.SegmentTarget? runReport = null;
        SourceResult sourceResult = new() { Kind = kind, Name = name, Status = "NotRead" };
        string? newCursor = null;
        bool readOk = false;
        DateTimeOffset started = DateTimeOffset.UtcNow;

        events.Emit(RunEventTypes.RunStarted, new JsonObject
        {
            ["instanceId"] = request.InstanceId,
            ["cycleId"] = request.CycleId.Length > 0 ? request.CycleId : null,
            ["workflowId"] = workflow.Id,
            ["revision"] = request.Revision,
            ["configHash"] = request.Workflow.Hash,
            ["source"] = new JsonObject { ["kind"] = kind, ["name"] = name },
        });
        using var resources = new ResourceSampler(d => events.Emit(ResourceSampler.EventType, d), WorkflowRunner.ResourceInterval);
        try
        {
            if (inputError is not null)
            {
                throw new RunInputException(inputError);
            }
            PlugRunner.Fetched? fetched = null;
            if (source.Kind == SourceKind.Plug)
            {
                events.Emit(RunEventTypes.StageStarted, new JsonObject { ["stage"] = "fetch" });
                fetched = PlugRunner.Fetch(request.Runtime ?? new RuntimeConfig(), source.Plug!, written.Plug!, workflow.Id, after,
                    plugDir, Path.Combine(Path.GetFullPath(request.WorkDir), "plugs", workflow.Id), cancellationToken);
                // The originals first: rows never arrive from a file that was not kept.
                sourceResult = sourceResult with
                {
                    Requests = fetched.Reply.Requests,
                    Bytes = fetched.Reply.Bytes,
                    More = fetched.More,
                    Originals = PlugRunner.KeepOriginals(fetched.Originals, request.BackupDir, workflow.Id, runId, started),
                };
                if (fetched.Reply.Message is { } note) warnings.Add(note);
                events.Emit(RunEventTypes.StageFinished, new JsonObject { ["stage"] = "fetch" });
            }
            using IDisposable? slot = fetched is null ? null : request.TakeSlot?.Invoke(cancellationToken);
            using var plan = new ReportPlan(workflow, request, row, warnings);
            runReport = plan.RunReport;
            ReportSink sink = plan.Sink;
            using CancellationTokenRegistration onCancel = cancellationToken.Register(sink.Cancel);
            var file = new FileSource(name, "", path, source.Terminal);

            events.Emit(RunEventTypes.StageStarted, new JsonObject { ["stage"] = "read" });
            bool stopped = false;
            // The rows are written on the relay's thread while the source is still being read (BatchRelay).
            using var relay = new BatchRelay(views =>
                !cancellationToken.IsCancellationRequested && sink.Write(NoOwner.Instance, views, file));
            bool Deliver(RecordBatchView batch)
            {
                if (cancellationToken.IsCancellationRequested || !relay.Post(batch))
                {
                    stopped = true;
                    return false;
                }
                return true;
            }
            string? readError;
            if (source.Kind == SourceKind.Api)
            {
                (sourceResult, newCursor, readError) = ReadApi(request, source.Api!, workflow, after, Deliver, sourceResult);
            }
            else if (fetched is not null)
            {
                (sourceResult, newCursor, readError) = ReadPlug(request, fetched, workflow, name, source.Terminal, sink, sourceResult, cancellationToken);
                stopped = readError is null && !sink.Accepting;
            }
            else
            {
                (sourceResult, newCursor, readError) = ReadDb(request, source.Db!, workflow, after, Deliver, sourceResult);
            }
            // Every record read is written before the run can succeed and move the cursor.
            bool allWritten;
            try
            {
                allWritten = relay.Complete();
            }
            catch (Exception ex) when (ex is not (FbmdrException or Fbmcp.Audit.AuditException or IOException
                                                  or UnauthorizedAccessException or InvalidOperationException
                                                  or ArgumentException or HttpRequestException))
            {
                // Any other failure while writing still ends as a failed run, as it did inside the read.
                throw new InvalidOperationException($"writing the rows failed: {ex.Message}", ex);
            }
            if (!allWritten)
            {
                stopped = true;
            }
            sourceResult = sourceResult with { Resumed = after is not null };
            readOk = readError is null && !stopped;
            var fileResult = new FileResult
            {
                Archive = name,
                Path = path,
                // Not parsed from bytes: the library read the records itself.
                Route = FileRoute.None,
                ExtractStatus = "Ok",
                ParseStatus = sourceResult.Status,
                Bytes = sourceResult.Bytes,
                RecordsSeen = sourceResult.RecordsSeen,
                RecordsMatched = sourceResult.RecordsMatched,
                Error = readError ?? (stopped && !cancellationToken.IsCancellationRequested ? "a destination stopped taking rows" : null),
            };
            files.Add(fileResult);
            events.Emit(RunEventTypes.FileFinished, (JsonObject)JsonSerializer.SerializeToNode(fileResult, PipelineJsonContext.Default.FileResult)!);
            events.Emit(RunEventTypes.StageFinished, new JsonObject { ["stage"] = "read" });

            bool perFile = workflow.Summary.GroupBy.Contains("file");
            outputs = plan.Finish(aggregator =>
            {
                if (readOk) aggregator.Seed(source.Terminal, name, perFile ? path : "");
            }, warnings);
            events.Emit(RunEventTypes.StageFinished, new JsonObject
            {
                ["stage"] = "report",
                ["rowsOut"] = outputs.Stats.RowsOut,
                ["rowsRejected"] = outputs.Stats.RowsRejected,
            });
            if (!readOk && fileResult.Error is { } e)
            {
                error = e;
            }
            if (sourceResult.BadTimes > 0)
            {
                warnings.Add($"{sourceResult.BadTimes} records have a time that cannot be read; they have no time");
            }
        }
        catch (FbmdrException ex) when (ex.Status == Fbmdr.Status.Cancelled && cancellationToken.IsCancellationRequested)
        {
            // Cancelled: the status says so.
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Cancelled while a plug was fetching or waiting for a run slot.
        }
        catch (Exception ex) when (ex is RunInputException or FbmaException or FbmqException or Fbmp.FbmpException or FbmdrException
                                       or Fbmcp.Audit.AuditException
                                       or IOException or UnauthorizedAccessException or InvalidOperationException
                                       or ArgumentException or HttpRequestException or DllNotFoundException)
        {
            error = ex.Message;
        }

        RunStatus status =
            cancellationToken.IsCancellationRequested ? RunStatus.Cancelled
            : error is not null || !readOk ? RunStatus.Failed
            : RunStatus.Succeeded;
        error ??= status == RunStatus.Failed ? "the source was not read" : null;
        ReportResult? report = outputs?.Report;
        try
        {
            // The cursor moves only when every record before it went where the workflow sends it.
            if (status == RunStatus.Succeeded && newCursor is not null && claim is not null)
            {
                long? sent = report?.Reporters.FirstOrDefault(r => r.Name == "fbmcp-c segments") is { } seg ? (long)seg.RowsWritten : null;
                if (claim.Save(newCursor, sent) is { } notSaved)
                {
                    warnings.Add($"the cursor was not saved ({notSaved}); the next run reads these records again");
                }
                else
                {
                    sourceResult = sourceResult with { CursorSaved = true };
                }
            }
        }
        finally
        {
            // Gives the source up when no cursor was stored, so the next read need not wait for the lease to end.
            claim?.Dispose();
            Running.TryRemove(new KeyValuePair<string, object>(workflow.Id, gate));
            DeletePlugFiles(plugDir, warnings);
        }

        resources.Sample();
        resources.Dispose();
        DateTimeOffset finished = DateTimeOffset.UtcNow;
        var result = new RunResult
        {
            RunId = runId,
            InstanceId = request.InstanceId,
            CycleId = request.CycleId,
            BackupDir = request.BackupDir,
            WorkflowId = workflow.Id,
            Revision = request.Revision,
            ConfigHash = request.Workflow.Hash ?? "",
            Status = status,
            StartedAt = started,
            FinishedAt = finished,
            RunDirectory = runDir,
            Archives = [],
            Files = files,
            Report = report,
            Stats = WorkflowRunner.StatsOf(files, [], report, finished - started, resources) with
            {
                Bytes = (long)Math.Min(sourceResult.Bytes, long.MaxValue),
            },
            Terminals = [],
            Summary = outputs?.Summary ?? [],
            SummaryReport = outputs?.SummaryReport,
            Categories = outputs?.Categories ?? [],
            CategoriesReport = outputs?.CategoriesReport,
            Rules = outputs?.Rules,
            Error = error,
            Warnings = warnings,
            Source = sourceResult,
        };
        WorkflowRunner.Publish(request, result, row, runReport, events);
        return result;
    }

    private static (SourceResult Result, string? Cursor, string? Error) ReadApi(
        RunRequest request, ApiSourceConfig api, WorkflowConfig workflow, string? after, Func<RecordBatchView, bool> deliver,
        SourceResult result)
    {
        FbmaContext context = SharedContexts.ForFbma(request.FbmaLicensePath);
        using FbmaFilter? filter = NativeMapping.CompileFbmaFilter(workflow.Parse.Filter);
        using RuleTags<FbmaFilter> tags = NativeMapping.CompileFbmaRuleTags(workflow.Rules);
        FbmaSource spec = NativeMapping.ToFbmaSource(api, request.Runtime ?? new RuntimeConfig(), request.Workflow.ResolvePath);
        using var session = new FbmaSession(context, spec, NativeMapping.ToFbmaLimits(api.Limits), filter, tags.Filters);
        using FbmaResults r = session.ReadEach(b => deliver(RecordBatchView.Of(b)), after);
        result = result with
        {
            Status = r.Status.ToString(),
            HttpStatus = r.HttpStatus == 0 ? null : r.HttpStatus,
            Pages = r.Pages,
            Requests = r.Requests,
            Bytes = r.Bytes,
            RecordsSeen = r.RecordsSeen,
            RecordsOld = r.RecordsOld,
            RecordsMatched = r.RecordsMatched,
            BadTimes = r.BadTimes,
        };
        // fbma's errors hold scheme, host and path only: never a query string or a header.
        string? error = r.Status == FbmaStatus.Ok ? null : r.Error.Length > 0 ? r.Error : r.Status.ToString();
        return (result, r.Status == FbmaStatus.Ok ? r.Cursor : null, error);
    }

    /// <summary>
    /// Parses the CSV files of a plug with fbmp, one after the other. The plug says how many records it wrote, so
    /// without a filter a line that fbmp reads differently fails the run instead of losing a record.
    /// </summary>
    private static (SourceResult Result, string? Cursor, string? Error) ReadPlug(
        RunRequest request, PlugRunner.Fetched fetched, WorkflowConfig workflow, string name, string terminal, ReportSink sink,
        SourceResult result, CancellationToken ct)
    {
        ulong seen = 0, matched = 0, malformed = 0, id = 0;
        string? error = null;
        if (fetched.Files.Count > 0)
        {
            Fbmp.FbmpContext context = SharedContexts.ForFbmp(NativeMapping.ToFbmpContextOptions(workflow.Parse.Context), request.FbmpLicensePath);
            using Fbmp.FbmpFilter? filter = NativeMapping.CompileFilter(workflow.Parse.Filter);
            using RuleTags tags = NativeMapping.CompileRuleTags(workflow.Rules);
            var plain = new ExtractConfig { Kind = ArchiveKind.File };
            using var session = new Fbmp.FbmpSession(context, workflow.Parse.Parser, NativeMapping.ParserSettings(plain, workflow.Parse), filter,
                NativeMapping.ToFbmpSessionOptions(workflow.Parse.Options), tags.Filters);
            foreach (string path in fetched.Files)
            {
                if (ct.IsCancellationRequested) break;
                using Fbmp.FbmpResults r = session.ParseFile(path, ++id);
                Fbmp.FbmpInputStats? input = r.Inputs.Count > 0 ? r.Inputs[0] : null;
                Fbmp.FbmpStatus status = r.Status != Fbmp.FbmpStatus.Ok ? r.Status : input?.Status ?? Fbmp.FbmpStatus.Ok;
                if (status != Fbmp.FbmpStatus.Ok)
                {
                    error = $"{Path.GetFileName(path)}: fbmp: {status}";
                    break;
                }
                seen += input?.Seen ?? 0;
                matched += input?.Matched ?? 0;
                malformed += input?.Malformed ?? 0;
                if (!sink.Write(r, RecordBatchView.All(r), new FileSource(name, "", Path.GetFileName(path), terminal))) break;
            }
        }
        // With a filter fbmp skips records without counting them, so only an unfiltered read can be compared.
        bool counted = workflow.Parse.Filter is null;
        if (error is null && !ct.IsCancellationRequested && sink.Accepting
            && (malformed > 0 || (counted && seen != (ulong)Math.Max(0, fetched.Reply.Rows))))
        {
            error = $"the plug wrote {fetched.Reply.Rows} records, but fbmp read {seen} ({malformed} malformed)";
        }
        result = result with { Status = error is null ? "Ok" : "Failed", RecordsSeen = seen, RecordsMatched = matched };
        return (result, error is null ? PlugCursor.Pack(fetched.Reply.Cursor!, fetched.More) : null, error);
    }

    private static void DeletePlugFiles(string dir, List<string> warnings)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warnings.Add($"the plug's temporary files were not deleted: {ex.Message}");
        }
    }

    private static (SourceResult Result, string? Cursor, string? Error) ReadDb(
        RunRequest request, DbSourceConfig db, WorkflowConfig workflow, string? after, Func<RecordBatchView, bool> deliver,
        SourceResult result)
    {
        FbmqContext context = SharedContexts.ForFbmq(request.FbmqLicensePath);
        using FbmqFilter? filter = NativeMapping.CompileFbmqFilter(workflow.Parse.Filter);
        using RuleTags<FbmqFilter> tags = NativeMapping.CompileFbmqRuleTags(workflow.Rules);
        using var session = new FbmqSession(context, NativeMapping.ToFbmqSource(db, request.Workflow.ResolvePath), filter, tags.Filters);
        using FbmqResults r = session.ReadEach(b => deliver(RecordBatchView.Of(b)), after, db.MaxRows);
        result = result with
        {
            Status = r.Status.ToString(),
            RecordsSeen = r.RowsSeen,
            RecordsMatched = r.RowsMatched,
            BadTimes = r.BadTimes,
        };
        string? error = r.Status == FbmqStatus.Ok ? null : r.Error.Length > 0 ? r.Error : r.Status.ToString();
        return (result, r.Status == FbmqStatus.Ok ? r.Cursor : null, error);
    }

    /// <summary>
    /// The source's name on rows and in results (no query string, user or password), the path reported as its file,
    /// and the fingerprint of its cursor: what it reads and what the cursor counts by. The fingerprint uses the
    /// config as written, so a secret from the environment never enters it.
    /// </summary>
    internal static (string Name, string Path, string Fingerprint) Identify(SourceConfig source, SourceConfig written)
    {
        if (source.Api is { } api)
        {
            var url = new Uri(api.Url, UriKind.Absolute);
            string name = $"{url.Scheme}://{url.Authority}{url.AbsolutePath}";
            ApiSourceConfig w = written.Api!;
            // The URL as written, query included: another query reads other records. ${env:} stays a reference.
            string fingerprint = SourceFingerprint.Of(
                "api", w.Url, string.Join("&", w.Query.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}")),
                api.Records, api.Format.ToString(), api.CursorField, api.IdField, api.CursorParam);
            return (name, api.Records is { Length: > 0 } rec ? rec : "/", fingerprint);
        }
        if (source.Plug is { } plug)
        {
            // The settings as written, so ${env:} stays a reference. Other settings fetch other data.
            string plugSettings = string.Join("\n", written.Plug!.Settings.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"));
            return ("plug:" + plug.Name, "/", SourceFingerprint.Of("plug", plug.Name, plugSettings));
        }
        DbSourceConfig db = source.Db!;
        string what = db.Table is { Length: > 0 } t ? t : "query";
        string where;
        if (db.Driver == "postgres" && PgConnInfo.TryParse(db.Connection, out Dictionary<string, string> settings, out _))
        {
            string targets = string.Join(",", PgConnInfo.Targets(settings).Select(x => $"{x.Host}:{x.Port.ToString(CultureInfo.InvariantCulture)}"));
            where = $"postgres://{targets}/{(settings.TryGetValue("dbname", out string? dbname) ? dbname : "")}";
        }
        else if (db.Driver is "sqlite" or "duckdb")
        {
            where = $"{db.Driver}:{db.Connection}";
        }
        else if (db.Driver is "mysql" or "sqlserver"
                 && DbConnInfo.TryParse(db.Driver, db.Connection, out Dictionary<string, string> server, out _)
                 && DbConnInfo.Target(db.Driver, server) is { } target)
        {
            // SQL Server writes host,port.
            string sep = db.Driver == "sqlserver" ? "," : ":";
            string database = server.TryGetValue("database", out string? d) ? d : "";
            where = $"{db.Driver}://{target.Host}{sep}{target.Port.ToString(CultureInfo.InvariantCulture)}/{database}";
        }
        else
        {
            where = db.Driver; // Never the connection string: it may hold a password.
        }
        return (where, what, SourceFingerprint.Of("db", where, db.Table, db.Query, db.CursorColumn));
    }
}
