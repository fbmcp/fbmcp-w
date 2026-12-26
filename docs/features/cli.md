# CLI Reference

The `fbmcp` executable is built from `src/Fbmcp.Cli` using `System.CommandLine`. Every invocation runs `StartupIntegrity.VerifyOnStartup()` before command parsing. Process termination timeout on `Ctrl+C` / `SIGTERM` is 60 seconds so `serve` can finish reporting active runs and ship pending audit entries.

## Global Options

- `--config`, `-c <path>` (recursive): Path to the instance config file. Defaults to `$FBMCP_CONFIG`, or `./fbmcp.json` if unset (built-in defaults are used when `./fbmcp.json` does not exist and no explicit path was given).

## Exit Codes (`ExitCodes.cs`)

| Code | Name | Meaning |
| --- | --- | --- |
| `0` | `Ok` | Command succeeded. |
| `1` | `Failed` | Runtime, native library, remote API, audit trail, or integrity failure. |
| `2` | `InvalidConfig` | Invalid instance or workflow configuration, policy violation, or missing required argument. |
| `3` | `PartialSuccess` | Run or cycle completed with at least one failed archive, file, or backup. |
| `4` | `LicenseError` | Worker or module license is missing, expired, invalid, or rejected. |
| `130` | `Cancelled` | Command or run was cancelled (`Ctrl+C` / `SIGTERM`). |

## Commands

### `fbmcp version`

Loads the instance config and initializes `fbme`, `fbmp`, and `fbmdr`. Prints versions of `fbmcp-w`, `fbme`, `fbmp`, and `fbmdr` (with features), then attempts to load `fbma` and `fbmq` via `NativeLibraries.LoadSource()` (printing `unavailable` if a source library or its OS dependency is not installed).

### `fbmcp run`

Runs one workflow on archives/files or on its configured source.
- `-w`, `--workflow <id>` (required): Workflow ID.
- `-a`, `--archive <path>` (repeatable): Input archive or file path. Required when `workflow.source` is null; rejected when `workflow.source` is set.
- `--set <path=value>` (repeatable): Override workflow config values for this run.
- `--json`: Print the full `RunResult` JSON to stdout instead of the text summary.
- `--run-id <ulid>`: Use a pre-allocated run ID instead of generating a new ULID.

Requires a valid worker license and writable audit trail. Snapshots the workflow file into history before running and writes `<workDir>/runs/<runId>/run.json`.

### `fbmcp cycle`

Runs every archive/file workflow on a batch of archives, then copies or moves the archives to `backup.dir` and prunes old backup folders according to `backup.retentionDays`.
- `-a`, `--archive <path>` (repeatable): Explicit archive paths. When omitted, scans `cycle.inputDir`.
- `--json`: Print the `CycleResult` JSON to stdout.

### `fbmcp validate`

Validates the instance config and either all workflows in `workflowsDir` or one workflow.
- `-w`, `--workflow <id>`: Validate only this workflow.
- `--set <path=value>` (repeatable): Requires `--workflow`.
- `--no-native`: Skip checks that load the native libraries.

When native checks are enabled, validates each workflow via `NativeValidator.ValidateWorkflow()` and checks cross-workflow plugin conflicts via `NativeValidator.ValidatePluginConflicts()`. Returns exit code `2` if any errors are found.

### `fbmcp config`

- `fbmcp config show [-w <id>] [--set <path=value>...] [--sources]`: Prints the effective instance or workflow config JSON with defaults filled in and `${env:}` references unexpanded. With `--sources`, prints each leaf path and the layer (`defaults`, `file`, `remote`, `env`, `cli`, or `mixed`) that set it.
- `fbmcp config schema <instance|workflow>`: Prints the JSON Schema for `fbmcp.json` or `workflows/<id>.json`.
- `fbmcp config sync [-w <id>]`: Pulls remote workflow configs that changed (for `remote.workflows` or one workflow). Requires `remote.enabled: true` and a valid worker license.
- `fbmcp config pull [-w <id>]`: Pulls remote workflow configs unconditionally while preserving local versions in history.
- `fbmcp config diff -w <id> [--remote]`: Prints the JSON diff between the local workflow config and the remote config (with secrets masked).

### `fbmcp workflow`

- `fbmcp workflow list`: Lists workflow files in `workflowsDir` with their latest revision, 12-character config hash prefix, and description.
- `fbmcp workflow history <id>`: Lists all saved revisions of `<id>` from oldest to newest (`revision`, UTC timestamp, `origin`, `actor`, hash).
- `fbmcp workflow snapshot <id>`: Validates `<id>` and records a new local history revision if its hash changed since the latest revision.

### `fbmcp audit`

- `fbmcp audit verify`: Verifies every daily NDJSON file, sequence numbers, hash chain, HMAC-SHA-256 signatures (when `audit.hmacKey` is set), `head.json`, and all referenced `runs/<runId>.files.ndjson` files. Exits `1` if broken.
- `fbmcp audit export --run <runId> [-o|--out <file>]`: Exports all audit entries and per-file lines for `<runId>` as JSON, along with `trailVerified` status.
- `fbmcp audit ship`: Ships unshipped audit entries to `POST /audit/batches` on the remote API and updates `shipped.json`.

### `fbmcp serve`

Runs as a long-lived service until `Ctrl+C` or `SIGTERM`:
- When `remote.enabled: true`: runs `AgentService` (registers with `fbmcp-c`, syncs configs, long-polls and executes remote work, ships audit entries, reports backup storage, and runs scheduled cycles and scheduled sources).
- When `remote.enabled: false`: runs `CycleScheduler` (if `cycle.inputDir` and `cycle.intervalSec > 0`) and `SourceScheduler` (if any workflow defines `source.schedule`). Exits `2` if none of these are configured.

### `fbmcp license`

- `fbmcp license status [--json]`: Checks and prints license status for `fbmcp-w`, `fbme`, `fbmp`, `fbmdr`, `fbma`, and `fbmq`. Exits `0` when `fbmcp-w`, `fbme`, `fbmp`, and `fbmdr` are all usable, else `4`.
- `fbmcp license verify <file> [-p|--product <fbmcp-w|fbme|fbmp|fbmdr|fbma|fbmq>]`: Verifies a `.lic` file offline. Defaults to `fbmcp-w`.

### `fbmcp sandbox`

Runs an untrusted workflow config on a single uploaded file without touching external reporters, the audit trail, or process environment variables (used by `fbmcp-c`).
- `--dir <path>` (required): Private run directory containing `input/<input>`.
- `--input <name>` (required): File name inside `<dir>/input/`.
- `--max-detail <int>`: Maximum lines, rows, and rule rows returned in detail (default `5000`).
- `--max-records <int>`: Maximum records read across all files; `0` means no limit (default `50000`).

Reads the JSON request (max 1 MiB) from stdin and writes the sanitized JSON `SandboxResult` to stdout.
