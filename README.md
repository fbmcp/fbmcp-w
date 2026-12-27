# fbmcp-w

`fbmcp-w` is the ingestion and workflow execution agent for `fbmcp-suite`. Built on .NET 10 (published as a NativeAOT `fbmcp` executable), it reads archives, files, Excel workbooks, HTTP APIs, databases, and external plug executables, applies filtering, derivations, aggregations, and business rules, writes an HMAC-signed audit trail, and ships data to `fbmcp-c` or configured `fbmdr` reporters.

For the full documentation map, see [index.md](./index.md).

## Prerequisites

- .NET SDK `10.0.100` or compatible (`global.json`).
- CMake, a C11/C++20 compiler, and platform packaging tools (`patchelf` on Linux; `install_name_tool` and `codesign` on macOS).
- Sibling native engine repositories checked out alongside `fbmcp-w` (or pointed to by `FBMCP_SRC`): `fbme`, `fbmp`, `fbma`, `fbmq`, and `fbmdr` (pinned in `.github/dependencies.env`, currently `v4.1.0`).
- System `libzstd` at runtime for segment compression.
- For `fbma` (API sources): `libcurl`. For `fbmq` (database sources): `libpq`, SQLite, DuckDB, MariaDB Connector/C, and unixODBC (on Ubuntu, `scripts/install-source-deps.sh` installs these).
- Node.js when running release packaging (`scripts/package.sh` / `scripts/harden.mjs` / `scripts/verify-dist.mjs`).

## Build and Test

1. Build the five native shared libraries (`libfbme`, `libfbmp`, `libfbma`, `libfbmq`, `libfbmdr`) plus `abi.json` and `versions.json` into `native/<rid>/`:

```bash
# macOS (ARM64) or Linux (x64 / ARM64)
scripts/build-native.sh
```

2. Build and test the managed solution:

```bash
dotnet build fbmcp-w.slnx -c Release
dotnet test fbmcp-w.slnx -c Release
```

3. Run the CLI from source:

```bash
dotnet run --project src/Fbmcp.Cli -- version
dotnet run --project src/Fbmcp.Cli -- validate --config examples/fbmcp.json
```

## Release Packaging (NativeAOT)

`scripts/package.sh` runs the test suite, publishes `src/Fbmcp.Cli` as a NativeAOT binary (`-p:FbmcpAot=true -p:FbmcpIntegrityEnforce=true`), stages the binary, native libraries, schemas, OpenAPI spec, examples, and license, signs `integrity.json` using `INTEGRITY_SIGNING_KEY`, verifies the staged directory, smoke-tests `fbmcp version`, and archives `artifacts/fbmcp-w-<version>-<platform>.tar.gz` with its `.sha256` checksum.

```bash
INTEGRITY_SIGNING_KEY=... scripts/package.sh
```

Set `FBMCP_SKIP_TESTS=1` to skip the `dotnet test` step during packaging.

## Format and Lint

```bash
scripts/lint.sh                        # check every source file (needs uv)
scripts/lint.sh --fix                  # fix what the tools can fix
git config core.hooksPath .githooks    # once per clone: run the check before every commit
```

## Documentation

See [index.md](./index.md) for the complete index of architecture documents, agent rules, and per-feature references.
