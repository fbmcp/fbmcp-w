# fbmcp-w

fbmcp-w is the worker of the fbmcp system. It runs workflows on log archives, APIs and databases: **fbme** extracts the files, **fbmp** parses and filters the log lines, **fbma** reads web APIs, **fbmq** reads databases, and **fbmdr** reports the matched rows to files, databases or HTTP APIs. It runs from the command line or as a service that takes work from fbmcp-c, and it keeps a signed, hash-chained audit trail of everything it does.

fbmcp-w runs next to the archives, calls the three native libraries in-process, and sends rows, summaries, run events and audit entries to [fbmcp-c](../fbmcp-c), which serves the [daph](../daph) portal.

## Build and test

Requirements: .NET 10 SDK, CMake 3.24+, a C/C++20 compiler, and the sibling repositories `../fbme`, `../fbmp`, `../fbma`, `../fbmq`, `../fbmdr` (or set `FBMCP_SRC`). fbma needs libcurl; fbmq needs libpq for PostgreSQL.

```sh
scripts/build-native.sh   # builds libfbme, libfbmp, libfbma, libfbmq, libfbmdr into native/<rid>/
dotnet build
dotnet test
scripts/package.sh        # NativeAOT release package in artifacts/
```

## Run

```sh
cd examples
export FBMCP_AUDIT_KEY=...            # 32+ random characters
fbmcp validate
fbmcp run --workflow driver-logs --archive /path/to/setup.zip
fbmcp audit verify
fbmcp serve                           # with remote.enabled or scheduled cycles
```

Exit codes: 0 succeeded, 1 failed, 2 invalid config, 3 partially succeeded, 4 license missing or not usable, 130 cancelled.

fbmcp-w, fbme, fbmp, fbma, fbmq and fbmdr each need a license file in `licenses/` (`fbmcp license status` shows them).

Platforms: macOS ARM64 (macOS 15+), Linux x64 and ARM64, Windows x64.

## Documentation

- **Overview:** [system](docs/system.md), [architecture](docs/architecture.md), [data flow](docs/data-flow.md)
- **Commands and configuration:** [cli](docs/features/cli.md), [configuration](docs/features/configuration.md)
- **Input:** [extraction](docs/features/extraction.md), [sources: APIs and databases](docs/features/sources.md), [plugs: websites](docs/features/plugs.md), [terminals](docs/features/terminals.md), [record batches](docs/features/record-batches.md)
- **Output:** [bridge](docs/features/bridge.md), [segments](docs/features/segments.md), [summaries](docs/features/summaries.md), [categories](docs/features/categories.md), [rules](docs/features/rules.md), [datasets](docs/features/datasets.md), [measures](docs/features/measures.md)
- **Operation:** [cycles and backups](docs/features/cycles-and-backups.md), [remote agent](docs/features/remote-agent.md), [config sync](docs/features/config-sync.md), [sandbox](docs/features/sandbox.md), [run stats](docs/features/run-stats.md), [run report](docs/features/run-report.md)
- **Trust and safety:** [audit trail](docs/features/audit-trail.md), [safety](docs/features/safety.md), [workflow policy](docs/features/workflow-policy.md), [licensing](docs/features/licensing.md)
- **Runtime:** [native libraries](docs/features/native-interop.md), [deployment](docs/features/deployment.md)
- **Performance:** [overview](docs/performance/overview.md), [shared native contexts](docs/performance/shared-native-contexts.md), [in-place batching](docs/performance/in-place-batching.md), [streaming](docs/performance/streaming-and-back-pressure.md), [columnar records](docs/performance/columnar-records.md), [segment encoding](docs/performance/segment-encoding.md), [avoided work](docs/performance/avoided-work.md)
- **Contracts:** [agent API](docs/api/openapi.yaml), [config schemas](docs/schema/)
