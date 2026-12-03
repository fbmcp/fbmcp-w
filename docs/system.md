# The fbmcp system

fbmcp finds lines of interest in log files that sit inside archives, and shows them in a portal. It is seven repositories. All of them are siblings in one folder.

## The seven repositories

| Repository | What it is | Language |
|---|---|---|
| **fbme** | Extracts files from ZIP, CAB, ZIP-in-CAB and CAB-in-ZIP archives. It can say where a file's bytes are, hand them over in pieces, or write them to disk. | C++20 library with a C API (`fbme_c.h`) |
| **fbmp** | Parses log text into records (time, raw line, key/value attributes) and filters them. It reads files, byte ranges of an archive, deflate ranges, or a stream fed piece by piece. | C++20 library with a C API (`fbmp_c.h`) |
| **fbmdr** | Reports JSON or NDJSON records to CSV, JSON, XLSX, SQLite, DuckDB or any HTTP API. | C++17 library with a C API (`fbmdr.h`) and a C# binding |
| **fbmcp-w** | This repository. The worker (agent): it runs the three libraries as one workflow on a machine that has the archives. | .NET 10, a CLI and a service in one binary |
| **fbmcp-c** | The central server. It hands out work and configs to the agents, stores their rows, summaries, run events and audit copies, and serves the portal. | ASP.NET Core, PostgreSQL, Keycloak |
| **daph** | The portal: charts of what was found, the rows, runs, and settings. | Angular single-page app |
| **fbmcp-ai** | AI access: the MCP server fbmcp-query answers questions such as "errors per terminal last week" from fbmcp-c's data. Read-only, keeps no data. | ASP.NET Core (.NET 10), C# MCP SDK |

## How they talk

```mermaid
flowchart LR
  subgraph machine[Agent machine]
    W[fbmcp-w] -- C API, P/Invoke --> E[libfbme]
    W -- C API, P/Invoke --> P[libfbmp]
    W -- C API, C# binding --> R[libfbmdr]
  end
  W -- "agent API: config, work, leases, events, audit (HTTPS, JSON)" --> C[fbmcp-c]
  W -- "/ingest/segments (binary, zstd)" --> C
  R -- "/ingest/rows, /ingest/summaries (fbmdr http reporter, JSON)" --> C
  D[daph] -- "operator API /api/v1 (OIDC token) + live updates" --> C
  A[fbmcp-query, fbmcp-ai] -- "operator API /api/v1, GET only (exchanged user token)" --> C
  AI[AI assistants] -- MCP --> A
```

- **Libraries.** fbme, fbmp and fbmdr are shared libraries (`.dylib`, `.so`, `.dll`). fbmcp-w loads them in its own process and calls their C functions. They never call each other: fbmcp-w passes fbme's output to fbmp, and fbmp's records to fbmdr or to its own segment encoder. See [native-interop.md](features/native-interop.md).
- **Agent API.** fbmcp-w only makes outbound HTTPS calls to fbmcp-c; nothing connects in. The contract is `docs/api/openapi.yaml` in this repository. fbmcp-c keeps a copy of it (`fbmcp-c/docs/api/agent-contract.yaml`) and implements it. It covers config sync, long-polling for work, claims and leases, run events, and audit batches. See [remote-agent.md](features/remote-agent.md).
- **Ingest API.** Matched rows reach fbmcp-c in one of two ways. A workflow reporter of type `http` whose URL ends in `/ingest/rows` is taken out of fbmdr and sent by fbmcp-w as compressed binary segments to `/ingest/segments` ([segments.md](features/segments.md)). Summaries, and rows when segments are turned off, go through fbmdr's own http reporter as JSON.
- **Operator API.** The portal (daph) reads and writes only through fbmcp-c's `/api/v1/` with a Keycloak token. It never talks to an agent.
- **AI access.** fbmcp-query, the MCP server in fbmcp-ai, only reads fbmcp-c's `/api/v1/`. It keeps no data, never talks to agents, and calls fbmcp-c as the signed-in user: Keycloak exchanges the user's token for one meant for fbmcp-c, so fbmcp-c still decides what each user may read. See [fbmcp-query](../../fbmcp-ai/mcp/fbmcp-query).

## Where fbmcp-w fits

fbmcp-w is the only part that touches archives and log files. It runs next to them, on the machines that collect them. Everything downstream (fbmcp-c, daph, fbmcp-ai) sees only what fbmcp-w sends: rows, summaries, run events and the audit trail.

fbmcp-w also works without fbmcp-c. Then it runs from the command line or on a timer, and fbmdr writes the rows to local files or databases.

Related: [architecture.md](architecture.md), [data-flow.md](data-flow.md).
