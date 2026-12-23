# The `fbmcp` command line

Every feature is reached through one program, `fbmcp`. The instance config is `--config <file>`, else `$FBMCP_CONFIG`, else `./fbmcp.json`.

## Commands

| Command | What it does |
|---|---|
| `fbmcp version` | Prints the versions of fbmcp-w, fbme, fbmp, fbmdr, fbma and fbmq. For fbma and fbmq it says why when the library cannot load. |
| `fbmcp run -w <id> [-a <archive>…] [--set k=v] [--json]` | Runs one workflow on the archives, or reads its source once ([sources.md](sources.md)); a source workflow takes no `-a`. `--json` prints the full result. |
| `fbmcp cycle [-a <archive>…] [--json]` | Runs every workflow on the archives or on `cycle.inputDir`, then backs the archives up. |
| `fbmcp validate [-w <id>] [--set k=v] [--no-native]` | Checks the instance config and the workflows. `--no-native` skips the checks that load the libraries. |
| `fbmcp config show [-w <id>] [--set k=v] [--sources]` | Prints the effective config with defaults filled in. `--sources` shows which layer set each value. |
| `fbmcp config schema instance\|workflow` | Prints a JSON Schema. |
| `fbmcp config sync\|pull [-w <id>]` | Pulls workflow configs from fbmcp-c. |
| `fbmcp config diff -w <id>` | Shows how the local config differs from the remote one, secrets hidden. |
| `fbmcp workflow list` | Lists workflow files with their latest revision and hash. |
| `fbmcp workflow history <id>` | Lists the saved revisions, oldest first. |
| `fbmcp workflow snapshot <id>` | Records the file as a new revision if it changed. |
| `fbmcp audit verify` | Checks the whole audit trail. |
| `fbmcp audit export --run <runId> [-o file]` | Prints everything the trail holds about one run, as JSON. |
| `fbmcp audit ship` | Sends the audit entries fbmcp-c does not have yet. |
| `fbmcp sandbox --dir <dir> --input <name> [--max-detail N]` | Runs a workflow from stdin on one input and prints what it found as JSON. Used by fbmcp-c's sandbox. |
| `fbmcp serve` | Runs as a service: remote work, config sync and scheduled cycles. |
| `fbmcp license status [--json]` | Shows the license state of fbmcp-w, fbme, fbmp, fbmdr, fbma and fbmq. |
| `fbmcp license verify <file> [-p fbmcp-w\|fbme\|fbmp\|fbmdr\|fbma\|fbmq]` | Verifies one license file offline. |

Commands that change state write `command.started` and `command.finished` and refuse to start when the audit trail cannot be written.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | Succeeded. |
| 1 | Failed, or the audit trail is broken for `audit verify`. |
| 2 | The config is invalid. |
| 3 | Partly succeeded: some archives or files failed. |
| 4 | A license is missing or not usable. |
| 130 | Cancelled (Ctrl+C or SIGTERM). |

`serve` stops gracefully: it cancels running work, reports it, sends the remaining audit entries and exits.

## Example

```sh
$ fbmcp run -w driver-logs -a /data/setup.zip
run 01KB3Z…: succeeded
  workflow driver-logs r1 (9f2c…)
  1 archive(s), 1 file(s), 0 failed
  terminal (none): setup.zip
  1 row(s) reported, 0 rejected
  summary: 1 group(s)
  details: /srv/fbmcp/work/runs/01KB3Z…/run.json
```

Related: [configuration.md](configuration.md), [remote-agent.md](remote-agent.md), [cycles-and-backups.md](cycles-and-backups.md).
