<!-- Copyright (c) 2026 Ioannis Brant-Ioannidis -->
<!-- SPDX-License-Identifier: MIT -->

# AGENTS.md

Rules for humans and coding agents working on fbmcp-w.

## What this is

fbmcp-w is a .NET 10 workflow orchestrator for three native libraries:

1. **fbme** extracts files from archives.
2. **fbmp** parses the extracted log files into records.
3. **fbmdr** reports the records (CSV, JSON, XLSX, SQLite, DuckDB, HTTP).

It runs from a CLI or as a service that takes work from a remote API. The design and all decisions are in [docs/plan.md](docs/plan.md). Read it before changing behavior.

## Build and test

The native libraries and the fbmdr C# binding come from the sibling repos `../fbme`, `../fbmp` and `../fbmdr`. Set `FBMCP_SRC` (shell) or `FbmcpSrc` (MSBuild) if they are somewhere else.

```sh
scripts/build-native.sh          # builds the three libraries into native/<rid>/ (Windows: scripts\build-native.ps1)
dotnet build
dotnet test
scripts/package.sh               # NativeAOT release package in artifacts/ (Windows: scripts\package.ps1)
```

- Run `scripts/build-native.sh` again after any change in a sibling repo. The tests check that the C# structs match the C headers, so a stale build fails fast.
- Supported platforms: macOS ARM64 and Windows x64 (see docs/plan.md, Q8). The Windows scripts and CI job have not run yet; say so whenever you touch them.
- Packages are NativeAOT. Keep every project free of trimming and AOT warnings, and enable AOT only in the CLI (`-p:FbmcpAot=true`), never globally.

## Layout

| Path | What |
|---|---|
| `src/Fbmcp.Native/` | P/Invoke for fbme and fbmp, the native library loader, and safe managed wrappers. fbmdr comes from its own binding project (`../fbmdr/bindings/csharp/Fbmdr`). |
| `src/Fbmcp.Config/` | Config model, loading and layers, `${env:}` references, canonical hash, workflow store and history, validation, JSON Schema, and the mapping to native settings (`Native/NativeMapping.cs`, `Native/NativeParity.cs`). |
| `src/Fbmcp.Pipeline/` | Runs: input checks, the extract strategies and the fbme → fbmp bridge (`Extraction.cs`), the fbmp → NDJSON → fbmdr bridge (`NdjsonRecordWriter.cs`, `ReportSink.cs`), terminals (`TerminalResolver.cs`), summaries (`Summary.cs`), output locks, results and events (`WorkflowRunner.cs`), cycles and backups (`Cycle.cs`). |
| `src/Fbmcp.Audit/` | The audit trail: entry format and hash chain (`AuditEntry.cs`), the locked, flushed writer (`AuditTrail.cs`), the verifier and export (`AuditVerifier.cs`), config diffs with secrets hidden (`JsonDiff.cs`). |
| `src/Fbmcp.Remote/` | fbmcp-w's side of the remote API: DTOs (`Contract.cs`, mirror of `docs/api/openapi.yaml`), the HTTP client (`HttpRemoteApi.cs`), config sync (`ConfigSync.cs`), the serve loop (`AgentService.cs`), event streaming, the work ledger, audit shipping. |
| `src/Fbmcp.Cli/` | The `fbmcp` command line. |
| `tests/Fbmcp.Native.Tests/` | Smoke tests against the real libraries, and ABI checks of every mirrored struct. |
| `tests/Fbmcp.Config.Tests/`, `tests/Fbmcp.Cli.Tests/` | Config, validation, parity and CLI tests. |
| `tests/Fbmcp.Remote.Tests/` | Client, sync, serve and remote CLI tests against `FakeApi`, an in-memory stand-in for the API (tests only). |
| `tests/Fbmcp.Audit.Tests/` | Tamper tests: every way of changing the trail must be detected. |
| `tests/Fbmcp.Pipeline.Tests/` | End-to-end runs against the real libraries, with generated ZIPs and fbme's CAB fixtures. |
| `examples/` | An example instance config and workflow. Tests check that they stay valid. |
| `docs/schema/` | JSON Schemas of the config files, generated from the model. |
| `scripts/build-native.sh`, `scripts/build-native.ps1` | Build the native libraries, the ABI and version probes, and fbmp's example plugin for the tests. |
| `scripts/version_probe.c` | Prints the versions the libraries report; embedded and checked at startup. |
| `scripts/package.sh`, `scripts/package.ps1` | Build and smoke-test a release package. |
| `docs/deploy.md` | Installing, configuring and running as a service. |
| `scripts/abi_probe.c` | Prints `sizeof` and `offsetof` of the C structs that fbmcp-w mirrors. |
| `docs/api/openapi.yaml` | The remote API contract. The API itself is built separately. |
| `docs/plan.md` | Requirements analysis, architecture, decisions, delivery phases. |

## Rules

- **Mirrored structs match the C headers exactly.** Same field order, same types, field names in PascalCase of the C name (`archive_count` → `ArchiveCount`). Every mirrored struct is listed in `scripts/abi_probe.c` and checked by a test. Add a struct to both, or to neither.
- **Never copy the fbmdr binding.** Use the project reference, so there is one C# mirror of the fbmdr ABI.
- **No exception crosses into native code.** Callbacks catch everything, stop the native call, and rethrow after it returns.
- **Every native handle is a `SafeHandle`.** Nothing native is freed by hand outside its handle class.
- **Native strings are UTF-8.** Use `Utf8Arena` for strings passed in, and copy strings out before the native object that owns them is freed.
- **A new native setting needs a config key.** Add it to the model, to `NativeMapping` and to `NativeParity`; the parity tests fail until all three agree.
- **Config defaults are the native defaults.** Never pick a different default in fbmcp-w.
- **Secrets stay as `${env:NAME}`.** Show, hash, store and audit the config with references in place; only the resolved copy used to run has them replaced, and it is never logged.
- **Regenerate the schemas after a model change:** `dotnet run --project src/Fbmcp.Cli -- config schema instance > docs/schema/fbmcp.schema.json`, and the same with `workflow` into `docs/schema/workflow.schema.json`. A test fails while they are stale.
- **Load parser plugins only through `FbmpPluginRegistry`.** fbmp's registry is process-wide; never load or unload a plugin directly.
- **Shared folders are locked.** The audit trail and the workflow history take a lock file for every write, so the CLI and the service can run at once.
- **Every row carries the standard columns** (`Config/Native/ReportColumns.cs`, docs/plan.md 10.3). Change them in that one list; the bridge writes their values.
- **Every instance has its own `instanceId` and folders.** Never fall back to the machine name.
- **A backup never deletes an original it has not checked.** Copy, compare the SHA-256 with the one recorded at analysis, then (move mode) delete.
- **Check both fbmp statuses.** A failed input can leave the overall results status `Ok`; read the input's status too.
- **A run never throws for bad inputs or library errors.** It returns a result with a status and an error, and still writes `run.json`.
- **The audit trail is append-only and fails closed.** Never rewrite or delete entries in code. A command that changes state (run, snapshot, later sync) must stop when the trail cannot be written. Audit data never holds secrets: use `JsonDiff` for config changes, and names, not values, for overrides.
- **New audited events need a type name and a test** that they appear and that `audit verify` still passes.
- **The API server is not built here.** Change the contract in `docs/api/openapi.yaml` and `src/Fbmcp.Remote/Contract.cs` together, and keep `FakeApi` in step for the tests.
- **Only outbound calls (Q1).** fbmcp-w never listens on a port.
- **Credentials never leave the request headers.** No token in logs, exceptions, the audit trail or the User-Agent.
- Every behavior change needs a test. Bugs found in review get a regression test.
- Code style: .NET defaults, `PascalCase` for types and members, `_camelCase` for private fields, file-scoped namespaces, comments explain why rather than what.
- Git: Conventional Commits (`feat:`, `fix:`, `refactor:`, `chore:`, `test:`, `docs:`). Do not commit or create branches unless asked to.
