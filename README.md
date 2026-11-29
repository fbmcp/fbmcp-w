# fbmcp-w

Orchestrator of the fbmcp libraries into workflows: **fbme** extracts archives, **fbmp** parses the logs inside, **fbmdr** reports the records.

The design, the decisions and the delivery phases are in [docs/plan.md](docs/plan.md). Rules for contributors are in [AGENTS.md](AGENTS.md).

## Install

Release packages (`artifacts/fbmcp-w-<version>-<rid>.tar.gz` from `scripts/package.sh`) need no .NET. See [docs/deploy.md](docs/deploy.md) for installing, configuring and running as a service.

## Build

Requirements: .NET 10 SDK, CMake 3.24+, a C/C++20 compiler, and the sibling repos `../fbme`, `../fbmp`, `../fbmdr` (or set `FBMCP_SRC`).

```sh
scripts/build-native.sh   # builds libfbme, libfbmp, libfbmdr into native/<rid>/
dotnet build
dotnet test
```

## Use

```sh
cd examples
export FBMCP_AUDIT_KEY=...            # 32+ characters; see docs/plan.md, section 7
dotnet run --project ../src/Fbmcp.Cli -- validate
dotnet run --project ../src/Fbmcp.Cli -- config show --workflow driver-logs --sources
dotnet run --project ../src/Fbmcp.Cli -- run --workflow driver-logs --archive /path/to/setup.zip
```

Every run is recorded in a hash-chained, signed audit trail (`audit/` next to `fbmcp.json`):

```sh
dotnet run --project ../src/Fbmcp.Cli -- audit verify
dotnet run --project ../src/Fbmcp.Cli -- audit export --run <runId>
```

With `remote.enabled` (see `docs/api/openapi.yaml` for the API it talks to):

```sh
dotnet run --project ../src/Fbmcp.Cli -- config sync
dotnet run --project ../src/Fbmcp.Cli -- serve
```

Exit codes: 0 succeeded, 1 failed, 2 invalid config, 3 partially succeeded, 130 cancelled.

Supported platforms: macOS ARM64 (macOS 15+). Windows x64 is prepared but not verified yet (see docs/plan.md).
