# fbmcp-w: analysis and plan

Status: phases 1-7 done (section 8). All open questions are decided (section 9; phase 7 in section 10).

fbmcp-w is a .NET workflow orchestrator. It runs three native libraries in a row:

1. **fbme** extracts files from archives (ZIP, CAB and nested kinds).
2. **fbmp** parses the extracted log files into records.
3. **fbmdr** reports those records to CSV, JSON, XLSX, SQLite, DuckDB or HTTP APIs.

fbmcp-w owns one configuration that covers all three libraries. It can run from a CLI or be started by a remote API. It syncs its configuration with that API and keeps an audit trail of everything it does.

---

## 1. What the three libraries offer today

All three are native C/C++ libraries with a stable C API. .NET calls them through P/Invoke.

| | fbme | fbmp | fbmdr |
|---|---|---|---|
| Language / API | C++20, C API `include/fbme/fbme_c.h` | C++20, C API `include/fbmp/fbmp_c.h` | C++17, C API `include/fbmdr.h` |
| Existing C# code | P/Invoke snippet in `docs/quickstart.md` (copy-paste) | Example only, `examples/csharp/Interop.cs` | Real binding project, `bindings/csharp/Fbmdr` (.NET 8) |
| How it is configured | Fields of a C struct (`fbme_context_options`, `fbme_request`). No config file. | Parser name + key/value pairs, a filter tree built with function calls, `fbmp_options`, `fbmp_context_options`. No config file. | A JSON document (`runtime`, `input`, `reporters`). Native config file. |
| Cancellation | `fbme_cancel_token` | Return `FBMP_STOP_ALL` from a stream | `fbmdr_cancel(ctx)` |
| Logging hook | None (status per record) | None (status and counters per input) | `fbmdr_set_log_callback` (process-wide) |
| Plugins | Extra archive formats on the context | Parser plugins (process-wide registry) | Reporter plugins (per context) |
| Platforms | macOS ARM64. Windows code not compiled yet. | macOS ARM64. Windows code not compiled yet. | macOS, Linux, Windows |

fbmcp-w targets **macOS ARM64 and Windows x64** (decided in Q8). Linux is out of scope.

### Configuration surface fbmcp-w must expose

**fbme**
- Context: `threads`, `max_open_archives`, `max_active_archives`, `max_inner_archives`, `memory_budget`, `max_cpu_percent`, `memory_budget_percent`, `max_memory_budget`.
- Request, input: `archives`, `kind` or `format`/`inner_format`, size hints.
- Request, selection: `folder`, `extensions`, `globs`, `path_globs`, `recursive`, `case_sensitive`.
- Request, nested archives: `inner_detect`, `inner_folder`, `inner_zip_mode`.
- Request, output: `output` mode (locations / callback / folder), `callback_serial`, `callback_whole_file` (config `extract.callback.chunked`, default true), `chunk_size`, `skip_crc_check`, `io_mode`.
- Request, folder output: `output_dir`, `folder_layout`, `overwrite`, `skip_timestamps`, `skip_attributes`, `durable`.

**fbmp**
- Context: `threads`, `memory_budget`, `max_cpu_percent`, `memory_budget_percent`, `max_memory_budget`.
- Session: `parser_name` and its settings (`pattern`, `multiline`, `time_keys`, `delimiter`, `quote`, `header`, `columns`, `quoted_newlines`, `year`, ...).
- Options: `copy_strings`, `line_numbers`, `multiline`, `keep_malformed`, `assume_sorted`, `default_year`, `max_records`, `encoding`.
- Filter: `all`, `none`, `time_range`, `text` (contains / equals / prefix / exists), `attribute`, `regex`, `and`, `or`, `not`.
- Plugins: plugin files and plugin folders.

**fbmdr**
- The whole JSON config: `runtime`, `input` (`format`, `records`, `fields`), `reporters` (every reporter type and its keys).
- Plugins: `plugin`, `runtime.plugin_dirs`.

---

## 2. Gaps between the libraries

These are the places where fbmcp-w must write glue code.

### 2.1 fbme → fbmp

fbmp already has a C++ bridge, `fbmp/examples/fbme_bridge.h`, but it is an example in C++. fbmcp-w re-implements the same logic in C#:

| fbme output | How fbmp reads it |
|---|---|
| Locations, stored (ZIP) | `fbmp_session_parse_compressed` with the stored codec: fbmp loads the range and checks the CRC. With `extract.callback.skipCrcCheck`, `fbmp_session_parse_ranges` instead: zero copy, no check. |
| Locations, stored without a CRC (CAB) | `fbmp_session_parse_ranges`: zero copy. |
| Locations, deflate in one range | `fbmp_session_parse_compressed`: fbmp decodes and checks the CRC. |
| Locations, other methods (MSZIP, LZX, Deflate64, nested) | Fall back to callback mode for these files. |
| Callback, chunked | One `fbmp_stream` per file, fed with `fbmp_stream_feed`. fbmp's action goes back to fbme as its callback action. |
| Folder | `fbmp_session_parse_files` on the written files. |

`extract.strategy` picks the way; `auto` (the default) reads in place what fbmp can read, then runs one callback request for the rest. Every file result names its route (`ranges`, `compressed`, `stream`, `file`).

**CRC checks are on by default.** fbmp reports a bad CRC in the input's status while the overall status stays `Ok`, so the bridge checks both.

### 2.2 fbmp → fbmdr

fbmp returns records in memory: a timestamp plus a list of key/value attributes. fbmdr reads JSON or NDJSON. So fbmcp-w turns each fbmp record into one NDJSON line and feeds it to `fbmdr_stream_feed`.

Proposed record shape:

```json
{"ts": 1732874400000000000, "has_time": true, "raw": "...", "line": 42, "offset": 1234,
 "source": {"archive": "setup.zip", "path": "logs/app.log"},
 "attrs": {"level": "ERROR", "msg": "timeout"}}
```

fbmdr then maps it with `$.attrs.level` and reads `ts` with `"type": "timestamp", "format": "epoch_ns"`.

Rules:
- fbmp attributes are a list, so a key can repeat. `bridge.duplicateAttributes` picks `first` (default), `last` or `array` (decided in Q11).
- The fbmdr `input.fields` list must match the keys the fbmp parser writes. fbmcp-w can generate a default list for the `pattern` and `csv` parsers, because their keys are known up front. For `jsonl` and `logfmt` the user must write it.

**Report paths.** Relative paths in the `report` section (`path`, `dead_letter_path`, `ca_file`, `plugin`, `runtime.plugin_dirs`) are relative to the workflow file's folder, like `parse.plugins`. fbmcp-w makes them absolute and creates missing output folders, because fbmdr resolves paths against the process's current folder and does not create folders.

**Memory.** The fbmp C API returns all records of an input at once; it has no per-record callback. So memory grows with the largest single file, not with the run. 200 MB of logs (two 100 MB files, 1.4 M reported rows) peak at 0.4 GB (auto) to 0.9 GB (callback). See the findings in section 9.

### 2.3 Threading and process-wide state

- fbme callbacks run on several threads unless `callback_serial` is set. The glue must be thread-safe.
- An fbmdr context runs one report at a time, so each run gets its own context.
- The fbmp parser registry and the fbmdr log callback are process-wide. Two runs with different parser plugins, or log lines from two runs at once, can mix. Proposal: plugins are loaded once at startup, and fbmdr log lines are tagged with the run id through a thread-local.

---

## 3. Architecture

```
            ┌───────────── CLI (fbmcp run / validate / config / audit / serve)
            │
            │   ┌──────── Remote API (trigger, config, status)
            ▼   ▼
      ┌──────────────────────┐
      │  Run manager         │  queue, concurrency limit, cancel, run state
      ├──────────────────────┤
      │  Config service      │  load, layer, validate, hash, version, sync
      ├──────────────────────┤
      │  Pipeline            │  Extract stage → Parse stage → Report stage
      ├──────────────────────┤
      │  Native interop      │  Fbme / Fbmp / Fbmdr P/Invoke + SafeHandles
      └──────────────────────┘
               │ every step emits events
               ▼
      ┌──────────────────────┐
      │  Audit trail         │  append-only, hash-chained NDJSON
      │  Operational logs    │  structured logs (ILogger)
      └──────────────────────┘
```

### Solution layout

```
fbmcp-w.sln
src/
  Fbmcp.Native/      P/Invoke for fbme, fbmp, fbmdr; SafeHandle wrappers; native library loading
  Fbmcp.Config/      Config model, JSON schema, loader, layering, validation, canonical hash
  Fbmcp.Pipeline/    Stages, fbme→fbmp bridge, fbmp→NDJSON→fbmdr bridge, cancellation, stats
  Fbmcp.Audit/       Audit events, hash-chained writer, verifier, exporters
  Fbmcp.Remote/      API client, config sync, the serve loop (work, leases, events), audit shipping
  Fbmcp.Cli/         Command line (System.CommandLine)
tests/
  Fbmcp.*.Tests/     Unit tests per project
  Fbmcp.Integration.Tests/   End to end with the real native libraries and test archives
docs/
AGENTS.md
```

Technology choices:
- **.NET 10 (LTS)** (decided in Q13). The existing fbmdr binding targets .NET 8 and still works there.
- JSON with comments for config, no YAML (decided in Q10). `System.Text.Json` with source generation so the CLI can be NativeAOT-published later.
- `System.CommandLine` for the CLI.
- A .NET Worker service for the host. It only makes outbound HTTPS calls (decided in Q1).
- `Microsoft.Extensions.Logging` with Serilog sinks for operational logs.
- xUnit for tests.

### Native interop

- One `Fbmcp.Native` project holds all three bindings. fbme's quickstart snippet and fbmp's example are the starting point. fbmdr's `bindings/csharp/Fbmdr` is used as a project reference to the sibling repo, so fbmcp-w does not keep a second copy of the fbmdr ABI mirror.
- Every native handle is a `SafeHandle`, so it is always freed.
- Native libraries are found with `NativeLibrary.SetDllImportResolver`. Search order: `native.fbme` / `native.fbmp` / `native.fbmdr` paths from the instance config, then `runtimes/<rid>/native/` next to the app.
- For now the paths point at the sibling repos' own builds (decided in Q7), for example `../fbme/build/release`, `../fbmp/build/release`, `../fbmdr/build`. Packaging the libraries per RID is decided in phase 6.
- At startup fbmcp-w reads `fbme_version`, `fbmp_version`, `fbmdr_version` and `fbmdr_features`. It refuses to run against versions it was not built for (`scripts/build-native.sh` records them in `versions.json`, which is embedded in Fbmcp.Native; `native.checkVersions: false` turns the check off), and writes the versions to the audit trail.
- Parser plugins are loaded through one process-wide registry with reference counts (`FbmpPluginRegistry`), because fbmp's parser registry is process-wide: concurrent runs and checks share one loaded copy, and it is unloaded when the last user is done.

---

## 4. Configuration

### 4.1 Instance config and workflow configs

One fbmcp-w instance runs **several named workflows** (decided in Q9). So the config is split in two:

- **Instance config** (`fbmcp.json`): settings of the machine and the process. It is local only and never synced.
- **Workflow configs** (`workflows/<id>.json`): one file per workflow, one section per library. Each workflow has its own revision, hash, history and sync state.

`fbmcp.json`:

```jsonc
{
  "schemaVersion": 1,
  "instanceId": "lab-mac-01",        // agent id towards the remote API
  "runtime": {
    "maxConcurrentRuns": 4,
    "workDir": "./work",
    "allowedInputRoots": []          // empty = no limit (local); required in remote mode
  },
  "native": {
    "fbme":  "../fbme/build/release",
    "fbmp":  "../fbmp/build/release",
    "fbmdr": "../fbmdr/build"
  },
  "workflowsDir": "./workflows",
  "audit": { "dir": "./audit", "hmacKey": "${env:FBMCP_AUDIT_KEY}", "allowUnsigned": false },
  "remote": {
    "enabled": false,
    "baseUrl": "https://api.example.test",
    "auth": { "type": "bearer", "token": "${env:FBMCP_API_TOKEN}" },   // or api_key
    "sync": { "intervalSec": 300 },
    "workflows": ["driver-logs"]     // workflows this instance syncs and runs
  }
}
```

`workflows/driver-logs.json`:

```jsonc
{
  "schemaVersion": 1,
  "id": "driver-logs",
  "revision": 7,                // raised on every change
  "description": "Error lines from driver setup logs",

  "extract": {                  // → fbme
    "context": { "threads": 0, "memoryBudgetMb": 0, "maxCpuPercent": 100 },
    "kind": "zip",
    "folder": "logs",
    "match": { "extensions": [".log"], "globs": [], "pathGlobs": [], "recursive": true, "caseSensitive": false },
    "nested": { "innerDetect": "extension", "innerFolder": null, "innerZipMode": "stream" },
    "strategy": "auto",         // auto | locations | callback | folder
    "callback": { "serial": false, "chunkSizeKb": 1024, "skipCrcCheck": false },
    "folderOutput": { "layout": "perArchive", "overwrite": "replace", "durable": false },
    "ioMode": "auto"
  },

  "parse": {                    // → fbmp
    "context": { "threads": 0, "memoryBudgetMb": 0, "maxCpuPercent": 100 },
    "parser": "pattern",
    "settings": { "pattern": "%{ts:iso8601} [%{level}] %{thread} %{logger}: %{msg}" },
    "options": { "keepMalformed": false, "encoding": "auto", "maxRecords": 0 },
    "filter": {
      "and": [
        { "or": [ { "attribute": "level", "equals": "WARN" }, { "attribute": "level", "equals": "ERROR" } ] },
        { "contains": "timeout", "caseInsensitive": true }
      ]
    },
    "plugins": []
  },

  "report": {                   // → fbmdr, its own schema, passed through
    "runtime": { "threads": 0, "on_row_error": "skip" },
    "input": {
      "fields": [
        { "name": "ts",    "type": "timestamp", "format": "epoch_ns" },
        { "name": "level", "path": "$.attrs.level" },
        { "name": "msg",   "path": "$.attrs.msg" },
        { "name": "file",  "path": "$.source.path" }
      ]
    },
    "reporters": [ { "type": "sqlite", "path": "out/report.db", "mode": "append" } ]
  },

  "bridge": {
    "duplicateAttributes": "first",   // first | last | array
    "includeRaw": false
  }
}
```

Rules:
- **Defaults are the native libraries' own defaults.** A key left out behaves exactly as the library does without it (for example `extract.match.recursive` is false, as in fbme).
- **Unknown keys are errors**, so a typo is reported instead of silently ignored. A `$schema` key is allowed for editors; the schemas are in `docs/schema/`.
- **Filters** have one operator per node: `all`, `none`, `timeRange`, `contains`, `equals`, `prefix`, `exists`, `regex`, `and`, `or`, `not`. Text operators test the raw record, or the attribute named in `attribute`. `timeRange` takes ISO 8601 strings or nanoseconds.
- **Parser settings** may be strings, numbers, booleans or lists of strings; fbmp receives them as strings (lists joined with commas). Unknown keys of built-in parsers are warnings, because fbmp ignores them silently.
- `extract` and `parse` use friendly names (`"kind": "zip"`) that map 1:1 onto the C struct fields and enums. Every native setting has a config key.
- `report` keeps fbmdr's own schema unchanged. fbmcp-w validates it and passes it to `fbmdr_ctx_create_from_config`. It only adds `input.format = "ndjson"`, because the bridge always sends NDJSON.
- `${env:NAME}` works in every string, as in fbmdr. Secrets stay out of the file and out of the audit trail.
- The file is validated with a JSON Schema that ships with fbmcp-w (`fbmcp config schema` prints it). After that, a second check asks the native libraries: does the parser exist (`fbmp_parser_exists`), does the reporter exist (`fbmdr_reporter_name`), does fbmdr accept its section.
- The folder strategy always writes into a temporary folder under `runtime.workDir/<runId>/`, which is deleted when the run ends (see section 7, Q12).
- Parser plugins are listed per workflow, but are loaded once at startup, because fbmp's parser registry is process-wide. Two workflows may not register different plugins under the same parser name; validation catches this.
- A **parity test** lists every field of every native struct and fails when a field has no config key. This keeps point 1 of the requirements true when the libraries grow.

### 4.2 Layers

From lowest to highest priority:

1. Built-in defaults.
2. Local workflow file (`workflows/<id>.json`).
3. Remote config (when remote is on). It wins over the local file (Q2).
4. Environment variables (`FBMCP__WORKFLOWS__driver-logs__extract__kind=cab`).
5. CLI flags for one run (`--set parse.parser=jsonl`).

Files (layers 2 and 3) merge key by key. Overrides (layers 4 and 5) replace the value at their path, objects included: `--set 'parse.filter={"regex":"..."}'` sets that filter instead of merging it into the file's filter.

The instance config only has layers 1, 4 and 5.

Each run stores the **effective** config (all layers merged), its SHA-256 hash and where each value came from.

### 4.3 Versions

- `revision`: a number raised on every change. The history is authoritative: a hand-edited file gets the next revision when it is recorded (`fbmcp workflow snapshot`, and at run and sync time). fbmcp-w writes `revision` into the file only when it writes the file itself (a remote pull).
- `hash`: SHA-256 of the canonical JSON: every value with defaults filled in, keys sorted, no whitespace, `${env:..}` references left in place, and without `revision` and `$schema`. So the same meaning always has the same hash, and a hash never depends on a secret's value.
- `origin`: `local` or `remote`, plus who changed it and when.
- Each saved revision is kept in `workflows/history/<id>/` so any run can be repeated with the exact same config.

---

## 5. Starting a run

### 5.1 Local

```bash
fbmcp run --workflow driver-logs --archive setup.zip --archive more/*.cab [--set k=v] [--json]
fbmcp version                                # fbmcp-w and native library versions
fbmcp validate [--workflow driver-logs] [--set k=v] [--no-native]
fbmcp workflow list | history <id> | snapshot <id>
fbmcp config show [--workflow driver-logs] [--set k=v] [--sources]
fbmcp config schema instance | workflow
fbmcp config diff --workflow driver-logs --remote   # phase 5
fbmcp config pull | push | sync [--workflow driver-logs]
fbmcp audit verify --dir ./audit
fbmcp audit export --run <runId>
fbmcp serve                       # long-running remote mode
```

`runtime.allowedInputRoots` also applies to `fbmcp run`, but is empty (no limit) by default for local use.

`fbmcp run` validates the workflow (with the native checks) before it reads anything, records the workflow file as a history revision, and writes `<workDir>/runs/<runId>/run.json`: the result, the effective config with `${env:}` references in place, and the layer each value came from. Ctrl+C cancels the run.

Exit codes say what happened: 0 success, 1 run failed, 2 invalid config, 3 partial success (some archives or files failed), 130 cancelled.

### 5.2 Remote

`fbmcp serve` starts the host. The host connects **out** to the remote API and long-polls it for work. Nothing connects in to fbmcp-w, so it works behind firewalls and NAT.

A work item carries:
- the workflow id and the config revision to use (or "latest"),
- the inputs: paths to archives that fbmcp-w can already read (local disk or a mounted network share). fbmcp-w does not download or receive archive bytes.
- an optional per-run override,
- a work id, used as the idempotency key, so the same item twice starts one run.

The host claims the item, gets a lease, and answers with a run id. The run goes into a queue. The host renews the lease while the run is active. If fbmcp-w dies, the lease runs out and the API can hand the item out again. Progress and the final result go back to the remote API.

Input checks before a run starts: every path must exist, must be readable, and must sit under one of the allowed roots in `runtime.allowedInputRoots`. This stops a remote request from reading any file on the machine.

### 5.3 Run life cycle

`Queued → Extracting → Parsing → Reporting → Succeeded | PartiallySucceeded | Failed | Cancelled`

- Run ids are ULIDs (sortable by time).
- Cancel reaches all three libraries: the fbme cancel token, `FBMP_STOP_ALL` from the stream, `fbmdr_cancel`.
- The stages run as a stream, not one after another: fbme hands a file to fbmp as soon as it is decoded, and fbmp records go to fbmdr through a bounded channel. Memory stays bounded and the run is fast. The state names above show the furthest stage reached.
- The final result holds the stats of every library: the fbme manifest (status of every file), fbmp per-input counters (bytes, seen, matched, malformed, skipped), fbmdr stats per reporter.

---

## 6. Remote configuration and sync

fbmcp-w defines this contract (decided in Q3): **[docs/api/openapi.yaml](api/openapi.yaml)** is the source of truth for the separate API implementation. fbmcp-w implements only its side (the client); the API server is not part of this repo. The tests use an in-memory fake of the API. All calls are JSON over HTTPS and go **from** fbmcp-w **to** the API:

| Call | Purpose |
|---|---|
| `GET /workflows/{id}/config` | Latest config. The `ETag` identifies the revision for `If-Match`. |
| `GET /workflows/{id}/config/{revision}` | One exact revision. |
| `PUT /workflows/{id}/config` + `If-Match` | Push a new revision (`If-None-Match: *` for the first). Fails with 412 if the remote changed in between. |
| `POST /agents/{agentId}/register` | fbmcp-w announces itself: version, native library versions, workflows it runs. |
| `GET /agents/{agentId}/work?wait=30` | Long-poll for a work item. Returns 204 when there is none. |
| `POST /work/{workId}/claim` | Claim an item and get a lease. 409 if another agent got it. |
| `POST /work/{workId}/lease` | Renew the lease at a third of its time. 409 = lost: the run is cancelled. `cancelRequested: true` cancels it too. |
| `POST /runs/{runId}/events` | Progress events in order, in batches (`seq` per run); the last is `run.result` with the full result. |
| `POST /audit/batches` | A copy of the audit entries, in seq order, exactly as written. |

Sync:
- fbmcp-w remembers the hash of the last config it agreed on with the remote (the **base**, in `workflows/history/<id>.sync.json`). It compares its own canonical hashes (section 4.3), not the API's ETags.
- Local changed, remote not → push.
- Remote changed, local not → pull.
- Both changed → the **remote wins** (decided in Q2). The local version is saved in `workflows/history/<id>/` with origin `local-overridden`, and an audit event records both hashes and the diff. Nothing is lost, and the local change can be pushed again by hand.
- Sync runs at startup, on a timer, and on `fbmcp config sync`. A run never starts in the middle of a sync. A run always uses one fixed revision.
- A pulled config is validated (with the native checks) before it is written. An invalid one is rejected (`config.pull.rejected`) and the local file kept.
- A push is validated first too, and uses `If-Match`; if the remote changed in the meantime (412), sync looks again and the remote wins.
- `FBMCP__` environment overrides never take part in sync: they are not pushed and do not count as a local change.
- If the remote API is down, fbmcp-w keeps working with the last good config and records that in the audit trail.
- Commands: `fbmcp config sync | pull | push [--workflow <id>]`, `fbmcp config diff --workflow <id>` (secrets hidden). `push` refuses when the remote changed since the last sync; `pull` takes the remote whatever changed locally.

### The serve loop (`fbmcp serve`)

1. Register (`POST /agents/{id}/register`), retrying with backoff until the API answers.
2. Sync every workflow in `remote.workflows`, then again every `remote.sync.intervalSec`.
3. Long-poll for work while a run slot is free (`runtime.maxConcurrentRuns`).
4. For each item: if this agent finished that work id before (also before a restart, `work/remote/work/`), do not run it again, only report it again if needed. Otherwise claim it; 409 → skip.
5. Refuse work for a workflow not in `remote.workflows`, and archives outside `runtime.allowedInputRoots` (reported as a failed result).
6. Use the requested revision (`GET .../config/{revision}`), or sync and use the latest. Apply the item's `sets`. Validate with the native checks.
7. Run it like `fbmcp run`, with the audit trail and the API's event stream as observers, under a renewed lease. A lost lease or `cancelRequested` cancels the run.
8. Send the result (`run.result`), record the work id, record `work.finished`.
9. Send new audit entries every minute and when stopping. Ctrl+C cancels running work, reports it, and stops.

The service runs inside the CLI (`fbmcp serve`), not as a separate host project; a Windows service or launchd wrapper can start that command (phase 6).

Auth (decided in Q5): a bearer token or an API key, read from an environment variable and sent on every call. The token is never logged or written to the audit trail. OAuth2 client credentials or mTLS can be added later behind the same `remote.auth` setting.

---

## 7. Audit trail

Two separate outputs:

1. **Operational logs**: normal structured logs for people who debug. They can rotate and be deleted.
2. **Audit trail**: an append-only record of what fbmcp-w did. It is meant as evidence.

### What is recorded

| Area | Events |
|---|---|
| Process | started, stopped, native library versions and features, host name, user |
| Config | loaded, validated (pass / fail with reasons), changed (old hash, new hash, diff with secrets hidden), pulled, pushed, conflict, sync failed |
| Remote | trigger received (caller identity, request id), auth failed, status sent |
| Run | queued, started (workflow id, revision, effective config hash, inputs with their SHA-256), stage started / finished, cancelled, finished (result and stats) |
| Extract | per archive: opened, kind, SHA-256, status; per file: path, size, CRC32, SHA-256 (see below), status |
| Parse | per input: bytes, records seen / matched / malformed, status |
| Report | per reporter: rows written, errors, output paths and their SHA-256 |
| Errors | every error, with the run id and stage |

Extracted files are **not kept** after a run (decided in Q12). Only their hashes are kept. The archive is the source of truth, and its SHA-256 is recorded, so any file can be extracted again and checked.

- Callback and folder strategies: the bytes pass through fbmcp-w, so it computes each file's SHA-256 on the fly.
- Locations strategy: fbmp reads the bytes straight from the archive, so fbmcp-w records fbme's CRC32 and the byte ranges instead. Together with the archive's SHA-256 this still proves the content. A workflow setting `audit.hashFiles: true` forces a SHA-256 pass for these files too, at the cost of reading them twice.

Per-file events can be many, so they are written to a separate per-run file (`<audit dir>/runs/<runId>.files.ndjson`). When the run finishes, a `run.files` entry in the main trail records that file's SHA-256 and line count. The main trail stays small but still proves every file.

### What is recorded today (phase 4)

| Entry type | When | Data |
|---|---|---|
| `command.started` / `command.finished` | Around `run`, `validate`, `workflow snapshot` | command, pid, fbmcp-w version, native versions (run), workflow id, archives; exit code |
| `audit.unsigned` | Before a command that runs without a key | command |
| `config.validated` | Before a run or snapshot, and by `validate` | file, workflow id, hash, error and warning counts, the issues, the paths set by env or `--set` (names only) |
| `workflow.revision.recorded` | A new history revision | revision, hash, origin, actor, previous revision and hash, the changes (secrets hidden) |
| `run.started`, `archive.checked`, `stage.started`, `stage.finished`, `run.files`, `run.finished` | During a run | as in section 5.3; `archive.checked` has each archive's SHA-256 and size |
| (per-run file) one line per file | During a run | the file result: route, CRC32, SHA-256, statuses, counts, error |

| `config.pushed`, `config.pulled`, `config.conflict`, `config.pull.rejected`, `config.sync.failed` | Config sync | workflow id, hashes, remote and local revisions, the changes (secrets hidden), the issues, the error |
| `agent.started`, `agent.stopped` | `fbmcp serve` | agent id, workflows, run slots, API host |
| `work.claimed`, `work.skipped`, `work.duplicate`, `work.lease.lost`, `work.cancel.requested`, `work.finished` | Remote work | work id, workflow, revision, archives, the names of the `sets` (not their values), requester, lease, status, whether the result was delivered |
| `remote.unreachable`, `remote.reachable`, `remote.auth.failed` | The API stops or starts answering (once per change), or refuses the credentials | error, status |

Remote work is recorded with the requester as the actor (`remote:<requestedBy>`).

Read-only commands (`config show`, `config schema`, `workflow list`, `workflow history`, `version`, `audit verify`, `audit export`) are not recorded. `run`, `workflow snapshot`, `config sync | pull | push` and `serve` refuse to start when the trail cannot be written; `validate` records itself when it can.

### Format and tamper evidence

- NDJSON, one event per line, keys sorted: `seq`, `time` (UTC, milliseconds), `type`, `runId` (for run entries), `actor`, `host`, `data`, `prevHash`, `hash`, `mac`.
- `hash` = SHA-256 of the entry's canonical form without `hash` and `mac`, which includes `prevHash`. Changing, removing, adding or reordering any line breaks the chain. The first entry chains to 64 zeros.
- `mac` = HMAC-SHA-256 of the same bytes, with the key from `audit.hmacKey` (decided in Q6). Someone who can write the file but does not have the key cannot rebuild the chain: the hashes can be recomputed, the signatures cannot.
- `head.json` holds the last entry's seq and hash, signed. It shows when entries were cut off the end, which the chain alone cannot show.
- Appends take an exclusive `.lock` file, so the CLI and the service can share one audit folder. Each append re-reads the last entry; if it does not match `head.json`, the append fails instead of extending a broken chain (fail closed). A crash between writing an entry and updating `head.json` is recovered on the next append.
- fbmcp-w refuses to start without the key, unless `audit.allowUnsigned: true` is set for local development. Running unsigned is itself an audit event.
- One file per day. Each new file starts with the last hash of the previous one.
- `fbmcp audit verify` walks the chain and reports the first broken entry (file, line, seq, reason): content changed, signature wrong, entry missing or out of order, entry in the wrong day file, run file changed or missing, end cut off. `fbmcp audit export --run <id>` prints a run's entries and per-file results as one JSON document, with the verification result.
- Limits: someone who has the HMAC key can rewrite the whole trail, and deleting the whole audit folder leaves nothing to check locally. Shipping entries to the remote API (`POST /audit/batches`; `fbmcp serve` every minute, or `fbmcp audit ship`) gives a second copy outside the machine; the API can check the chain itself. The last seq the API accepted is kept in `shipped.json` in the audit folder.
- Writes are flushed to disk before the next step starts, so a crash loses at most the event in progress.
- Secrets are never written. Config values from `${env:..}` show as the placeholder.

---

## 8. Delivery phases

| Phase | Scope | Done when |
|---|---|---|
| 0. Decisions | Answer section 9. Write `AGENTS.md` for this repo. | **Done.** |
| 1. Skeleton + interop | Solution, projects, CI. P/Invoke for the three libraries. Native library loading. Smoke tests that call each library. | **Done.** `dotnet test` calls fbme, fbmp and fbmdr on macOS ARM64, and checks every mirrored struct against the C headers. |
| 2. Config | Instance and workflow models, JSON Schema, loader, layers, `${env:}`, validation against the native libraries, hash, history, parity test. `fbmcp validate`, `config show`. | **Done.** Every fbme and fbmp setting has a config key; parity tests fail if one is added natively without one, or if a key does not reach its native field. |
| 3. Pipeline | Extract → parse → report with all strategies, both bridges, cancellation, stats, exit codes. `fbmcp run`. | **Done.** End-to-end tests with stored, deflate and corrupt ZIPs, MSZIP, LZX and stored CABs, and a CAB inside a ZIP; every strategy gives the same rows. |
| 4. Audit | Events, hash-chained writer, per-run file lists, `audit verify` / `export`. | **Done.** Tests change, remove, swap, cut off, move between days and re-chain entries without the key, forge the head and change run files; each is detected. |
| 5. Remote | API client, config pull / push / sync with ETag, trigger and status, `fbmcp serve`, idempotency. | **Done** (fbmcp-w's side only; the API is built separately from `docs/api/openapi.yaml`). Tests against an in-memory fake API: auth, retries, every sync case and race, claims, leases, cancel, duplicate work, outages, audit shipping, and the CLI. |
| 6. Hardening | Concurrency limits, retries, Windows x64 build of the native libraries (fbme and fbmp Windows code must be compiled first), packaging per RID, docs. | **Done for macOS ARM64**: NativeAOT package (`scripts/package.sh`) tested from a fresh folder; shared plugin registry, history lock, native version check, owner-only folders, SIGTERM handling, deployment guide (`docs/deploy.md`). **Windows x64 prepared, not verified**: `build-native.ps1`, `package.ps1` and a CI job that may fail until fbme and fbmp compile on Windows. |
| 7. Terminals and cycles | Instance id, terminals, standard report columns, summaries, cycles, backups (section 10). | **Done for macOS ARM64.** Tests for each terminal source, mixed terminals, the columns, the summary, backups (copy, move, failed), duplicate instances. |

---

## 9. Decisions

| # | Question | Decision |
|---|---|---|
| Q1 | Trigger direction | fbmcp-w connects out and long-polls the API for work. No inbound endpoint. |
| Q2 | Config conflicts | The remote wins. The local version is kept in history and in the audit trail. |
| Q3 | The API | fbmcp-w defines it (section 6), as an OpenAPI file in `docs/api/`. |
| Q4 | Inputs of a remote run | Local paths and shares only, under `runtime.allowedInputRoots`. |
| Q5 | Auth | Bearer token or API key from an environment variable. |
| Q6 | Audit strength | Hash chain plus HMAC-SHA-256. The key is required outside local development. |
| Q7 | Native libraries | Local paths to the sibling repos' builds for now. fbmdr's C# binding is used as a project reference. Packaging is decided in phase 6. |
| Q8 | Platforms | macOS ARM64 and Windows x64. No Linux. |
| Q9 | Workflows | Several named workflows per instance, each with its own config, history and sync. |
| Q10 | Config format | JSON with comments. No YAML. |
| Q11 | Repeated attribute keys | `bridge.duplicateAttributes`: `first` (default), `last` or `array`. |
| Q12 | Extracted files | Not kept. Only hashes are kept (section 7). |
| Q13 | .NET version | .NET 10 LTS. |
| Q14 | Instance identity | `instanceId` is required and unique; marker files guard local folders, `sessionId` on register guards the API (section 10.1). |
| Q15 | Terminal | Per workflow: machine name, regex on the archive name, or regex on a file in the same or another archive; `onMissing` per workflow (10.2). |
| Q16 | Report columns | Fixed standard columns on every row, including the event details and the row hashes for fbmcp-c; `ts`, `date`, `time` and attributes under their own names only when configured (10.3). |
| Q17 | Filters | One filter per workflow. Several workflows may analyze the same archives with different filters. |
| Q18 | Aggregation | Configurable `groupBy`, default `terminal` and `day`, reported separately with its own reporters (10.4). |
| Q19 | Cycle | All workflows in `workflowsDir`, on an input folder (scheduled) or on archives passed in (10.5). |
| Q20 | Backup | Per instance, `copy` or `move`, laid out per date and cycle; failed archives go to `failed/`. |
| Q21 | Several workflows on the same archives | Separate runs inside one cycle; shared extraction later. |
| — | Remote API code | Only fbmcp-w's side (client, sync, serve) is in this repo; the API is implemented separately from `docs/api/openapi.yaml`. A fake API exists only in the tests. |
| — | Audit shipping | Included: entries go to `POST /audit/batches`. |
| — | Remote cancel | Through lease renewal (`cancelRequested`), no separate call. |

### Findings in the native libraries

- **fbmp:** the `csv` parser's `time_format` option exists in C++ (`CsvOptions::time_format`) but has no setting key, so the C API cannot set it, and neither can fbmcp-w. Timestamps in CSV columns are parsed with `auto`.
- **fbmp:** unknown parser setting keys are ignored silently. fbmcp-w warns about them for the built-in parsers.
- **fbme:** the library reports version `0.5.0`, while its CMake project says `0.5.2`.
- **fbme:** the C API has no way to add archive formats to a context, so `extract.format` accepts only `zip` and `cab`.
- **fbmp:** `fbmp_results_status` stays `Ok` when an input fails (for example a CRC mismatch); only `fbmp_results_input_status` says so. Callers that check only the first miss bad files.
- **fbmp:** `fbmp_session_parse_ranges` takes no CRC, so stored files read zero-copy are not checked. fbmcp-w uses `parse_compressed` with the stored codec instead (one copy) unless CRC checks are skipped.
- **fbmp:** the C API has no record callback, so all records of a file are held in memory before they can be reported. A callback (or a results iterator that frees as it goes) would bound memory per chunk instead of per file.

- **.NET:** NuGet's audit flags `Microsoft.DotNet.ILCompiler` 10.0.12 (the AOT compiler of SDK 10.0.401) with a high-severity advisory (GHSA-p3jp-9v83-76w9). Packages pin the AOT compiler and runtime to 10.0.15 (`FbmcpRuntimePatch` in `src/Fbmcp.Cli/Fbmcp.Cli.csproj`). The development machine's SDK and runtime (10.0.12) should be updated too; normal builds and tests use them.
- **fbmdr:** its C# binding (`net8.0`, `IsAotCompatible`) pulls `Microsoft.DotNet.ILCompiler` 8.0.31, flagged by the same advisory, when published with AOT. fbmcp-w avoids it by enabling AOT only in the CLI project, but the binding should move to `net10.0` or a patched 8.0.
- **Packaging:** Homebrew's static PCRE2 is built for macOS 15, so packages need macOS 15+. The binary is not signed with a Developer ID or notarized.

### Risks

- **Windows.** fbme and fbmp have never compiled their Windows code. fbmcp-w's Windows scripts and CI job are written but have never run; Windows x64 support depends on that. A Windows service host around `fbmcp serve` is not built yet.
- **Process-wide native state.** fbmp's parser registry and fbmdr's log callback are shared by all runs in the process (section 2.3).
- **Library drift.** New native settings must show up in fbmcp-w's config. The parity test (section 4.1) catches this.

---

## 10. Instances, terminals, report columns, summaries, cycles and backups (phase 7)

Decided with the users in phase 7 (Q14-Q21). Many instances may run on one machine or on many, and one run may hold archives from many terminals.

### 10.1 Instance id and backup folder

`fbmcp.json`:

```jsonc
{
  "instanceId": "lab-mac-01-a",            // required, unique, reported on every row
  "backup": { "dir": "./backup", "mode": "copy" },   // copy | move
  "cycle": {
    "inputDir": "./inbox",                 // null: cycles only run on archives passed in
    "patterns": ["*.cab", "*.zip"],
    "recursive": false,
    "settleSec": 30,                       // skip files changed in the last 30 s (still being written)
    "intervalSec": 0                       // fbmcp serve starts a cycle this often; 0 = never
  }
}
```

- `instanceId` is required (1-128 letters, digits, `.`, `_`, `-`). There is no fallback to the machine name any more, because two instances on one machine would share it.
- **Same machine:** each instance writes a marker file `.fbmcp-instance` with its id into the folders it owns: work, audit, backup and input. A command that changes state refuses to start when one of them belongs to another id. The CLI and the service of the *same* instance still share the folders.
- **Different machines:** `POST /agents/{id}/register` carries a random `sessionId` per process. The API answers 409 when another session of the same agent id is active; `fbmcp serve` then records `agent.duplicate` and stops.
- `backup.dir` defaults to `./backup`, so every instance has one. It is reported on every row (`backup_dir`).

### 10.2 Terminal per archive

A workflow says how to find the terminal of each archive. The terminal is resolved per archive, so one run can hold archives from many terminals.

```jsonc
"terminal": {
  "source": "archiveFile",            // none (default) | machineName | archiveName | archiveFile
  "pattern": "TerminalId=(?<terminal>\\w+)",
  "file": "Config/terminal.ini",      // archiveFile: the file in the archive; without '/' it matches the name anywhere
  "archive": {                         // archiveFile: another archive holds the file; null = the same archive
    "match": "^(?<set>ArchMan_\\d+_\\d+)_",
    "name": "{set}_CONFIG FOLDER.cab"   // looked up in the log archive's folder
  },
  "kind": null,                        // the holding archive's kind; null = extract.kind (and its nested settings)
  "encoding": "auto",                  // auto | utf8 | utf16le | utf16be | latin1
  "maxFileKb": 1024,
  "onMissing": { "action": "fail", "value": null }   // fail | empty | value
}
```

- `machineName`: `Environment.MachineName`, once per run.
- `archiveName`: the regex runs on the archive's file name.
- `archiveFile`: the file is read with its own small fbme request (callback mode), decoded, and the regex runs on its text. A holding archive is read once per run, however many log archives point to it. It must be under `runtime.allowedInputRoots`.
- The terminal is the regex group `terminal`, or group 1. Patterns are checked at validation time.
- `onMissing`: `fail` leaves the archive out of the run (status `TerminalNotFound`, the run is partial); `empty` reports an empty terminal; `value` reports the fixed `value`. Every archive's terminal, where it came from and any error are in the run result and in a `terminal.resolved` audit entry.

### 10.3 Report columns

Every detail row starts with these standard columns, whatever the workflow's fbmdr `input.fields` say. fbmcp-w adds them to the fbmdr config; a workflow field with the same name is dropped with a warning.

| Column | Value |
|---|---|
| `instance` | `instanceId` |
| `cycle_id` | The cycle, or empty for `fbmcp run` |
| `backup_dir` | The instance's backup folder |
| `workflow`, `workflow_revision`, `config_hash` | Which workflow config, and so which filter, produced the row |
| `run_id` | The run |
| `terminal` | The archive's terminal |
| `archive`, `file`, `line` | Where the record is |
| `raw` | The record as written |
| `event_ts`, `event_date`, `event_time` | `ts` (epoch ns, null without a time), `date` and `time` |
| `event_attrs` | Every parsed attribute, as JSON text (after `bridge.duplicateAttributes`) |
| `inner_archive` | The nested archive the file came from, or empty |
| `row_hash`, `row_simhash`, `hash_version` | The row's hashes (below), version 1 |

The bridge's record carries them as `$.run.*`, `$.source.terminal`, `$.source.archive`, `$.source.inner`, `$.source.path`, `$.line`, `$.raw`, `$.ts`, `$.date`, `$.time`, `$.attrs_json` and `$.hash.*`. `raw` is always written now; `bridge.includeRaw` is ignored. `date` (`YYYY-MM-DD`) and `time` (`HH:MM:SS.fff`) are of `ts`, in the log's own wall-clock time. The parsed attributes as separate columns, and `ts`, `date`, `time` under those plain names, are reported only when the workflow names them.

**Row hashes.** fbmcp-c stores every row and checks its `row_hash`; both use them to find the same and similar events. The rules are fbmcp-c's (its docs/plan.md, 1.3); fbmcp-w implements them on its own in `src/Fbmcp.Pipeline/RowHashes.cs`, and both repos test against the same vectors (`tests/Fbmcp.Pipeline.Tests/TestData/row-hash-vectors.json`, a copy of fbmcp-c's).

- `row_hash`: SHA-256 (lowercase hex) of the canonical JSON of `{attrs, date, file, inner, line, raw, terminal, time, ts}`: keys sorted by ordinal order at every level, no whitespace, relaxed escaping. The run columns and the archive name are left out, so the same event has the same hash in every run, workflow and archive copy.
- `row_simhash`: a 64-bit SimHash of the masked words and word pairs of `raw` (weight 1), the attributes (2), the terminal (2) and the file name (1), with XxHash64. Rows of one log statement differ in a few bits.
- A rule change raises `hash_version`, in both repos at once.

### 10.4 Summary

The matched rows and their aggregation are reported separately. A workflow's `summary` section has its own fbmdr reporters:

```jsonc
"summary": {
  "groupBy": ["terminal", "day"],      // default; also archive, file, attrs.<key>
  "reporters": [ { "type": "sqlite", "path": "out/summary.db", "table": "summary", "mode": "append" } ]
}
```

- One summary row per group: the run columns (`instance` to `run_id`), the group columns, `matched`, `first_ts`, `last_ts`.
- `day` is in the default so the portal can draw matches over time from the summaries alone, without reading the detail rows.
- When `groupBy` uses only `terminal`, `archive`, `file` and `day`, groups without matches get a row with `matched` 0, so "nothing found" differs from "not checked". The day is only known from a matched record, so such a row has an empty `day`. It is left out when the same terminal, archive or file has a day with matches.
- The summary is also in the run result (`run.json`, the remote `run.result`). Without reporters it is only there.
- Each workflow has one filter (Q17). The workflow id, revision and hash on every row tie it to its filter, extract settings and terminal method.

### 10.5 Cycles and backups

A cycle runs every workflow in `workflowsDir` on a set of archives, then backs the archives up.

- Start: `fbmcp cycle` takes the archives in `cycle.inputDir`; `fbmcp cycle -a ...` takes the archives passed in. `fbmcp serve` starts a cycle every `cycle.intervalSec` (with or without the remote API).
- Every workflow is validated first, with the native checks. One invalid workflow stops the cycle before anything is read or moved.
- The workflows run one after another, each as its own run with its own run id, `run.json` and summary, all with the same `cycle_id`. Archives are read once per workflow.
- After the last run, each archive is copied or moved (`backup.mode`) to `<backup>/<yyyy-MM-dd>/<cycleId>/`, or to `<backup>/failed/<yyyy-MM-dd>/<cycleId>/` when it failed in at least one workflow (a file failed, the archive could not be read, or its terminal was not found with `onMissing: fail`). Dates are UTC.
- A backup is copy, check SHA-256 against the hash recorded when the archive was analyzed, then (for move) delete the original. A failed backup leaves the archive where it is and makes the cycle partial. A cancelled cycle backs nothing up.
- In copy mode the archives stay in the input folder, so `<workDir>/cycles/processed.tsv` remembers what was backed up (path, size, time, hash); the next scan skips them.
- The cycle result is written to `<workDir>/cycles/<cycleId>/cycle.json`. Audit entries: `cycle.started`, `archive.backed_up`, `archive.backup.failed`, `cycle.finished`.
- `fbmcp run` stays a single workflow run without a backup, for trying a workflow.
- Shared outputs: several workflows may write to the same file. A run holds a lock file (`<output>.lock`) on each of its output files, so runs of the CLI and the service never write one file at the same time.

### 10.6 Not done yet

- Remote work items still start single-workflow runs; a remote "cycle" work item is not in the contract yet.
- Cycles run on the service's own timer; their results are in the audit trail (and shipped with it), but are not sent as `run.result` events.
- Reading one archive once for all workflows of a cycle (shared extraction) is left for later.
