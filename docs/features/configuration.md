# Configuration

`fbmcp-w` separates machine-local instance configuration (`fbmcp.json`) from workflow definitions (`workflows/<id>.json`). All loading, merging, hashing, validation, and schema generation live in `src/Fbmcp.Config`.

## Instance Config (`fbmcp.json`, `schemaVersion: 1`)

`InstanceConfig` is local to the worker machine and is never synced from `fbmcp-c`. Relative paths are resolved relative to the folder containing `fbmcp.json`.

Top-level sections:
- `schemaVersion`: Must be `1`.
- `instanceId`: Required unique identifier (1–128 characters: letters, digits, `.`, `_`, `-`). Used as the agent ID toward `fbmcp-c` and stamped on every reported row.
- `workflowsDir`: Directory containing `<id>.json` workflow files (default `./workflows`).
- `runtime`: Concurrency (`maxConcurrentRuns`, default `4`), `workDir` (default `./work`), `httpsProxy`, `httpsProxyAuthorization`, `noProxyHosts`, `plugs`, and remote-mode allowlists (`allowedInputRoots`, `allowedPlugins`, `allowedEnv`, `allowedOutputRoots`, `allowedReportHosts`, `allowedApiHosts`, `allowedHttpApiHosts`, `allowedConnections`).
- `native`: Optional explicit file or folder paths for `fbme`, `fbmp`, `fbmdr`, `fbma`, `fbmq`, and `checkVersions` (default `true`).
- `audit`: `dir` (default `./audit`), `hmacKey` (`${env:NAME}`), and `allowUnsigned` (default `false`).
- `remote`: `enabled` (default `false`), `baseUrl`, `auth` (`type`: `bearer` or `apiKey`, `token`, `headerName` default `X-Api-Key`), `sync.intervalSec` (default `300`), and `workflows` list.
- `backup`: `dir` (default `./backup`), `mode` (`copy` or `move`, default `copy`), and `retentionDays` (optional UTC days).
- `cycle`: `inputDir`, `patterns` (default `["*"]`), `recursive` (default `false`), `settleSec` (default `30`), and `intervalSec` (default `0`).
- `license`: `dir` (default `./licenses`) and optional explicit paths (`path`, `fbmePath`, `fbmpPath`, `fbmaPath`, `fbmqPath`, `fbmdrPath`).

## Workflow Config (`workflows/<id>.json`, `schemaVersion: 10`)

Workflow IDs must match `^[a-z0-9][a-z0-9_-]{0,63}$` and match the file name.

Top-level sections:
- `schemaVersion`: Must be `10`.
- `id`, `revision`, `description`.
- `source`: Optional external input (`api`, `db`, or `plug`) and `schedule`. When null, the workflow reads archives/files via `extract` and `parse`.
- `extract`: Archive/file kind, folder, `match`, `nested`, `strategy`, `callback`, `folderOutput`, `ioMode`, `hints`, `sheets`, `skipRows`.
- `parse`: `context`, `parser` (default `"lines"`), `settings`, `options`, `decimal` (`"."` or `","`), `filter` (`FilterNode`), `plugins`.
- `report`: Pass-through `fbmdr` config JSON plus `attributes` (list of parsed attribute names to report as text columns).
- `bridge`: `duplicateAttributes` (`first`, `last`, or `array`, default `first`).
- `terminal`: Terminal identity resolution (`source`, `pattern`, `file`, `archive`, `kind`, `encoding`, `maxFileKb`, `onMissing`).
- `summary`: `groupBy` (default `["terminal", "day"]`) and `reporters`.
- `categories`: `entries` and `reporters`.
- `rules`: `entries`, `conditions`, `rowReporters`, `summaryReporters`.
- `dataset`: `shape`, `dedupe`, `key`, `fields`, `group`, `source`, `labels`, `subject`, `views`, `order`, `dashboard`.
- `derive`: Ordered list of row-level derivations.
- `audit`: `hashFiles` (compute SHA-256 of files read in place).

## Layered Resolution and Overrides

`ConfigLoader` merges layers from lowest to highest priority (`LayerNames`):
1. `defaults` — Model property defaults.
2. `file` — Local JSON file (comments and trailing commas allowed via `ConfigJson.DocumentOptions`).
3. `remote` — Pulled remote JSON (when provided).
4. `env` — Environment variables:
   - Instance overrides: `FBMCP__<SECTION>__<KEY>=value` (case-insensitive path matching, `__` as separator).
   - Workflow overrides: `FBMCP__WORKFLOWS__<WORKFLOW_ID>__<SECTION>__<KEY>=value`, where `<WORKFLOW_ID>` is uppercased with `-` replaced by `_`.
5. `cli` — `--set path.to.key=value` arguments.

File and remote layers deep-merge objects key by key (arrays and scalars replace). `env` and `cli` overrides replace the entire value at their resolved path. Scalar text values starting with digits, `-`, `[`, `{`, `"`, `true`, `false`, or `null` are parsed as JSON; all other values remain strings.

## Environment References (`${env:}`)

`EnvReferences` expands `${env:NAME}` and `${env:NAME:-default}` inside string values:
- `LoadedConfig<T>.Config` keeps references unexpanded. Hashing, `config show`, `WorkflowStore` history, `run.json`, and audit entries use `Config` so secrets never leak to disk or logs.
- `LoadedConfig<T>.Resolved` expands all references against the environment. Missing variables without a default produce a validation error.

## Canonical Hashing and Workflow History (`WorkflowStore`)

- `CanonicalJson` serializes `Config` with recursively sorted keys and computes its lowercase SHA-256 hash (`LoadedConfig<T>.Hash`). The `revision` field is excluded from workflow content hashes.
- `WorkflowStore` stores immutable workflow snapshots under `<workflowsDir>/history/<id>/<000001>.json` guarded by `history/.lock` (30-second acquisition timeout) and atomic temp-file writes.
- Revisions carry `revision`, `hash`, `origin` (`local`, `remote`, or `local-overridden`), `actor`, `savedAt`, and the full unexpanded `config`.
- `Snapshot()` records a new revision only when the canonical hash differs from the latest saved revision.
- `ConfigSchema.Instance()` and `ConfigSchema.Workflow()` generate JSON Schemas directly from the config models (exposed by `fbmcp config schema`).
