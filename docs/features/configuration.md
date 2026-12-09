# Configuration

fbmcp-w has two kinds of config file. Both are JSON with comments and trailing commas allowed. Unknown keys are errors, so a typo is reported instead of ignored (`src/Fbmcp.Config/Json/ConfigJson.cs`). The JSON Schemas are in `docs/schema/` and `fbmcp config schema instance|workflow` prints them.

## The instance config (`fbmcp.json`)

It holds the settings of one machine and process. It is never synced. Relative paths are relative to the file's folder. The model is `src/Fbmcp.Config/Model/InstanceConfig.cs`.

```jsonc
{
  "schemaVersion": 1,
  "instanceId": "lab-01",                       // required, unique; on every row; the agent id towards fbmcp-c
  "runtime": { "maxConcurrentRuns": 4, "workDir": "./work", "allowedInputRoots": ["/data/inbox"] },
  "native": { "fbme": null, "fbmp": null, "fbmdr": null, "checkVersions": true },
  "workflowsDir": "./workflows",
  "audit": { "dir": "./audit", "hmacKey": "${env:FBMCP_AUDIT_KEY}" },
  "remote": {
    "enabled": true,
    "baseUrl": "https://fbmcp-c.example",
    "auth": { "type": "bearer", "token": "${env:FBMCP_API_TOKEN}" },
    "sync": { "intervalSec": 300 },
    "workflows": ["driver-logs"]
  },
  "backup": { "dir": "./backup", "mode": "copy" },
  "cycle": { "inputDir": "/data/inbox", "patterns": ["*.cab", "*.zip"], "settleSec": 30, "intervalSec": 600 },
  "license": { "dir": "./licenses" }            // see licensing.md
}
```

## Workflow configs (`workflows/<id>.json`)

One file per workflow. The file name must equal the `id`. The model is `src/Fbmcp.Config/Model/WorkflowConfig.cs`.

| Section | Goes to | Purpose |
|---|---|---|
| `extract` | fbme, or fbmcp-w itself | Archive kind, which files to take, nested archives, the strategy. Kind `file` reads plain files and kind `xlsx` reads Excel workbooks, without fbme ([extraction.md](extraction.md)). |
| `parse` | fbmp | Parser name and settings, options, the filter, parser plugins. |
| `report` | fbmdr | fbmdr's own config (`runtime`, `reporters`), plus `attributes` ([bridge.md](bridge.md)). |
| `bridge` | fbmcp-w | `duplicateAttributes`: `first`, `last` or `array`. |
| `terminal` | fbmcp-w | How to find each archive's terminal ([terminals.md](terminals.md)). |
| `summary` | fbmcp-w + fbmdr | `groupBy` and the summary's own reporters ([summaries.md](summaries.md)). |
| `categories` | fbmcp-w + fbmdr | `entries` of derived findings and their own reporters ([categories.md](categories.md)). Requires `schemaVersion` 2. |
| `rules` | fbmp + fbmcp-w + fbmdr | Counts, durations and sequences of step lines, next to `parse.filter`, with their own reporters ([rules.md](rules.md)). Requires `schemaVersion` 3. |
| `dataset` | readers (fbmcp-c, daph) | What the rows are: `shape`, `mode` (append or snapshot), `key`, field roles and the source label ([datasets.md](datasets.md)). Requires `schemaVersion` 4. |
| `audit` | fbmcp-w | `hashFiles`: also hash files that were read in place. |

`extract` and `parse` use friendly names (`"kind": "zip"`) that map one to one onto fbme's and fbmp's C structs (`Config/Native/NativeMapping.cs`). A key left out behaves as the library does without it.

A filter node has exactly one operator: `all`, `none`, `timeRange`, `contains`, `equals`, `prefix`, `exists`, `regex`, `and`, `or`, `not`. Text operators test the raw record, or the attribute named in `attribute`:

```json
{ "and": [ { "attribute": "level", "equals": "ERROR" }, { "contains": "timeout", "caseInsensitive": true } ] }
```

Parser settings may be strings, numbers, booleans or lists. fbmp receives them as strings; lists are joined with commas (`Config/Json/Converters.cs`).

## Layers

A config is built from layers, lowest priority first (`Config/Loading/ConfigLayers.cs`):

1. Built-in defaults.
2. The local file.
3. The remote config from fbmcp-c, for workflows (it wins over the local file).
4. Environment variables: `FBMCP__RUNTIME__MAXCONCURRENTRUNS=2` for the instance, `FBMCP__WORKFLOWS__DRIVER_LOGS__EXTRACT__KIND=cab` for a workflow (upper case, `-` as `_`).
5. `--set path=value` on the command line, for example `--set parse.parser=jsonl`.

Files merge key by key. Environment and `--set` values replace the whole value at their path, objects included. `fbmcp config show --sources` prints which layer set each value. Environment overrides never take part in sync.

## Secrets: `${env:NAME}`

Any string may hold `${env:NAME}` or `${env:NAME:-default}` (`Config/Loading/EnvReferences.cs`). The config is shown, hashed, stored in history and audited with the reference in place. Only the resolved copy used to run has the value, and it is never logged.

## Hash and history

- **Hash.** The SHA-256 of the canonical JSON: defaults filled in, keys sorted, no whitespace, references in place, without `revision` and `$schema` (`Config/Loading/CanonicalJson.cs`). The same meaning always gives the same hash, and the hash never depends on a secret. It is on every report row as `config_hash`.
- **Revisions.** Each distinct hash is saved as `workflows/history/<id>/<revision>.json`, with its origin (`local`, `remote`, `local-overridden`), actor and time (`Config/Store/WorkflowStore.cs`). A run, a cycle, a sync and `workflow snapshot` record the file before they use it. The history is the authority for revision numbers. Writes take a lock file, so the CLI and the service can record at once.

## Validation

Validation has two passes:

1. **fbmcp-w's rules** (`Config/Validation/ConfigValidator.cs`). Examples: `instanceId` must be 1-128 letters, digits, `.`, `_` or `-`. Remote mode needs `runtime.allowedInputRoots`. In remote mode, the [workflow policy](workflow-policy.md) also checks each workflow against `runtime.allowedPlugins`, `allowedEnv`, `allowedOutputRoots` and `allowedReportHosts`. An attribute cannot take a standard column's name. A terminal pattern needs a group. Unknown settings of built-in parsers are warnings, because fbmp ignores them silently (`Validation/ParserCatalog.cs`).
2. **The native libraries** (`Config/Validation/NativeValidator.cs`). They build the fbme context, the fbmp session with its filter, and the fbmdr context, exactly as a run would. A wrong parser name, a bad regex or a bad reporter is caught here. Two workflows may not bring different plugins for the same parser name.

A run, a cycle and a pulled config are validated with both passes before anything is read or written.

Related: [cli.md](cli.md), [config-sync.md](config-sync.md).
