# The fbmcp system, seen from fbmcp-w

fbmcp finds lines of interest in log files that sit inside archives, and shows them in a portal. The whole system,
with every repository and every flow, is described in daph's
[system architecture](../../daph/docs/system.md). This page shows where fbmcp-w fits in it. All repositories are
siblings in one folder.

| Repository | What it is | Language |
|---|---|---|
| **fbme** | Extracts files from ZIP, CAB, ZIP-in-CAB and CAB-in-ZIP archives. It can say where a file's bytes are, hand them over in pieces, or write them to disk. | C++20 library with a C API (`fbme_c.h`) and a C# binding |
| **fbmp** | Parses log text into records (time, raw line, key/value attributes) and filters them. It reads written dates in any common layout. It reads files, byte ranges of an archive, deflate ranges, or a stream fed piece by piece. | C++20 library with a C API (`fbmp_c.h`) and a C# binding |
| **fbmdr** | Reports JSON or NDJSON records to CSV, JSON, XLSX, SQLite, DuckDB or any HTTP API. | C++17 library with a C API (`fbmdr.h`) and a C# binding |
| **fbmcp-w** | This repository. The worker (agent): it runs the three libraries as one workflow on a machine that has the archives. Plain files and Excel workbooks are read without fbme. | .NET 10, a CLI and a service in one binary |
| **fbmcp-c** | The central server. It hands out work and configs to the agents, stores their rows, summaries, run events and audit copies, and serves the portal. It also runs fbmcp-w as its workflow sandbox. | ASP.NET Core, PostgreSQL, Keycloak |
| **daph** | The portal: charts of what was found, the rows, runs, dashboards and settings. | Angular single-page app |
| **fbmcp-ai** | AI access: fbmcp-assist (daph's AI mode), fbmcp-query and fbmcp-admin beside fbmcp-c, and local MCP servers. fbmcp-w-mcp runs fbmcp-w's pipeline on local archives. | .NET 10, C# MCP SDK |
| **fbmcp-l** | License keys and issuing. fbmcp-w checks its own license and passes each library its license. | .NET 10 |
| **fbmcp-docker** | Builds fbmcp-w with the three libraries into an image, and can run one agent beside fbmcp-c. | Docker Compose |

## How fbmcp-w connects

```mermaid
flowchart LR
  subgraph machine["Agent machine"]
    W["fbmcp-w"] -- "C API, P/Invoke" --> E["libfbme"]
    W -- "C API, P/Invoke" --> P["libfbmp"]
    W -- "C API, C# binding" --> R["libfbmdr"]
    lic[("fbmcp-w.lic, fbme.lic,<br/>fbmp.lic, fbmdr.lic")] --> W
  end
  W -- "agent API: config, register, work, leases,<br/>run events, audit (HTTPS, JSON)" --> C["fbmcp-c"]
  W -- "/ingest/segments (binary, zstd),<br/>/ingest/measures, /ingest/snapshots (JSON)" --> C
  R -- "/ingest/summaries, categories, rules,<br/>rows when segments are off (fbmdr http reporter)" --> C
  C --> PG[("PostgreSQL")]
  D["daph"] -- "operator API /api/v1" --> C
  AI["fbmcp-ai services"] -- "operator API /api/v1" --> C
  C -- "sandbox: runs the fbmcp binary" --> SB["fbmcp-w (in fbmcp-c's image)"]
  MCP["fbmcp-w-mcp (fbmcp-ai)"] -- "runs the pipeline in-process" --> WP["fbmcp-w pipeline"]
```

- **Libraries.** fbme, fbmp and fbmdr are shared libraries (`.dylib`, `.so`, `.dll`). fbmcp-w loads them in its own
  process and calls their C functions. They never call each other: fbmcp-w passes fbme's output to fbmp, and fbmp's
  records to fbmdr or to its own segment encoder. See [native-interop.md](features/native-interop.md).
- **Agent API.** fbmcp-w only makes outbound HTTPS calls to fbmcp-c; nothing connects in. The contract is
  `docs/api/openapi.yaml` in this repository. fbmcp-c keeps a copy of it (`fbmcp-c/docs/api/agent-contract.yaml`) and
  implements it. It covers config pulls, long-polling for work, claims and leases, run events, and audit batches. See
  [remote-agent.md](features/remote-agent.md). An agent only reads configs, and only of the workflows it registered;
  configs are stored through daph or fbmcp-admin. Each pulled config must pass the agent's own
  [workflow policy](features/workflow-policy.md) before it is written or run.
- **Ingest API.** A workflow reporter of type `http` whose URL ends in `/ingest/rows` is taken out of fbmdr and sent by
  fbmcp-w as compressed binary segments to `/ingest/segments` ([segments.md](features/segments.md)). Summaries,
  categories, rules, and rows when segments are turned off, go through fbmdr's own http reporter as JSON. A dataset's
  measures go next to the segments, to `/ingest/measures` ([measures.md](features/measures.md)), and a snapshot run
  ends with `/ingest/snapshots` ([datasets.md](features/datasets.md)).
- **Everything else is downstream.** daph and fbmcp-ai see only what fbmcp-w sends, through fbmcp-c. They never talk
  to an agent.

## An agent's life

```mermaid
sequenceDiagram
  autonumber
  participant W as fbmcp-w (serve)
  participant C as fbmcp-c
  participant D as daph

  W->>C: register (instance id, workflows, licenses)
  loop
    W->>C: pull configs (checked by the workflow policy)
    D->>C: an operator starts a run
    W->>C: long-poll, claim
    W->>W: WorkflowRunner.Run
    W->>C: run events, segments, summaries
    W->>C: run.result
    W->>C: audit batches
  end
```

## Where fbmcp-w fits

fbmcp-w is the only part that touches archives and log files. It runs next to them, on the machines that collect them.

fbmcp-w also works without fbmcp-c. Then it runs from the command line or on a timer, and fbmdr writes the rows to
local files or databases.

Related: [architecture.md](architecture.md), [data-flow.md](data-flow.md).
