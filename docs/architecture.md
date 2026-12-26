# Architecture of fbmcp-w

fbmcp-w is one .NET 10 solution that builds a single program, `fbmcp`. The program is a command line tool, and `fbmcp serve` turns it into a long-running service (the agent). For the system around it, see [system.md](system.md).

## Context

```mermaid
flowchart LR
  op(["Operator or scheduler"])
  subgraph machine["The machine with the archives"]
    fbmcp["fbmcp<br/>CLI or serve"]
    libs["libfbme, libfbmp, libfbma, libfbmq,<br/>libfbmdr, libzstd<br/>(native, same process)"]
    in[("Archives, plain files, workbooks")]
    cfg[("Instance config, workflow configs, licenses")]
    out[("Run folders, run.json,<br/>local reports, backups")]
    trail[("Audit trail")]
  end
  c["fbmcp-c<br/>agent and ingest APIs"]
  sinks[("CSV, JSON, XLSX, SQLite,<br/>DuckDB, other HTTP APIs")]
  sources[("Source APIs and databases")]
  plugs["Plugs<br/>(own processes)"]
  sites[("Websites")]

  op --> fbmcp
  fbmcp --> libs
  in --> fbmcp
  cfg --> fbmcp
  fbmcp --> out
  fbmcp --> trail
  fbmcp -- "outbound HTTPS: config, work,<br/>leases, events, audit" --> c
  fbmcp -- "segments, measures, run reports" --> c
  libs -- "fbmdr http reporter" --> c
  libs --> sinks
  sources -- "fbma: HTTPS, fbmq: SQL" --> libs
  fbmcp -- "starts, request and cursor" --> plugs
  sites -- "HTTPS" --> plugs
  plugs -- "CSV files" --> fbmcp
```

fbmcp-w works with or without fbmcp-c. Without it, fbmcp-w runs from the command line or on a timer and fbmdr writes to local files or databases.

## Parts

| Part | Responsibility |
|---|---|
| Native interop | Finds and loads fbme, fbmp, fbma, fbmq, fbmdr and libzstd, checks their versions, and wraps every native handle safely. |
| Configuration | The instance and workflow config models, layers, secrets, canonical hash, history, validation and workflow policy. |
| Audit | The hash-chained, signed trail: entry format, writer, verifier, export and config diffs. |
| Pipeline | A run and a cycle: input checks, extraction, parsing, source reads, reporting, summaries, categories, measures, rules, outputs and backups. Every stage after parsing reads records only as `RecordBatchView`s ([record-batches.md](features/record-batches.md)). |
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
  sched["fbmcp serve<br/>source schedules"] -- "once per due source" --> R
```

Inside a run:

```mermaid
flowchart TB
  R["Workflow run"] --> IG["Input checks<br/>paths, roots, hashes"]
  R --> TR["Terminal resolution"]
  R --> EX["Extraction<br/>fbme → fbmp"]
  R -- "workflow with a source" --> SR["Source read<br/>fbma, fbmq, or a plug and fbmp"]
  EX -- "each parsed file" --> RS["Report sink"]
  SR -- "each batch, copied" --> BR["Batch relay<br/>writer thread"]
  BR -- "every batch waiting, in order" --> RS
  SR -- "after success" --> CU[("Cursor")]
  RS --> RC["Rules"]
  RS --> SE["Rows as segments<br/>to fbmcp-c"]
  RS --> ND["Rows as NDJSON<br/>to fbmdr"]
  RS --> SA["Summaries"]
  RS --> CA["Categories"]
  RS --> MA["Measures"]
  R --> OBS["Run observers"]
  OBS --> AO["Audit trail"]
  OBS --> RO["fbmcp-c events"]
  R --> RJ[("run.json")]
```

A workflow with a source skips input checks and extraction: the source runner reads the API or database, or parses the files a plug fetched ([plugs.md](features/plugs.md)), and sends each batch to the same report sink ([sources.md](features/sources.md)). The batch relay copies each batch and writes the batches on its own thread, so reading and writing run at the same time. Both kinds of run share the report setup and the end of the run (`run.json`, run report).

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
- Source reads reach only the API hosts and databases the instance lists, through the instance's proxy if it has one.
- Pulled configs are not trusted. The workflow policy checks them against the instance's allow-lists before they are written and before they run.
- Release packages are NativeAOT binaries with source-generated JSON.

Related: [system.md](system.md), [data-flow.md](data-flow.md).
