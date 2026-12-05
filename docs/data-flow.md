# Data flow: one log line from archive to report

This page follows one log line through `fbmcp run`. Archives and a workflow come in. Report rows, a summary, `run.json` and audit entries go out.

## The example

The archive `setup.zip` holds `logs/app.log`, stored (not compressed). One of its lines is:

```
2026-11-29T10:00:01Z [WARN] io db: timeout
```

The workflow `workflows/driver-logs.json` keeps WARN and ERROR lines that mention "timeout":

```jsonc
{
  "schemaVersion": 1,
  "id": "driver-logs",
  "extract": { "kind": "zip", "match": { "extensions": [".log"], "recursive": true }, "strategy": "auto" },
  "parse": {
    "parser": "pattern",
    "settings": { "pattern": "%{ts:iso8601} [%{level}] %{thread} %{logger}: %{msg}" },
    "filter": { "and": [
      { "or": [ { "attribute": "level", "equals": "WARN" }, { "attribute": "level", "equals": "ERROR" } ] },
      { "contains": "timeout", "caseInsensitive": true } ] }
  },
  "report": {
    "attributes": [ "level", "msg" ],
    "reporters": [ { "type": "csv", "path": "out/report.csv" } ]
  }
}
```

The command is:

```sh
fbmcp run --workflow driver-logs --archive setup.zip
```

## The stages

```
CLI ─► config ─► input checks ─► terminal ─► fbme (where are the bytes?) ─► fbmp (parse + filter)
    ─► bridge (record → NDJSON line) ─► fbmdr (line → CSV row)
    ─► summary, run.json, audit entries, exit code
```

### 1. Start the command

`CliApp` loads `fbmcp.json` (`src/Fbmcp.Cli/CliApp.cs:127`). It checks the instance config, claims the instance's folders (`Config/Store/InstanceFolders.cs`), and opens the audit trail. The trail must be writable, or the command stops. It checks fbmcp-w's license ([licensing.md](features/licensing.md)). Then it loads the native libraries and checks their versions (`Native/NativeLibraries.cs`). The trail gets `command.started`.

### 2. Load and check the workflow

The workflow file is read with its layers: defaults, file, `FBMCP__WORKFLOWS__…` environment values, then `--set` values ([configuration.md](features/configuration.md)). It is checked by fbmcp-w's rules, then by the native libraries, which build the same fbme, fbmp and fbmdr objects a run would. The trail gets `config.validated`. The file is recorded as a history revision, for example revision 1 (`WorkflowStore.Snapshot`).

### 3. Open the run

`WorkflowRunner.Run` creates a ULID run id, for example `01KB3Z…`, and the folder `work/runs/<runId>/`, readable only by its owner (`src/Fbmcp.Pipeline/WorkflowRunner.cs:33-35`). The event `run.started` goes to the observers.

### 4. Check the inputs

`InputGuard.Check` makes sure `setup.zip` exists, is readable, and lies under `runtime.allowedInputRoots` after following symbolic links (`InputGuard.cs:15`). Its SHA-256 is computed and sent as `archive.checked`.

### 5. Prepare the native objects

The run takes the shared fbme and fbmp contexts ([shared-native-contexts.md](performance/shared-native-contexts.md)). It compiles the filter and creates one fbmp session (`WorkflowRunner.cs:105-110`). The terminal is resolved; this workflow has none, so it is `""` ([terminals.md](features/terminals.md)).

The `report` section becomes an fbmdr config (`Config/Native/NativeMapping.cs:225`). fbmcp-w sets `input.format` to `ndjson` and writes `input.fields`: the standard columns, then `level` and `msg`. Relative paths become absolute, and `out/` is created. A lock file `out/report.csv.lock` is taken, so no other run writes the same file now.

### 6. Find the bytes (fbme)

With `strategy: auto`, fbme first runs in **locations** mode: it does not decode anything, it only says where each matching file's bytes lie (`Extraction.cs:87`). `logs/app.log` is stored, has a CRC, and is one byte range. So its route is `compressed` with the stored codec: fbmp reads the range and checks the CRC (`Extraction.cs:74-80`). Files fbmp cannot read in place (MSZIP, LZX, nested archives) are decoded later by fbme in callback mode. See [extraction.md](features/extraction.md).

### 7. Parse and filter (fbmp)

Up to 64 files (or 64 MiB) of one archive go to fbmp in one call, `ParseInputs` (`Extraction.cs:115`). fbmp reads the line, matches the pattern, and keeps it because the filter passes. The record is:

| Field | Value |
|---|---|
| time | 2026-11-29 10:00:01 UTC, as nanoseconds: 1795946401000000000 |
| line, offset | 1, 0 |
| raw | `2026-11-29T10:00:01Z [WARN] io db: timeout` |
| attributes | `level=WARN`, `thread=io`, `logger=db`, `msg=timeout` |

The records come back as columnar batches in native memory. fbmcp-w reads them in place ([columnar-records.md](performance/columnar-records.md)).

### 8. Turn the record into NDJSON (bridge)

`ReportSink.Write` passes the batches to `NdjsonRecordWriter` (`ReportSink.cs:123`). It writes one line per record (`NdjsonRecordWriter.cs:376-417`):

```json
{"ts":1795946401000000000,"has_time":true,"date":"2026-11-29","time":"10:00:01.000","line":1,"offset":0,
 "raw":"2026-11-29T10:00:01Z [WARN] io db: timeout",
 "run":{"instance":"example-01","cycle_id":"","backup_dir":"/srv/fbmcp/backup","workflow":"driver-logs","revision":1,"config_hash":"9f2c…","id":"01KB3Z…"},
 "source":{"archive":"/data/setup.zip","inner":"","path":"logs/app.log","terminal":""},
 "attrs":{"level":"WARN","logger":"db","msg":"timeout","thread":"io"}}
```

(Shown on several lines here; it is one line.) The lines go through a bounded in-memory pipe to fbmdr, which reads on its own thread ([streaming-and-back-pressure.md](performance/streaming-and-back-pressure.md)).

### 9. Write the row (fbmdr)

fbmdr maps the line with the `input.fields` paths (`$.run.instance`, `$.source.path`, `$.attrs['level']`, …) and writes one CSV row. `thread` and `logger` were parsed but are not listed in `report.attributes`, so they are not columns. See [bridge.md](features/bridge.md).

| instance | … | terminal | archive | file | line | raw | event_ts | event_date | event_time | inner_archive | level | msg |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| example-01 | … | | /data/setup.zip | logs/app.log | 1 | 2026-…timeout | 1795946401000000000 | 2026-11-29 | 10:00:01.000 | | WARN | timeout |

If the workflow had an `http` reporter to fbmcp-c's `/ingest/rows`, the same batch would also be encoded as a binary segment and sent to `/ingest/segments` instead of going through fbmdr ([segments.md](features/segments.md)).

### 10. Record the file

The file's result (route, CRC32, statuses, bytes, records seen, matched, malformed) is sent as `file.finished` (`Extraction.cs:369`). The audit observer appends it to `audit/runs/<runId>.files.ndjson`.

### 11. Finish

After the last file, `ReportSink.Complete` waits for fbmdr and returns its statistics. The summary counts the matched rows per group. The default `groupBy` is `terminal` and `day`, so this run has one group: terminal `""`, day `2026-11-29`, `matched` 1. This workflow has no summary reporters, so the summary is only in the result ([summaries.md](features/summaries.md)).

`run.json` is written to the run folder: the result, the effective config with `${env:}` references in place, and the layer each value came from (`WorkflowRunner.cs:312`). The audit trail gets `run.files` (the hash and line count of the per-file list), then `run.finished`. The CLI prints a summary and exits with 0 (succeeded), 3 (some files or archives failed), 1 (failed) or 130 (cancelled).

## What comes in and what goes out

| In | Out |
|---|---|
| `fbmcp.json`, `workflows/<id>.json`, environment, `--set` | `work/runs/<runId>/run.json` |
| Archive paths | Report rows in every configured reporter, or segments to fbmcp-c |
| | Summary rows, if `summary.reporters` is set |
| | Category rows, if `categories.entries` is set ([categories.md](features/categories.md)) |
| | Rule rows and rule summaries, if `rules.entries` is set ([rules.md](features/rules.md)) |
| | Audit entries in `audit/<yyyy-MM-dd>.ndjson` and `audit/runs/<runId>.files.ndjson` |
| | A history revision in `workflows/history/<id>/` |

Under `fbmcp serve`, the same events also stream to fbmcp-c, and a final `run.result` event carries the whole result ([remote-agent.md](features/remote-agent.md)).
