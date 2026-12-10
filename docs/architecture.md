# Architecture of fbmcp-w

fbmcp-w is one .NET 10 solution that builds a single program, `fbmcp`. The program is a command line tool, and `fbmcp serve` turns it into a long-running service (the agent). For the system around it, see [system.md](system.md).

## Context

```mermaid
flowchart LR
  op(["Operator or scheduler"])
  subgraph machine["The machine with the archives"]
    fbmcp["fbmcp<br/>CLI or serve"]
    libs["libfbme, libfbmp, libfbmdr, libzstd<br/>(native, same process)"]
    in[("Archives, plain files, workbooks")]
    cfg[("Instance config, workflow configs, licenses")]
    out[("Run folders, run.json,<br/>local reports, backups")]
    trail[("Audit trail")]
  end
  c["fbmcp-c<br/>agent and ingest APIs"]
  sinks[("CSV, JSON, XLSX, SQLite,<br/>DuckDB, other HTTP APIs")]

  op --> fbmcp
  fbmcp --> libs
  in --> fbmcp
  cfg --> fbmcp
  fbmcp --> out
  fbmcp --> trail
  fbmcp -- "outbound HTTPS: config, work,<br/>leases, events, audit" --> c
  fbmcp -- "segments, measures, snapshots, run reports" --> c
  libs -- "fbmdr http reporter" --> c
  libs --> sinks
```

fbmcp-w works with or without fbmcp-c. Without it, fbmcp-w runs from the command line or on a timer and fbmdr writes to local files or databases.

## Parts

| Part | Responsibility |
|---|---|
| Native interop | Finds and loads fbme, fbmp, fbmdr and libzstd, checks their versions, and wraps every native handle safely. |
| Configuration | The instance and workflow config models, layers, secrets, canonical hash, history, validation and workflow policy. |
| Audit | The hash-chained, signed trail: entry format, writer, verifier, export and config diffs. |
| Pipeline | A run and a cycle: input checks, extraction, parsing, reporting, summaries, categories, measures, rules, outputs and backups. |
| Remote | The agent side of fbmcp-c's API: config sync, the serve loop, claims and leases, run events, the work ledger and audit shipping. |
| CLI | The `fbmcp` commands and exit codes. |

## How a run is put together

Every entry point ends in the same workflow runner:

```mermaid
flowchart LR
  run["fbmcp run"] --> R["Workflow run"]
  cycle["fbmcp cycle /<br/>scheduled cycles"] -- "once per workflow" --> R
  serve["fbmcp serve"] -- "once per claimed work item" --> R
  sandbox["fbmcp sandbox"] -. "same stages, explained" .-> R
```

Inside a run:

```mermaid
flowchart TB
  R["Workflow run"] --> IG["Input checks<br/>paths, roots, hashes"]
  R --> TR["Terminal resolution"]
  R --> EX["Extraction<br/>fbme → fbmp"]
  EX -- "each parsed file" --> RS["Report sink"]
  RS --> SE["Rows as segments<br/>to fbmcp-c"]
  RS --> ND["Rows as NDJSON<br/>to fbmdr"]
  RS --> SA["Summaries"]
  RS --> CA["Categories"]
  RS --> MA["Measures"]
  RS --> RC["Rules"]
  R --> OBS["Run observers"]
  OBS --> AO["Audit trail"]
  OBS --> RO["fbmcp-c events"]
  R --> RJ[("run.json")]
```

A run reports what happens through one observer interface. The audit observer writes to the trail, the remote observer streams events to fbmcp-c, and the service uses both.

## The serve loop

```mermaid
sequenceDiagram
  participant A as Agent
  participant C as fbmcp-c
  participant W as Workflow run

  A->>C: register (licenses, workflows, version)
  loop
    A->>C: sync workflow configs
    A->>C: poll for work
    C-->>A: work item
    A->>C: claim and lease
    A->>W: run
    A->>C: run events and result
    A->>C: audit batches
  end
```

## Behavior

- A run returns a result with a status and an error instead of throwing for bad input or a library error, and it always writes `run.json`. Only a failing audit trail stops it, because work must not go unrecorded.
- The native libraries are configured through the config. A key left out behaves as the library does without it.
- The agent makes outbound connections only and never listens on a port. Without TLS it talks only to a loopback address.
- Pulled configs are not trusted. The workflow policy checks them against the instance's allow-lists before they are written and before they run.
- Release packages are NativeAOT binaries with source-generated JSON.

Related: [system.md](system.md), [data-flow.md](data-flow.md).
