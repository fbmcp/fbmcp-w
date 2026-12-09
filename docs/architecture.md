# Architecture of fbmcp-w

fbmcp-w is one .NET 10 solution (`fbmcp-w.slnx`) with six projects. The output is one program, `fbmcp`. It is a
command line tool, and `fbmcp serve` turns it into a long-running service (the agent).
For the system around it see [system.md](system.md).

## Context

```mermaid
flowchart LR
  op(["Operator or scheduler"])
  subgraph machine["The machine with the archives"]
    fbmcp["fbmcp (this repo)<br/>CLI or serve"]
    libs["libfbme, libfbmp, libfbmdr, libzstd<br/>(native, same process)"]
    in[("Input archives<br/>ZIP, CAB, nested")]
    cfg[("Instance config + workflow configs<br/>licenses/")]
    out[("Run folders, run.json,<br/>local reports, backups")]
    trail[("Audit trail<br/>hash-chained, signed")]
  end
  c["fbmcp-c<br/>agent + ingest APIs"]
  sinks[("CSV, JSON, XLSX, SQLite,<br/>DuckDB, other HTTP APIs")]

  op -- "fbmcp run / cycle / validate / ..." --> fbmcp
  fbmcp --> libs
  in --> fbmcp
  cfg --> fbmcp
  fbmcp --> out
  fbmcp --> trail
  fbmcp -- "HTTPS, agent token, outbound only:<br/>config sync, register, work, leases,<br/>run events, audit batches" --> c
  fbmcp -- "/ingest/segments (binary, zstd),<br/>/ingest/measures, /ingest/snapshots,<br/>/ingest/runs (runs without a work item)" --> c
  libs -- "fbmdr http reporter:<br/>/ingest/summaries, categories, rules" --> c
  libs -- "fbmdr reporters" --> sinks
```

- fbmcp-w is the only part of the system that touches archives and log files.
- It works without fbmcp-c too: from the command line or on a timer, with fbmdr writing to local files or databases.

## Projects and their dependencies

```mermaid
flowchart TD
  Cli[Fbmcp.Cli] --> Remote[Fbmcp.Remote]
  Remote --> Pipeline[Fbmcp.Pipeline]
  Pipeline --> Config[Fbmcp.Config]
  Pipeline --> Audit[Fbmcp.Audit]
  Config --> Native[Fbmcp.Native]
  Native --> Fbme["Fbme binding (../fbme/bindings/csharp)"]
  Native --> Fbmp["Fbmp binding (../fbmp/bindings/csharp)"]
  Native --> Fbmdr["Fbmdr binding (../fbmdr/bindings/csharp)"]
  Fbme --> libfbme[[libfbme]]
  Fbmp --> libfbmp[[libfbmp]]
  Fbmdr --> libfbmdr[[libfbmdr]]
```

Each project only knows the ones below it. The arrows show project references; the dependencies are transitive. The
native libraries are found and loaded at run time by `Fbmcp.Native` (see [features/native-interop.md](features/native-interop.md)).

| Project | Responsibility | Key files |
|---|---|---|
| `src/Fbmcp.Native` | Finds and loads the three libraries and libzstd, wraps every native handle in a `SafeHandle`, and checks their versions. The libraries' C# mirrors come from their own repositories as project references, so there is one copy of each. | `NativeLibraries.cs`, `Fbme/FbmeContext.cs`, `Fbmp/FbmpSession.cs`, `Fbmp/FbmpResults.cs`, `Fbmp/FbmpPluginRegistry.cs`, `Zstd.cs`, `Utf8Arena.cs` |
| `src/Fbmcp.Config` | The two config files as C# models, license verification, loading with layers and `${env:}` references, the canonical hash, the workflow history, validation (own rules, the remote-mode workflow policy and native checks), the JSON Schemas, and the mapping from config keys to native structs and to the fbmdr config. | `Loading/ConfigLoader.cs`, `Loading/ConfigLayers.cs`, `Loading/CanonicalJson.cs`, `Store/WorkflowStore.cs`, `Validation/ConfigValidator.cs`, `Validation/WorkflowPolicy.cs`, `Validation/NativeValidator.cs`, `Native/NativeMapping.cs`, `Native/ReportColumns.cs`, `Licensing/*.cs` |
| `src/Fbmcp.Audit` | The hash-chained, signed audit trail: the entry format, the locked writer, the verifier and export, and config diffs with secrets hidden. | `AuditEntry.cs`, `AuditTrail.cs`, `AuditVerifier.cs`, `JsonDiff.cs` |
| `src/Fbmcp.Pipeline` | A run and a cycle. Input checks, telling input files apart (archives, workbooks, plain files, programs), terminals, the extract strategies with the fbme-to-fbmp bridge, plain files and Excel workbooks, the report stage (fbmdr and segments), summaries, categories, dataset measures, rules, output locks, results, events, backups, the sandbox. | `WorkflowRunner.cs`, `Extraction.cs`, `XlsxWorkbook.cs`, `ReportSink.cs`, `NdjsonRecordWriter.cs`, `Segments/*.cs`, `Summary.cs`, `Categories.cs`, `Measures/*.cs`, `Rules/*.cs`, `TerminalResolver.cs`, `Cycle.cs`, `InputFiles.cs`, `Sandbox/SandboxRunner.cs` |
| `src/Fbmcp.Remote` | The agent side of fbmcp-c's API: the HTTP client with retries, config sync, the serve loop with claims and leases, the run event stream, the ledger of finished work, audit shipping. | `HttpRemoteApi.cs`, `ConfigSync.cs`, `AgentService.cs`, `RemoteEventsObserver.cs`, `WorkLedger.cs`, `AuditShipper.cs`, `Contract.cs` |
| `src/Fbmcp.Cli` | The `fbmcp` commands (System.CommandLine): `run`, `cycle`, `serve`, `sandbox`, `validate`, `config`, `workflow`, `audit`, `license`, `status`, `version` and their subcommands. It wires the projects together and maps results to exit codes. | `CliApp.cs`, `ExitCodes.cs` |

## How a run is put together

`WorkflowRunner.Run` (`src/Fbmcp.Pipeline/WorkflowRunner.cs:30`) is the center. Every entry point ends there:

```mermaid
flowchart LR
  run["fbmcp run"] --> R
  cycle["fbmcp cycle /<br/>scheduled cycles<br/>(CycleRunner)"] -- "once per workflow" --> R
  serve["fbmcp serve<br/>(AgentService)"] -- "once per claimed work item" --> R
  R["WorkflowRunner.Run"]
  sandbox["fbmcp sandbox<br/>(SandboxRunner)"] -. "the same stages on a sample,<br/>with explanations" .-> R
```

- `fbmcp run` calls it once (`src/Fbmcp.Cli/CliApp.cs:267`).
- `fbmcp cycle` and scheduled cycles call it once per workflow (`src/Fbmcp.Pipeline/Cycle.cs:135`).
- `fbmcp serve` calls it for each claimed work item (`src/Fbmcp.Remote/AgentService.cs:449`).

Inside a run the parts connect like this:

```mermaid
flowchart TB
  WR["WorkflowRunner"] --> IG["InputGuard<br/>checks and hashes the archives"]
  WR --> TR["TerminalResolver<br/>finds each archive's terminal<br/>(may read a file with fbme)"]
  WR --> EX["Extraction<br/>fbme → fbmp, by strategy;<br/>plain files and xlsx sheets without fbme"]
  EX -- "each parsed file" --> RS["ReportSink"]
  RS --> SE["SegmentEncoder → SegmentSender<br/>rows for fbmcp-c, binary over HTTP"]
  RS --> ND["NdjsonRecordWriter → ChunkPipe → fbmdr<br/>rows for every other reporter"]
  RS --> SA["SummaryAggregator → SummaryReport → fbmdr<br/>the summary rows"]
  RS --> CA["CategoryAggregator → CategoryReport → fbmdr<br/>the category rows"]
  RS --> MA["MeasureAggregator → MeasureSender<br/>dataset measures, JSON over HTTP"]
  RS --> RC["RuleCollector → RuleEngine → RuleReport → fbmdr<br/>rule rows and rule summaries"]
  WR --> OBS["IRunObserver"]
  OBS --> AO["AuditObserver<br/>→ audit trail"]
  OBS --> RO["RemoteEventsObserver<br/>→ fbmcp-c run events"]
  WR --> RJ[("run.json")]
```

A run reports what happens through one interface, `IRunObserver` (`src/Fbmcp.Pipeline/RunEvents.cs:24`). Two
observers exist:

- `AuditObserver` writes the events to the audit trail.
- `RemoteEventsObserver` streams them to fbmcp-c.

The service uses both at once through `CompositeObserver`.

### One run, in order

```mermaid
sequenceDiagram
  autonumber
  participant WR as WorkflowRunner
  participant O as Observers (audit, remote)
  participant E as libfbme
  participant P as libfbmp
  participant RS as ReportSink
  participant D as libfbmdr
  participant C as fbmcp-c

  WR->>O: run.started
  WR->>WR: InputGuard, TerminalResolver
  loop each archive
    WR->>E: extract the wanted files (locations, callback or folder)
    E-->>P: bytes or byte ranges (bridge)
    P-->>RS: records, filtered
    RS->>C: segments (/ingest/segments)
    RS->>D: NDJSON chunks for other reporters
    WR->>O: progress
  end
  RS->>D: summary, category, rule reports
  D->>C: /ingest/summaries, /ingest/categories, /ingest/rules
  WR->>WR: write run.json
  WR->>O: run.result (status, stats, error)
```

## The serve loop

```mermaid
sequenceDiagram
  autonumber
  participant A as AgentService
  participant S as ConfigSync
  participant H as HttpRemoteApi
  participant C as fbmcp-c
  participant WR as WorkflowRunner
  participant L as WorkLedger
  participant AS as AuditShipper

  A->>H: register (licenses, workflows, version)
  H->>C: POST /agents/{id}/register
  loop forever
    A->>S: sync workflow configs (pull only)
    S->>C: GET /workflows/{id}/config (ETag)
    S->>S: validate, WorkflowPolicy, native checks, then write
    A->>H: poll for work
    H->>C: GET /agents/{id}/work?wait=N
    C-->>A: work item
    A->>C: POST /work/{id}/claim
    par run
      A->>WR: Run(request)
    and lease
      A->>C: POST /work/{id}/lease (renew, reads cancel_requested)
    end
    A->>L: remember the result (re-sent if delivery failed)
    A->>C: run.result
    AS->>C: POST /audit/batches
  end
```

## Rules that shape the code

- **A run never throws for bad input or a library error.** It returns a `RunResult` with a status and an error, and
  it always writes `run.json` (`src/Fbmcp.Pipeline/WorkflowRunner.cs:263`). Only a failing audit trail stops it,
  because work must not go unrecorded.
- **The native libraries are configured only through the config.** Every native struct field has a config key or a
  stated reason in `Config/Native/NativeParity.cs`, and tests fail when the C headers gain a field without one.
- **Structs mirror the C headers exactly.** `scripts/abi_probe.c` prints the C layouts and
  `tests/Fbmcp.Native.Tests/AbiTests.cs` compares them with the C# mirrors.
- **Defaults are the native libraries' defaults.** A key left out behaves as the library does without it.
- **Some config sections are mostly for readers.** `dataset` describes the rows for fbmcp-c and daph; the pipeline
  acts only on `dataset.mode`, ending a snapshot run with a commit or an abort ([features/datasets.md](features/datasets.md)).
- **Outbound only.** The agent never listens on a port. Without TLS it talks only to a loopback address.
- **Pulled configs are not trusted.** In remote mode, `Validation/WorkflowPolicy.cs` checks every workflow against
  the instance config's allow-lists (plugins, environment variables, output folders, report hosts) before it is
  written and before it runs, and before the native checks load any plugin
  ([features/workflow-policy.md](features/workflow-policy.md)).
- **Packages are NativeAOT.** Every project is AOT-compatible, and JSON uses source generation. Only the CLI turns AOT
  on (`-p:FbmcpAot=true`).

## Tests

| Project | What it checks |
|---|---|
| `tests/Fbmcp.Native.Tests` | Smoke tests against the real libraries, ABI layouts, version checks, plugin loading. |
| `tests/Fbmcp.Config.Tests` | Loading, layers, hashes, schema, validation, native parity, instance folders. |
| `tests/Fbmcp.Pipeline.Tests` | End-to-end runs on generated ZIPs, plain files, workbooks and fbme's CAB fixtures: every strategy and input kind, the bridge, terminals, summaries, cycles, segments. |
| `tests/Fbmcp.Audit.Tests` | Tampering in every form is detected. |
| `tests/Fbmcp.Remote.Tests` | The client, sync, serve and remote CLI against `FakeApi`, an in-memory API. |
| `tests/Fbmcp.Cli.Tests` | The commands, run in-process. |

Related: [system.md](system.md), [data-flow.md](data-flow.md).
