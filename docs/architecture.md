# Architecture of fbmcp-w

fbmcp-w is one .NET 10 solution (`fbmcp-w.slnx`) with six projects. The output is one program, `fbmcp`. It is a command line tool, and `fbmcp serve` turns it into a long-running service.

## Projects and their dependencies

```mermaid
flowchart TD
  Cli[Fbmcp.Cli] --> Remote[Fbmcp.Remote]
  Remote --> Pipeline[Fbmcp.Pipeline]
  Pipeline --> Config[Fbmcp.Config]
  Pipeline --> Audit[Fbmcp.Audit]
  Config --> Native[Fbmcp.Native]
  Native --> Fbmdr["Fbmdr (../fbmdr/bindings/csharp)"]
```

Each project only knows the ones below it. The arrows show project references; the dependencies are transitive.

| Project | Responsibility | Key files |
|---|---|---|
| `src/Fbmcp.Native` | Calls into fbme and fbmp (P/Invoke), wraps every native handle in a `SafeHandle`, finds and loads the three libraries and libzstd, and checks their versions. fbmdr's C# mirror comes from the fbmdr repository as a project reference, so there is one copy of it. | `NativeLibraries.cs`, `Fbme/FbmeContext.cs`, `Fbmp/FbmpSession.cs`, `Fbmp/FbmpResults.cs`, `Fbmp/FbmpPluginRegistry.cs`, `Zstd.cs`, `Utf8Arena.cs` |
| `src/Fbmcp.Config` | The two config files as C# models, license verification, loading with layers and `${env:}` references, the canonical hash, the workflow history, validation (own rules and native checks), the JSON Schemas, and the mapping from config keys to native structs and to the fbmdr config. | `Loading/ConfigLoader.cs`, `Loading/ConfigLayers.cs`, `Loading/CanonicalJson.cs`, `Store/WorkflowStore.cs`, `Validation/ConfigValidator.cs`, `Validation/NativeValidator.cs`, `Native/NativeMapping.cs`, `Native/ReportColumns.cs`, `Licensing/*.cs` |
| `src/Fbmcp.Audit` | The hash-chained, signed audit trail: the entry format, the locked writer, the verifier and export, and config diffs with secrets hidden. | `AuditEntry.cs`, `AuditTrail.cs`, `AuditVerifier.cs`, `JsonDiff.cs` |
| `src/Fbmcp.Pipeline` | A run and a cycle. Input checks, terminals, the extract strategies with the fbme-to-fbmp bridge, the report stage (fbmdr and segments), summaries, output locks, results, events, backups. | `WorkflowRunner.cs`, `Extraction.cs`, `ReportSink.cs`, `NdjsonRecordWriter.cs`, `Segments/*.cs`, `Summary.cs`, `TerminalResolver.cs`, `Cycle.cs` |
| `src/Fbmcp.Remote` | The agent side of fbmcp-c's API: the HTTP client with retries, config sync, the serve loop with claims and leases, the run event stream, the ledger of finished work, audit shipping. | `HttpRemoteApi.cs`, `ConfigSync.cs`, `AgentService.cs`, `RemoteEventsObserver.cs`, `WorkLedger.cs`, `AuditShipper.cs`, `Contract.cs` |
| `src/Fbmcp.Cli` | The `fbmcp` commands (System.CommandLine). It wires the projects together and maps results to exit codes. | `CliApp.cs`, `ExitCodes.cs` |

## How a run is put together

`WorkflowRunner.Run` (`src/Fbmcp.Pipeline/WorkflowRunner.cs:26`) is the center. Every entry point ends there:

- `fbmcp run` calls it once (`src/Fbmcp.Cli/CliApp.cs:175`).
- `fbmcp cycle` and scheduled cycles call it once per workflow (`src/Fbmcp.Pipeline/Cycle.cs:145`).
- `fbmcp serve` calls it for each claimed work item (`src/Fbmcp.Remote/AgentService.cs:398`).

Inside a run the parts connect like this:

```
WorkflowRunner
 ├─ InputGuard            checks and hashes the archives
 ├─ TerminalResolver      finds each archive's terminal (may read a file with fbme)
 ├─ Extraction            fbme → fbmp, by strategy; hands each parsed file to ↓
 └─ ReportSink
     ├─ SegmentEncoder → SegmentSender   rows for fbmcp-c, binary over HTTP
     ├─ NdjsonRecordWriter → ChunkPipe → fbmdr   rows for every other reporter
     ├─ SummaryAggregator → SummaryReport → fbmdr   the summary rows
     ├─ CategoryAggregator → CategoryReport → fbmdr   the category rows
     └─ RuleCollector → RuleEngine → RuleReport → fbmdr   rule rows and rule summaries
```

A run reports what happens through one interface, `IRunObserver` (`src/Fbmcp.Pipeline/RunEvents.cs:24`). Two observers exist:

- `AuditObserver` writes the events to the audit trail.
- `RemoteEventsObserver` streams them to fbmcp-c.

The service uses both at once through `CompositeObserver`.

## Rules that shape the code

- **A run never throws for bad input or a library error.** It returns a `RunResult` with a status and an error, and it always writes `run.json` (`WorkflowRunner.cs:209-264`). Only a failing audit trail stops it, because work must not go unrecorded.
- **The native libraries are configured only through the config.** Every native struct field has a config key or a stated reason in `Config/Native/NativeParity.cs`, and tests fail when the C headers gain a field without one.
- **Structs mirror the C headers exactly.** `scripts/abi_probe.c` prints the C layouts and `tests/Fbmcp.Native.Tests/AbiTests.cs` compares them with the C# mirrors.
- **Defaults are the native libraries' defaults.** A key left out behaves as the library does without it.
- **Packages are NativeAOT.** Every project is AOT-compatible, and JSON uses source generation. Only the CLI turns AOT on (`-p:FbmcpAot=true`).

## Tests

| Project | What it checks |
|---|---|
| `tests/Fbmcp.Native.Tests` | Smoke tests against the real libraries, ABI layouts, version checks, plugin loading. |
| `tests/Fbmcp.Config.Tests` | Loading, layers, hashes, schema, validation, native parity, instance folders. |
| `tests/Fbmcp.Pipeline.Tests` | End-to-end runs on generated ZIPs and fbme's CAB fixtures: every strategy, the bridge, terminals, summaries, cycles, segments. |
| `tests/Fbmcp.Audit.Tests` | Tampering in every form is detected. |
| `tests/Fbmcp.Remote.Tests` | The client, sync, serve and remote CLI against `FakeApi`, an in-memory API. |
| `tests/Fbmcp.Cli.Tests` | The commands, run in-process. |

Related: [system.md](system.md), [data-flow.md](data-flow.md).
