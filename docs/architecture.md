# Internal Architecture

`fbmcp-w` is a .NET 10 multi-project solution compiled to the `fbmcp` executable (NativeAOT in release packages). It coordinates five native C++ shared libraries, external plug executables, a local HMAC-signed audit trail, and an outbound HTTP client for `fbmcp-c`.

## Project Dependency Graph

```mermaid
flowchart TD
    Cli["Fbmcp.Cli (fbmcp)"] --> Remote["Fbmcp.Remote"]
    Remote --> Pipeline["Fbmcp.Pipeline"]
    Pipeline --> Config["Fbmcp.Config"]
    Pipeline --> Audit["Fbmcp.Audit"]
    Config --> Native["Fbmcp.Native"]
    Native --> Bindings["C# Bindings: Fbme, Fbmp, Fbma, Fbmq, Fbmdr"]
    Gen["Fbmcp.Config.Integrity.Generators (Analyzer/SourceGen)"] -.-> Cli
    Gen -.-> Remote
    Gen -.-> Pipeline
    Gen -.-> Config
    Gen -.-> Native
```

- **`Fbmcp.Native`**: Resolves, loads, version-checks, and attests the native C++ shared libraries (`fbme`, `fbmp`, `fbmdr`, `fbma`, `fbmq`) and wraps system `libzstd` (`Zstd.cs`). References the C# bindings directly from `$(FbmcpSrc)/<lib>/bindings/csharp/`.
- **`Fbmcp.Config`**: Defines `InstanceConfig` (`schemaVersion: 1`) and `WorkflowConfig` (`schemaVersion: 10`), layered configuration loading, `${env:}` expansion, canonical JSON hashing, `WorkflowStore` revision history, JSON Schema generation (`ConfigSchema`), config and native validators, `WorkflowPolicy`, offline `FBM1` Ed25519 licensing, and `StartupIntegrity` / `RuntimeSeal`.
- **`Fbmcp.Config.Integrity.Generators`**: Roslyn incremental source generator and diagnostic analyzer (`FBMINT001`, `FBMINT002`, `FBMINT003`). Generates `MaskedKeyVault`, `NativeKeyVault`, and `[ModuleInitializer]` witness registrations per assembly.
- **`Fbmcp.Audit`**: Implements the append-only, hash-chained, HMAC-SHA-256 signed NDJSON audit log, per-run file lists (`runs/<runId>.files.ndjson`), `head.json` truncation guard, verifier, and JSON diffing.
- **`Fbmcp.Pipeline`**: Executes workflows across archives, plain files, XLSX workbooks, HTTP APIs, databases, and plugs; computes derivations, summaries, categories, business rules, and dataset measures; encodes and ships binary segments; runs cycles and backups; executes the isolated workflow sandbox.
- **`Fbmcp.Remote`**: Implements outbound communication with `fbmcp-c`: `HttpRemoteApi`, `AgentService` (`fbmcp serve`), `ConfigSync`, `AuditShipper`, `RemoteCursorStore`, `RemoteEventsObserver`, and `WorkLedger`.
- **`Fbmcp.Cli`**: `System.CommandLine` CLI entry point (`Program.cs`, `CliApp.cs`, `ExitCodes.cs`).

## Startup and Execution Lifecycle

Every CLI invocation runs `StartupIntegrity.VerifyOnStartup()` before parsing arguments:
1. `RuntimeSeal.VerifyCryptoAndEnvironment()` runs an Ed25519 self-test, checks the SHA-512 key commitment against `MaskedKeyVault`, and verifies the `Fbmcp.Config` module witness.
2. If `integrity.json` exists next to the binary, or if the binary was built with `FbmcpIntegrityEnforce=true` (all NativeAOT release builds), `StartupIntegrity.VerifyDirectory()` verifies the Ed25519 `FBMINT1` signature on `integrity.json` and checks the size and SHA-512 digest of every listed binary file.
3. Commands that execute work (`run`, `cycle`, `serve`, `sandbox`, `config sync|pull`) verify the `fbmcp-w` license via `LicenseResolver.VerifyWorkerLicense()` and check the per-process HMAC proof via `RuntimeSeal.VerifyProof()`.
4. `NativeLibraries.Initialize()` loads `libfbme`, `libfbmp`, and `libfbmdr`, sets their binding environment variables, checks their reported versions against the embedded `native-versions/<rid>/versions.json` resource (when `native.checkVersions` is true), and executes native attestation (`fbme_attest`, `fbmp_attest`, `fbmdr_attest`). `libfbma` and `libfbmq` are loaded lazily via `NativeLibraries.LoadSource()` when an API or DB source is used.

## Data Flow Inside a Run

```mermaid
flowchart LR
    subgraph Inputs
        Arch["Archives (ZIP/CAB/Nested)"] --> FBME["fbme"]
        Files["Plain Files / XLSX"] --> Direct["Direct / XlsxWorkbook"]
        API["HTTP JSON/NDJSON"] --> FBMA["fbma"]
        DB["Postgres/MySQL/MSSQL/SQLite/DuckDB"] --> FBMQ["fbmq"]
        Plug["External Plug Binary"] --> PlugCSV["PlugRunner -> CSV"]
    end

    FBME --> FBMP["fbmp (Parse + Filter + Rule Tags)"]
    Direct --> FBMP
    PlugCSV --> FBMP

    FBMP --> Sink["ReportSink (DeriveEngine + Aggregators)"]
    FBMA --> Relay["BatchRelay"] --> Sink
    FBMQ --> Relay

    Sink --> Seg["SegmentEncoder -> SegmentSender (FC2 + zstd + FBS1)"]
    Sink --> FBMDR["fbmdr Reporters (File/SQLite/DuckDB/HTTP)"]
    Sink --> Measures["MeasureAggregator -> /ingest/measures"]
    Sink --> Summary["Summary + Categories + RuleEngine"]
    Seg --> FBMCPC["fbmcp-c /ingest/segments"]
    Measures --> FBMCPC
    Summary --> FBMDR
    Summary --> RuleSeg["RuleSegmentEncoder -> /ingest/segments"] --> FBMCPC
```

### Archive and File Runs (`WorkflowRunner` + `Extraction`)

1. `InputGuard.Check()` validates archive paths against `runtime.allowedInputRoots` and computes archive SHA-256 digests.
2. `SharedContexts` provides process-shared `FbmeContext` and `FbmpContext` instances sized from configured CPU and memory budgets.
3. `TerminalResolver` resolves the terminal identity for each archive (`none`, `machineName`, `archiveName`, or `archiveFile`). Archives missing a terminal are dropped or assigned a fallback according to `terminal.onMissing`.
4. `Extraction` reads inputs using one of three paths:
   - `extract.kind: file`: parses files directly with `FbmpSession.ParseFile()` or streams them when `extract.skipRows > 0`.
   - `extract.kind: xlsx`: opens workbooks with `XlsxWorkbook`, filters sheets by `extract.sheets`, and streams each sheet as CSV into `FbmpSession.OpenStream()`.
   - Archive kinds (`zip`, `cab`, `zipWithCab`, `cabWithZip`, `cabWithCab`): executes `auto` (in-place ranges/deflate in bounded batches up to 64 files / 64 MiB with fallback to callback), `locations` (in-place only), `callback` (streaming chunks decoupled by `CallbackReportQueue`), or `folder` (extracts to `<runDir>/extracted/`, parses, and deletes).
5. Matched batches flow into `ReportSink`, which runs `DeriveEngine`, feeds `SummaryAggregator`, `CategoryAggregator`, `RuleCollector`, and `MeasureAggregator`, and fans out rows to `SegmentEncoder` (for `fbmcp-c`) and/or `fbmdr` (for other reporters).
6. `ReportPlan.Finish()` drains the sink, seeds empty summary groups, runs `RuleEngine.Evaluate()`, writes summary/category/rule reports and rule segments, writes `<workDir>/runs/<runId>/run.json`, and posts the run report to `/ingest/runs` when configured.

### Source Runs (`SourceRunner`)

When `workflow.source` is set, `WorkflowRunner.Run()` delegates to `SourceRunner.Run()`:
- Claims an exclusive in-process lock and a cursor lease (`LocalCursorStore` in local mode or `RemoteCursorStore` in remote mode). If another read holds the source, throws `SourceBusyException` before creating a run.
- For `api`: calls `FbmaSession.ReadEach()` and posts batches through `BatchRelay` to `ReportSink`.
- For `db`: calls `FbmqSession.ReadEach()` and posts batches through `BatchRelay` to `ReportSink`.
- For `plug`: executes `PlugRunner.Fetch()`, archives original files to `<backupDir>/sources/<workflow>/<yyyy-MM-dd>/<runId>/`, parses the plug's CSV outputs with `fbmp`, and verifies row counts when unfiltered.
- Advances the cursor only after the run succeeds and all rows have been delivered.

## Remote Control Plane Loop (`AgentService`)

When `fbmcp serve` runs with `remote.enabled: true`:
1. Registers with `POST /agents/{agentId}/register` using a per-process `SessionId`, reporting native versions, license status, capabilities, and backup usage. Retries HTTP 409 for up to `DuplicateWait` (2 minutes) to tolerate rapid restarts.
2. Runs initial `ConfigSync` across `remote.workflows`, then starts five background tasks:
   - Periodic config sync (`remote.sync.intervalSec`, default 300s).
   - Periodic audit shipping (`AuditShipInterval`, default 1m) via `AuditShipper`.
   - Periodic storage reporting (`StorageReportInterval`, default 10m) via `BackupStore.Measure()`.
   - Scheduled archive cycles (`CycleScheduler`) if `cycle.inputDir` and `cycle.intervalSec > 0` are configured.
   - Scheduled source reads (`SourceScheduler`) for workflows with `source.schedule`.
3. Long-polls `GET /agents/{agentId}/work?wait=30` while holding a concurrency slot from `runtime.maxConcurrentRuns`.
4. Checks `WorkLedger` before claiming so a `workId` never executes twice, claims via `POST /work/{workId}/claim`, renews the lease in the background, streams run events via `RemoteEventsObserver`, and records completion in `WorkLedger`.
5. Hot-checks the worker license before every poll iteration; stops with exit code `4` if the license becomes unusable.

## Audit Trail and Integrity

- Every state-changing CLI command and agent action writes entries to `AuditTrail` (`<audit.dir>/<yyyy-MM-dd>.ndjson`).
- Each entry is canonicalized with sorted keys, chained via `prevHash` -> `hash` (SHA-256), and signed with HMAC-SHA-256 (`mac`) unless `audit.allowUnsigned` is enabled.
- `head.json` records the latest `seq`, `hash`, and HMAC to detect tail truncation on append or verification.
- Per-file run results are written to `runs/<runId>.files.ndjson`; their SHA-256 and line count are committed in a `run.files` entry in the main trail.
- `AuditTrail` refuses to append if it detects tampering, stopping execution rather than extending a broken chain.

## NativeAOT Packaging and Hardening

When published with `-p:FbmcpAot=true`:
- `Fbmcp.Cli` sets `PublishAot=true`, `InvariantGlobalization=true`, `StripSymbols=true`, `DebugType=none`, `StackTraceSupport=false`, and `FbmcpIntegrityEnforce=true`.
- All JSON serialization across `Fbmcp.Config`, `Fbmcp.Pipeline`, `Fbmcp.Remote`, and `Fbmcp.Cli` uses source-generated `JsonSerializerContext` classes.
- `scripts/harden.mjs` strips any `.pdb`/`.dbg`/`.dSYM` artifacts and signs `integrity.json` covering `fbmcp` and all `.so`/`.dylib`/`.dll` libraries in the staged package.
