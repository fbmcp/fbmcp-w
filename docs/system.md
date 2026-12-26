# The fbmcp system, seen from fbmcp-w

fbmcp finds lines of interest in log files inside archives, and records in APIs and databases, and shows them in a portal. fbmcp-w is the worker: it runs next to the archives, extracts and parses them, and reports the matches. The other parts of the system surround it.

| Repository | Role |
|---|---|
| **fbme** | Extracts files from ZIP, CAB, ZIP-in-CAB and CAB-in-ZIP archives. It reports where a file's bytes lie, hands them over in pieces, or writes them to disk. |
| **fbmp** | Parses log text, CSV and XML exports (UTF-8, UTF-16 or a Windows or ISO code page) into records (time, raw line, key/value attributes) and filters them. It reads files, archive byte ranges, deflate ranges or a stream. |
| **fbma** | Reads JSON from web APIs, page by page, into the same records as fbmp. |
| **fbmq** | Reads PostgreSQL, MySQL, MariaDB, SQL Server, SQLite and DuckDB into the same records. |
| **fbmcp-plugs** | Programs that each fetch one website's data as CSV files. fbmcp-w starts them ([plugs.md](features/plugs.md)). |
| **fbmdr** | Reports JSON or NDJSON records to CSV, JSON, XLSX, SQLite, DuckDB or any HTTP API. |
| **fbmcp-w** | This repository. The worker: it runs the libraries as one workflow. Plain files and Excel workbooks are read without fbme. |
| **fbmcp-c** | The central server. It hands out work and configs, stores rows, summaries, run events and audit copies, and serves the portal. It also runs fbmcp-w as its workflow sandbox. |
| **daph** | The portal: charts, rows, runs, dashboards and settings. |
| **fbmcp-ai** | AI access, including a local MCP server that runs fbmcp-w's pipeline on local archives. |
| **fbmcp-l** | License keys and issuing. |
| **fbmcp-docker** | Builds fbmcp-w and the libraries into an image. |

## How fbmcp-w connects

```mermaid
flowchart LR
  subgraph machine["Agent machine"]
    W["fbmcp-w"]
    E["libfbme"]
    P["libfbmp"]
    A["libfbma"]
    Q["libfbmq"]
    R["libfbmdr"]
    W --> E
    W --> P
    W --> A
    W --> Q
    W --> R
    lic[("licenses")] --> W
  end
  A -- HTTPS --> api["Web APIs"]
  Q -- SQL --> db[("Databases")]
  W -- "agent API: config, work, leases,<br/>source cursors, run events, audit" --> C["fbmcp-c"]
  W -- "segments, measures, run reports" --> C
  R -- "summaries, categories, rules<br/>(fbmdr http reporter)" --> C
  C --> PG[("PostgreSQL")]
  D["daph"] -- "operator API" --> C
```

- **Libraries.** fbme, fbmp, fbma, fbmq and fbmdr are shared libraries loaded into fbmcp-w's process. They never call each other: fbmcp-w passes fbme's output to fbmp, and the records of fbmp, fbma or fbmq to fbmdr or to its own segment encoder. fbma and fbmq are loaded when a workflow first needs them.
- **Sources.** A workflow reads archives, an API, a database or a plug (a program of fbmcp-plugs that fetches one website's data). The instance's allow-lists say which hosts a pulled workflow may reach. fbmcp-c keeps where each source was read up to, and lets one run read it at a time ([features/sources.md](features/sources.md)).
- **Agent API.** fbmcp-w makes outbound HTTPS calls only; nothing connects in. The contract is [the agent API](api/openapi.yaml). An agent reads configs of the workflows it registered, and every pulled config passes its [workflow policy](features/workflow-policy.md) before it is written or run.
- **Ingest API.** Rows for fbmcp-c go as compressed binary segments to `/ingest/segments`. Measures and run reports go to their own endpoints. For a `dedupe` workflow fbmcp-c stores each row once and computes the totals from the rows it keeps. Summaries, categories, rules and, without segments, rows go through fbmdr's http reporter.
- **Downstream.** daph and fbmcp-ai see only what fbmcp-w sends through fbmcp-c. They never talk to an agent.

## An agent's life

```mermaid
sequenceDiagram
  participant W as fbmcp-w (serve)
  participant C as fbmcp-c
  participant D as daph

  W->>C: register (instance id, workflows, licenses)
  loop
    W->>C: pull configs
    D->>C: an operator starts a run
    W->>C: long-poll, claim
    W->>W: run the workflow
    W->>C: run events, segments, summaries
    W->>C: run result
    W->>C: audit batches
  end
```

fbmcp-w is the only part that touches archives, log files and the APIs and databases workflows read. It also works without fbmcp-c: from the command line or on a timer, with fbmdr writing rows to local files or databases.

Related: [architecture.md](architecture.md), [data-flow.md](data-flow.md).
