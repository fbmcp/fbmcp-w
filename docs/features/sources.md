# Sources: APIs, databases and plugs

A workflow can read records from a web API or a database instead of archives. For a website with its own way in there are plugs, separate programs with a page of their own: [plugs.md](plugs.md). **fbma** reads APIs and **fbmq** reads databases. Both hand over the same record batches as fbmp ([record-batches.md](record-batches.md)), so summaries, categories, measures, rules, segments and fbmdr reporters work as they do for files.

A workflow has one source or archives, never both.

## A source in the workflow

```jsonc
{
  "schemaVersion": 10,
  "id": "orders",
  "source": {
    "kind": "api",                       // or "db"
    "terminal": "shop-eu",               // the terminal every record belongs to
    "schedule": { "intervalSec": 300 },  // optional: read every 5 minutes in fbmcp serve
    "api": {
      "url": "https://api.example.com/v1/orders",
      "query": { "status": "open" },
      "headers": { "Authorization": "${env:SHOP_API_TOKEN}" },
      "records": "/data",
      "paging": { "kind": "nextToken", "param": "page", "tokenPointer": "/next" },
      "fields": { "customer": "/customer/id", "status": "/status", "total": "/total" },
      "timeField": "/created_at",
      "cursorField": "/updated_at",
      "idField": "/id"
    }
  },
  "parse": { "filter": { "attribute": "status", "equals": "open" } },
  "report": { "attributes": [ "customer", "total" ], "reporters": [ { "type": "csv", "path": "out/orders.csv" } ] }
}
```

A database source:

```jsonc
"source": {
  "kind": "db",
  "terminal": "plant-1",
  "db": {
    "driver": "postgres",                // postgres, mysql, sqlserver, sqlite or duckdb
    "connection": "host=db.internal dbname=plant user=reader password=${env:PLANT_DB_PASSWORD}",
    "table": "events",                   // or "query": "SELECT ..."
    "columns": [ "id", "ts", "level", "msg" ],
    "timeColumn": "ts",
    "cursorColumn": "id"
  }
}
```

- `parse.filter` and `rules` work as for files. The library filters the records itself, before they reach .NET.
- `parse.plugins` and `terminal.source` are not used: records are not parsed from text, and the terminal is `source.terminal`.
- `api.fields` maps attribute names to JSON pointers. Without it, every top-level field becomes an attribute.
- `api.paging.kind` is `none`, `pageNumber`, `offset`, `nextToken`, `nextUrl` or `linkHeader`.
- `api.limits` caps pages, page size, records, timeouts and retries. A read that reaches a limit fails.

The database drivers come from fbmq. Each has its own connection string:

| Driver | `connection` | Read-only |
|---|---|---|
| `postgres` | `host=db port=5432 dbname=shop user=reader password=${env:PW}` | A read-only transaction. |
| `mysql` (MySQL, MariaDB) | `host=db port=3306 user=reader password=${env:PW} database=shop` | A read-only transaction. |
| `sqlserver` | `Server=db,1433;Database=shop;UID=reader;PWD=${env:PW}` | **Only with a read-only login**: nothing else keeps a query from writing. A query may not start with `WITH`. |
| `sqlite`, `duckdb` | The database file. | Opened read-only. DuckDB also has no access to other files or URLs. |

The SQL Server driver needs an ODBC driver on the machine: FreeTDS (`apt install tdsodbc`), or the one `FBMQ_SQLSERVER_ODBC_DRIVER` names.

## Running it

- `fbmcp run --workflow orders` reads the source once. A source workflow takes no archives.
- `fbmcp serve` reads each source on its `source.schedule`, with or without fbmcp-c. Each read takes a run slot. A schedule is one of two: with `intervalSec` the next read starts that long after the last good one ended; with `dayOfMonth` (1-28) it starts on that day at 00:00 UTC, so all sources with the same day are read together and never drift apart. When fbmcp-w was off on that day, it reads as soon as it is back. A source is never read twice at once. With a stored cursor this holds over a restart too. A failed read is tried again after an hour, or at the next read when that is sooner.
- Cycles skip source workflows: a source has no archives to back up.
- The sandbox does not read sources yet.

A run reads the whole source in one go. Each batch goes to the report sink in order, through the batch relay (`src/Fbmcp.Pipeline/BatchRelay.cs`):

- fbma and fbmq hand over one batch of at most 4096 records at a time, valid only while their callback runs.
- The relay copies each batch and returns at once, so the library goes on reading.
- One writer thread takes every batch waiting and writes them in one go, as a file's batches are. The JSON for fbmdr then uses every core.
- At most 32 batches or 128 MB wait, besides the batches being written; one batch larger than that is let in alone. When the writer falls behind, the read waits for it. A copy above 16 MB is freed after its write.
- A run succeeds, and the cursor moves, only after the writer has written every batch read. When the writer stops or fails, the read ends and the run fails.

Before the relay, the read waited while each batch was written. In the agent image (5.5 CPUs, 10,000,000 rows), the
relay and the reader fixes took DuckDB from 9.5 s to 6.3 s and the API from 8.8 s to 7.5 s, while the same rows from
a JSONL file stayed at 10.6 s (ingestion-benchmarks, run `2026-12-21-sources-relay`). The run has one entry in `files`, named after the source. `run.json` has a `source` block with pages, requests, bytes, records seen and matched, and whether the cursor moved.

## The cursor

With `api.cursorField` (and `idField`) or `db.cursorColumn`, a run remembers the largest value it read. The next run reads only newer records.

- The cursor moves only when the run **succeeded**: every record was read and delivered. A failed or cancelled run reads the same records again next time.
- **Without fbmcp-c** (`remote.enabled` false) the cursor is kept in `work/cursors/<workflow>.json`, replaced atomically.
- **With fbmcp-c** the cursor is kept there, never in a local file: in `fbmcp serve`, for work items and scheduled reads, and in `fbmcp run`. See fbmcp-c's docs/features/sources.md.
  - Before it begins, the run takes the source's **read lease** and gets the cursor. While another run holds the lease (another agent, or `fbmcp run` next to `fbmcp serve`), there is no run: nothing is read and nothing recorded. A scheduled read logs "skipped", a work item ends with that reason, and `fbmcp run` prints an error and exits 1. So no two reads store the same rows twice.
  - The run renews the lease at a third of its length while it reads.
  - After a successful run the cursor is stored, with the number of rows sent: fbmcp-c stores it only once it holds them all, and the agent waits up to 30 seconds for that. Storing the cursor ends the lease; a failed run ends it without a cursor.
  - If fbmcp-c cannot be reached when the run starts, the run fails before reading. If the cursor cannot be stored at the end, the run keeps its result with a warning, and the next run reads those records again.
- Each cursor carries a fingerprint of what the source reads: the URL without secrets, records pointer, query as written, cursor field; or the database, table or query, cursor column. When the source changes, the old cursor is dropped and the next run reads from the start.
- With `dataset.dedupe`, a source without a cursor can read everything each time: fbmcp-c stores each row once.

## Secrets stay out of results

- The source is named by scheme, host, port and path for an API, and by driver, host, port and database for a database server (`mysql://db:3306/shop`), or by driver and path for a file. The query string, headers and passwords never appear in rows, events, errors or `run.json`.
- `run.json` keeps the workflow as written, so a `${env:NAME}` reference stays a reference.
- fbma follows no redirects, so headers never reach another host.

## Instance settings

These live in the instance config (`runtime`) and apply to every workflow:

| Setting | Meaning |
|---|---|
| `allowedApiHosts` | Hosts (`host`, `host:port`, `[v6]:port`) a remote workflow may call. |
| `allowedHttpApiHosts` | Hosts that may be called over plain http. Must also be in `allowedApiHosts`. |
| `allowedConnections` | Database hosts (`host:port`) or socket folders a remote workflow may connect to. |
| `httpsProxy` | An http(s) proxy for every API request, as `http://host:port`. Environment proxies (`HTTPS_PROXY`) are ignored. |
| `httpsProxyAuthorization` | The `Proxy-Authorization` value, as `${env:NAME}`. |
| `noProxyHosts` | API hosts reached without the proxy. |

The proxy is set only here, never in a workflow.

## Remote mode

A workflow pulled from fbmcp-c is checked by the workflow policy ([workflow-policy.md](workflow-policy.md)) before it is saved and before it runs:

- The API host must be in `allowedApiHosts`; plain http also needs `allowedHttpApiHosts`.
- Headers and query parameters whose names look secret (`auth`, `token`, `key`, `secret`, `password`, `cookie`, `signature`, `session`) must be `${env:NAME}`. A secret-looking parameter written into the URL is refused.
- `api.caFile` must be under the work folder or an allowed output root.
- A Postgres connection must name its hosts. Every host and port must be in `allowedConnections`. `service`, `servicefile` and `passfile` are refused, and a password must be `${env:NAME}`.
- A MySQL or SQL Server connection must name its host (`host`, `Server`). The host and port must be in `allowedConnections`, and the password (`password`, `PWD`) must be `${env:NAME}`. A SQL Server named instance (`host\instance`) is refused: name the port. fbmq refuses any setting it does not know.
- A SQLite or DuckDB file must be under `allowedInputRoots`.
- Every `${env:NAME}` must be in `runtime.allowedEnv`.

## Licenses and libraries

fbma and fbmq each need a license (`licenses/fbma.lic`, `licenses/fbmq.lic`, or `license.fbmaPath` / `license.fbmqPath`). Their libraries are loaded when a source first needs them, with the same version check and attestation as fbme, fbmp and fbmdr ([native-interop.md](native-interop.md)). `fbmcp license status` shows both licenses.

Related: [plugs.md](plugs.md), [record-batches.md](record-batches.md), [workflow-policy.md](workflow-policy.md), [run-report.md](run-report.md).
