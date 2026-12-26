# Packaging and running as a service

## Platforms

| Platform | State |
|---|---|
| macOS ARM64 (macOS 15+) | Built, tested and packaged in CI. |
| Linux x64 and ARM64 | Built, tested and packaged in CI. |
| Windows x64 | Built and tested in CI. |

## The package

```sh
scripts/build-native.sh && scripts/package.sh
```

This writes `artifacts/fbmcp-w-<version>-<platform>.tar.gz` (`macos-arm64`, `linux-x64` or `linux-arm64`; `windows-x64.zip` from `package.ps1`) and its `.sha256`. The package holds:

- `fbmcp`, a NativeAOT binary, so no .NET is needed to run it;
- `runtimes/<rid>/native/` with fbme, fbmp, fbmdr, fbma and fbmq (and DuckDB on Linux);
- `schema/`, `api/openapi.yaml`, `examples/`, `LICENSE`, `README.md`, `SHA256SUMS`.

The script runs the tests first (skip with `FBMCP_SKIP_TESTS=1`) and smoke-tests the package with `fbmcp version`. libzstd is not in the package; install it on hosts that send segments.

Workflows that read an API or a database need the system's client libraries. Without them everything else still works, and `fbmcp version` names the missing one:

| System | Install |
|---|---|
| Debian, Ubuntu | `apt install libcurl4 libpq5 libmariadb3 libodbc2 tdsodbc libsqlite3-0`. libpq must be 17 or newer, so Ubuntu 24.04 needs postgresql.org's package source. |
| macOS | `brew install libpq mariadb-connector-c unixodbc freetds duckdb` |
| Windows | Not packaged yet: sources do not work there. |

On macOS the binary is not signed or notarized. Remove the quarantine flag from a downloaded copy: `xattr -dr com.apple.quarantine <folder>`.

## Setting up an instance

1. Copy `examples/fbmcp.json` and `examples/workflows/` to the instance folder.
2. Give it its own `instanceId`. Two instances on one machine also need their own work, audit, backup and input folders.
3. Set `backup.dir` and `backup.mode`. For scheduled cycles set `cycle.inputDir` and `cycle.intervalSec`.
4. Put the audit key in the environment, never in the file: `FBMCP_AUDIT_KEY`, 32 or more random characters (`openssl rand -hex 32`).
5. To read websites, install the programs of fbmcp-plugs and list them in `runtime.plugs` ([plugs.md](plugs.md)).
6. For fbmcp-c: set `remote.enabled`, `remote.baseUrl`, `remote.workflows`, `runtime.allowedInputRoots`, and the agent token in `FBMCP_API_TOKEN`. List what pulled workflows may use: `runtime.allowedOutputRoots`, `allowedReportHosts`, `allowedEnv` and `allowedPlugins`, and for APIs and databases `allowedApiHosts`, `allowedHttpApiHosts` and `allowedConnections` ([sources.md](sources.md)).
6. Put the license files in `license.dir`: `fbmcp-w.lic`, `fbme.lic`, `fbmp.lic`, `fbmdr.lic`, and `fbma.lic` or `fbmq.lic` for APIs or databases. Check them with `fbmcp license status`.
7. Check it: `fbmcp validate -c /path/to/fbmcp.json`.

Run fbmcp-w as a dedicated user that can read the input folders and write its own folder.

## Running as a service

`fbmcp serve --config /path/to/fbmcp.json` runs until it is stopped. Start it with the system's service manager. On macOS, a launchd daemon:

```xml
<key>ProgramArguments</key>
<array>
  <string>/usr/local/opt/fbmcp-w/fbmcp</string><string>serve</string>
  <string>--config</string><string>/usr/local/var/fbmcp/fbmcp.json</string>
</array>
<key>UserName</key><string>_fbmcp</string>
<key>RunAtLoad</key><true/>
<key>KeepAlive</key><true/>
```

Give the service `FBMCP_AUDIT_KEY` and `FBMCP_API_TOKEN` through its environment, from a file only that user can read. On SIGTERM, `serve` cancels running work, reports it, sends the remaining audit entries and exits.

## Environment variables

| Variable | Effect |
|---|---|
| `FBMCP_CONFIG` | The instance config when `--config` is not given. |
| `FBMCP__…` | Config overrides. |
| `FBMCP_CPU_CORES` | The cores the agent may keep busy, for example a container quota. |
| `FBMCP_SEGMENTS=0` | Send rows for fbmcp-c through fbmdr's http reporter instead of segments. |
| `FBMCP_SEGMENT_WINDOW` | Segment requests in flight per process (default 16). |
| `FBMCP_W_LICENSE`, `FBMCP_W_LICENSE_FILE` | fbmcp-w's license token, or its file. |
| `FBMCP_SRC` | Where `build-native.sh` finds the sibling repositories. |

Related: [native-interop.md](native-interop.md), [remote-agent.md](remote-agent.md), [licensing.md](licensing.md).
