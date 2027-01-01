# AGENTS.md

Mandatory rules for agents working in `/Users/ioannis/Documents/GitHub/fbmcp-w`.

## Documentation Rules

1. **Code is the sole source of truth.** Verify every command, option, config field, default value, file path, exit code, protocol format, and environment variable directly in the source code and build files before documenting it.
2. **Document only implemented behavior.** Never write roadmaps, future plans, speculative designs, or placeholders (`TODO`, `TBD`, `FIXME`, "planned", "future", "coming soon", "left for later").
3. **Keep `index.md` current.** Whenever you add, rename, or remove any Markdown document in the repository, update [index.md](./index.md) in the same change.
4. **Keep `README.md` flat.** `README.md` contains only a short overview, prerequisites, build/test/packaging commands, and a link to [index.md](./index.md). Put detailed architecture and feature documentation under `docs/`.
5. **Writing style.** Use direct, technical, plain English. Avoid marketing language and rhetorical filler (do not use "not only ... but also ...", "seamlessly", "leverages", "empowers", or similar phrasing).
6. **No documents in code comments.** Never name, link to, or cite a documentation file (`*.md`) in a code comment, docstring, or configuration-file comment. Write the reason in the comment itself. When you edit a comment that names one, remove the reference. Files the program reads or packages at run time are not documentation files.

## Licensing and Integrity Protection

`src/Fbmcp.Config/Licensing/`, `src/Fbmcp.Config/Runtime/`, `src/Fbmcp.Config.Integrity.Generators/`, and the attestation checks in `src/Fbmcp.Native/NativeLibraries.cs` implement commercial license verification and runtime integrity enforcement. Do not remove, stub, mock, weaken, or bypass license checks, `RuntimeSeal`, `StartupIntegrity`, native attestation, or the `FBMINT001`/`FBMINT002`/`FBMINT003` analyzers.

## Repository Layout

- `fbmcp-w.slnx` — Solution file referencing all `src/` projects, `tests/` projects, and `../fbmdr/bindings/csharp/Fbmdr/Fbmdr.csproj`.
- `Directory.Build.props` — Shared .NET 10 settings (`TargetFramework=net10.0`, `TreatWarningsAsErrors=true`, `Version=4.1.0`, `FbmcpSrc`, integrity compiler properties).
- `Directory.Build.targets` — Limits the .NET platform check (CA1416) to Linux and macOS.
- `src/Fbmcp.Cli` — CLI entry point (`Program.cs`, `CliApp.cs`, `ExitCodes.cs`), published as `fbmcp`.
- `src/Fbmcp.Config` — Instance and workflow models, layered loader, canonical JSON hashing, `WorkflowStore`, validators, `WorkflowPolicy`, offline licensing, and startup/runtime integrity.
- `src/Fbmcp.Config.Integrity.Generators` — Roslyn source generator (`MaskedKeyVault`, `NativeKeyVault`, module-initializer witnesses) and integrity analyzers (`FBMINT001`–`FBMINT003`).
- `src/Fbmcp.Native` — Native library resolver, version/attestation verifier (`NativeLibraries`), and `libzstd` P/Invoke wrapper (`Zstd`).
- `src/Fbmcp.Pipeline` — Execution engine: `WorkflowRunner`, `Extraction`, `XlsxWorkbook`, `SourceRunner`, `PlugRunner`, `TerminalResolver`, `DeriveEngine`, `ReportPlan`, `ReportSink`, `SummaryAggregator`, `CategoryAggregator`, `Rules/`, `Measures/`, `Segments/`, `Cycle.cs`, `BackupStore`, and `Sandbox/`.
- `src/Fbmcp.Audit` — Append-only, hash-chained, HMAC-SHA-256 signed NDJSON audit trail (`AuditTrail`, `AuditVerifier`, `JsonDiff`).
- `src/Fbmcp.Remote` — Control plane HTTP client (`HttpRemoteApi`), `AgentService` (`fbmcp serve`), `ConfigSync`, `AuditShipper`, `RemoteCursorStore`, `RemoteEventsObserver`, and `WorkLedger`.
- `scripts/` — Native build (`build-native.sh`), packaging (`package.sh`), integrity signing/verification (`harden.mjs`, `verify-dist.mjs`), ABI/version probes (`abi_probe.c`, `version_probe.c`), and Ubuntu source dependency installer (`install-source-deps.sh`).
- `examples/` — Sample instance (`examples/fbmcp.json`) and workflow (`examples/workflows/*.json`) configs.
- `tests/` — Unit and integration test projects for each library (`Fbmcp.Audit.Tests`, `Fbmcp.Cli.Tests`, `Fbmcp.Config.Tests`, `Fbmcp.Native.Tests`, `Fbmcp.Pipeline.Tests`, `Fbmcp.Remote.Tests`).

## Format and Lint

- Run `scripts/lint.sh --fix` after every change; `scripts/lint.sh` must pass. The release pipeline runs it as the `lint` job, and `.githooks/pre-commit` runs it before a commit in clones where `git config core.hooksPath .githooks` is set.
- The same `scripts/lint.sh` is used in every repository of the suite, with fixed tool versions. It skips vendored and generated files.
- Run `scripts/scan.sh` before a release and after changing packages; it needs Docker and `uv`. It looks for secrets, packages with known weaknesses, and dangerous code. `.github/workflows/security.yml` runs it on pull requests, on `main`, every week and in the release pipeline. An exception (`.gitleaks.toml`, or a `nosemgrep` comment on the line) says why.

## Build and Test Commands

```bash
# Build native shared libraries from sibling repos (fbme, fbmp, fbma, fbmq, fbmdr)
scripts/build-native.sh

# Build solution (warnings are errors)
dotnet build fbmcp-w.slnx -c Release

# Run all tests
dotnet test fbmcp-w.slnx -c Release
```

## Git Rules

Do not run `git commit` or `git push` unless explicitly instructed.
