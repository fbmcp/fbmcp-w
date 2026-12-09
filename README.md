# fbmcp-w

fbmcp-w is the worker of the fbmcp system. It runs workflows on log archives: **fbme** extracts the files, **fbmp** parses and filters them, and **fbmdr** reports the matched rows to files, databases or HTTP APIs. It runs from a command line, or as a service that takes work from fbmcp-c, and it keeps a signed, hash-chained audit trail of everything it does.

In the system: fbmcp-w sits next to the archives, calls the three native libraries in-process, and sends rows, summaries, run events and audit entries to [fbmcp-c](../fbmcp-c), which serves the [daph](../daph) portal.

## Build and test

Requirements: .NET 10 SDK, CMake 3.24+, a C/C++20 compiler, and the sibling repositories `../fbme`, `../fbmp`, `../fbmdr` (or set `FBMCP_SRC`).

```sh
scripts/build-native.sh   # builds libfbme, libfbmp, libfbmdr into native/<rid>/
dotnet build
dotnet test
scripts/package.sh        # NativeAOT release package in artifacts/
```

## Run

```sh
cd examples
export FBMCP_AUDIT_KEY=...            # 32+ random characters
dotnet run --project ../src/Fbmcp.Cli -- validate
dotnet run --project ../src/Fbmcp.Cli -- run --workflow driver-logs --archive /path/to/setup.zip
dotnet run --project ../src/Fbmcp.Cli -- audit verify
dotnet run --project ../src/Fbmcp.Cli -- serve    # with remote.enabled or scheduled cycles
```

Exit codes: 0 succeeded, 1 failed, 2 invalid config, 3 partially succeeded, 4 license missing or not usable, 130 cancelled.

fbmcp-w, fbme, fbmp and fbmdr each need a license file in `licenses/` (`fbmcp license status` shows them).

Platforms: macOS ARM64 (macOS 15+), Linux x64 and ARM64. Windows x64 is built and tested in CI ([deployment.md](docs/features/deployment.md)).

## Documentation

- [docs/system.md](docs/system.md): the fbmcp system seen from fbmcp-w; the whole system is in daph's docs/system.md
- [docs/architecture.md](docs/architecture.md): the projects of this repository and how they connect
- [docs/data-flow.md](docs/data-flow.md): one log line from archive to report, step by step
- Features
  - [cli.md](docs/features/cli.md): the commands and exit codes
  - [configuration.md](docs/features/configuration.md): instance and workflow configs, layers, secrets, hashes, validation
  - [extraction.md](docs/features/extraction.md): extract strategies and routes
  - [bridge.md](docs/features/bridge.md): rows, columns and the fbmp-to-fbmdr bridge
  - [segments.md](docs/features/segments.md): rows for fbmcp-c as binary segments
  - [terminals.md](docs/features/terminals.md): finding each archive's terminal
  - [summaries.md](docs/features/summaries.md): matched rows per group
  - [categories.md](docs/features/categories.md): counting findings per category and day
  - [rules.md](docs/features/rules.md): business rules: durations and sequences across log lines
  - [datasets.md](docs/features/datasets.md): what the rows are (events, records, measurements), field roles and personal fields
  - [cycles-and-backups.md](docs/features/cycles-and-backups.md): all workflows on a set of archives, then backup
  - [remote-agent.md](docs/features/remote-agent.md): `fbmcp serve` and the agent API
  - [run-stats.md](docs/features/run-stats.md): what each run cost: time, CPU, memory
  - [run-report.md](docs/features/run-report.md): telling fbmcp-c how cycle and local runs ended
  - [sandbox.md](docs/features/sandbox.md): `fbmcp sandbox`, one config on one input for the portal's sandbox
  - [config-sync.md](docs/features/config-sync.md): keeping configs in step with fbmcp-c
  - [audit-trail.md](docs/features/audit-trail.md): the signed, hash-chained trail
  - [safety.md](docs/features/safety.md): input roots, instance ids, secrets
  - [workflow-policy.md](docs/features/workflow-policy.md): what a pulled workflow may load, read, write and send to (remote mode)
  - [native-interop.md](docs/features/native-interop.md): building, loading and checking the native libraries
  - [licensing.md](docs/features/licensing.md): offline licenses for fbmcp-w, fbme, fbmp and fbmdr
  - [deployment.md](docs/features/deployment.md): packages, platforms, running as a service
- Performance
  - [overview.md](docs/performance/overview.md): the tactics, memory bounds, and how to measure
  - [shared-native-contexts.md](docs/performance/shared-native-contexts.md)
  - [in-place-batching.md](docs/performance/in-place-batching.md)
  - [streaming-and-back-pressure.md](docs/performance/streaming-and-back-pressure.md)
  - [columnar-records.md](docs/performance/columnar-records.md)
  - [segment-encoding.md](docs/performance/segment-encoding.md)
  - [avoided-work.md](docs/performance/avoided-work.md)
- Contracts: [docs/api/openapi.yaml](docs/api/openapi.yaml) (agent API), [docs/schema/](docs/schema/) (config JSON Schemas)
