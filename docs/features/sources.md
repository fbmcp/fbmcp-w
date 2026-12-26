# External Sources (API, Database, and Plug)

When a workflow sets `source`, `WorkflowRunner.Run()` delegates execution to `SourceRunner.Run()` (`src/Fbmcp.Pipeline/SourceRunner.cs`). Source workflows take no `--archive` arguments; `parse.filter`, `derive`, `summary`, `categories`, `rules`, `dataset`, and `report` all apply identically to file workflows.

Every source row is tagged with `source.terminal` (1–128 characters).

## Source Kinds (`source.kind`)

### 1. HTTP JSON / NDJSON API (`source.kind: "api"`, `fbma`)

Loads `libfbma` lazily via `NativeLibraries.LoadSource("fbma")` and reads records through `FbmaSession.ReadEach()`:
- `url`: First page URL (`https`, or `http` only for hosts listed in `runtime.allowedHttpApiHosts` in remote mode).
- `query` and `headers`: Key-value maps sent on every request.
- `format`: `json` (one JSON document per page, with optional JSON pointer `records` to the array) or `ndjson`.
- `paging`:
  - `kind`: `none`, `pageNumber`, `offset`, `nextToken`, `nextUrl`, or `linkHeader`.
  - `param` (query parameter for page/offset/token), `first` (default `1`), `sizeParam`, `size`, and `tokenPointer` (JSON pointer for `nextToken`/`nextUrl`).
- `fields`: Map of output attribute name to JSON pointer (empty reads all top-level fields).
- `timeField`, `timeUnit` (`seconds`, `milliseconds`, `microseconds`, `nanoseconds`), `timeOffsetMinutes`.
- Incremental cursoring: `cursorField` (monotonic field), `idField` (deduplicates records at the cursor boundary), and optional `cursorParam` (server-side filter query parameter).
- `caFile`: Custom PEM CA bundle.
- `limits`: `maxPages`, `maxPageMb`, `maxRecords`, `connectTimeoutMs`, `requestTimeoutMs`, `maxTries`, `maxRetryWaitMs`.
- Proxy support: Instance-level `runtime.httpsProxy`, `runtime.httpsProxyAuthorization`, and `runtime.noProxyHosts` are passed to `fbma` (system `HTTPS_PROXY` is never read).

### 2. Database (`source.kind: "db"`, `fbmq`)

Loads `libfbmq` lazily via `NativeLibraries.LoadSource("fbmq")` and reads rows through `FbmqSession.ReadEach()`:
- `driver`: `postgres`, `mysql` (MySQL and MariaDB), `sqlserver`, `sqlite`, or `duckdb`.
- `connection`: Driver-specific connection string (or file path for `sqlite`/`duckdb`).
- Exactly one of `table` (`schema.table`, with optional `columns` list) or `query` (one read-only `SELECT` statement).
- `timeColumn`, `timeUnit`, `timeOffsetMinutes`.
- `cursorColumn`: Monotonic column for incremental reads.
- `maxRows`: Maximum rows per read (`0` means no limit; with `cursorColumn`, the next read continues from the saved cursor).

### 3. External Plug (`source.kind: "plug"`)

Delegates fetching to a configured executable in `runtime.plugs` via `PlugRunner`, then parses its CSV outputs with `fbmp`. See [plugs.md](./plugs.md).

## Concurrency, Cursors, and Read Leases

- **In-process guard**: `SourceRunner` allows at most one active read per `workflow.id` in the process; a concurrent attempt throws `SourceBusyException` before starting a run.
- **Cursor fingerprint**: `SourceRunner.Identify()` hashes the source definition (using the unexpanded written config so secrets never enter the hash). Changing the query, URL, table, or cursor field changes the fingerprint and resets the cursor.
- **Local mode (`LocalCursorStore`)**: Stores cursors under `<workDir>`.
- **Remote mode (`RemoteCursorStore`)**:
  - Claims a distributed read lease via `POST /workflows/{id}/source/lease`. HTTP 409 throws `SourceBusyException`.
  - Renews the lease in the background every `max(10s, leaseSeconds / 3)`.
  - Advances the cursor via `PUT /workflows/{id}/source/cursor` only after the run succeeds and all rows are delivered (retrying HTTP 409 for up to 30s while `fbmcp-c` finishes committing rows).
  - Releases the lease via `DELETE /workflows/{id}/source/lease` when disposed without saving.

## Batch Relay and Scheduling

- `BatchRelay` decouples `fbma`/`fbmq` reading from `ReportSink` writing on a dedicated worker thread so network/DB reads overlap with segment encoding and shipping.
- `SourceScheduler` runs in `fbmcp serve` (both local and remote modes) for workflows defining `source.schedule`:
  - `intervalSec`: Minimum `60` seconds between reads.
  - `dayOfMonth`: `1`–`28`, reads once per month starting at `00:00 UTC` on that day.
  - Mutually exclusive (`intervalSec` cannot be combined with `dayOfMonth`).
  - Plug sources whose saved cursor starts with `more:` run again immediately without waiting for the next schedule interval.
