# The `fbmcp` command line

Every feature is reached through one program, `fbmcp` (`src/Fbmcp.Cli/CliApp.cs`). The instance config is `--config <file>`, else `$FBMCP_CONFIG`, else `./fbmcp.json`.

## Commands

| Command | What it does | Audited |
|---|---|---|
| `fbmcp version` | Prints the versions of fbmcp-w, fbme, fbmp and fbmdr (with fbmdr's features). | no |
| `fbmcp run -w <id> -a <archive>… [--set k=v] [--json]` | Runs one workflow on the archives. `--json` prints the full result. | yes |
| `fbmcp cycle [-a <archive>…] [--json]` | Runs every workflow on the archives (or on `cycle.inputDir`), then backs the archives up. | yes |
| `fbmcp validate [-w <id>] [--set k=v] [--no-native]` | Checks the instance config and the workflows. `--no-native` skips the checks that load the libraries. | yes, when the trail can be written |
| `fbmcp config show [-w <id>] [--set k=v] [--sources]` | Prints the effective config, defaults filled in, `${env:}` references not expanded. `--sources` shows which layer set each value. | no |
| `fbmcp config schema instance\|workflow` | Prints a JSON Schema. | no |
| `fbmcp config sync\|pull\|push [-w <id>]` | Syncs workflow configs with fbmcp-c. | yes |
| `fbmcp config diff -w <id>` | Shows how the local config differs from the remote one, secrets hidden. | no, but needs a writable trail |
| `fbmcp workflow list` | Lists the workflow files with their latest revision and hash. | no |
| `fbmcp workflow history <id>` | Lists the saved revisions, oldest first. | no |
| `fbmcp workflow snapshot <id>` | Records the file as a new revision if it changed. | yes |
| `fbmcp audit verify` | Checks the whole audit trail. Exit code 1 if it is broken. | no |
| `fbmcp audit export --run <runId> [-o file]` | Prints everything the trail holds about one run, as JSON. | no |
| `fbmcp audit ship` | Sends the audit entries fbmcp-c does not have yet. | no, but needs a writable trail |
| `fbmcp sandbox --dir <dir> --input <name> [--max-detail N]` | Runs a workflow config from stdin on one input in a private folder and prints what it found, line verdicts included, as JSON. Used by fbmcp-c's sandbox ([sandbox.md](sandbox.md)). | no |
| `fbmcp serve` | Runs as a service: remote work, config sync and scheduled cycles. | yes |
| `fbmcp license status [--json]` | Shows the license state of fbmcp-w, fbme, fbmp and fbmdr ([licensing.md](licensing.md)). | no |
| `fbmcp license verify <file> [-p fbmcp-w\|fbme\|fbmp]` | Verifies one license file offline. | no |

"Audited" commands write `command.started` and `command.finished` and refuse to start when the audit trail cannot be written. `validate` records itself only when it can.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | Succeeded. |
| 1 | Failed (or the audit trail is broken, for `audit verify`). |
| 2 | The config is invalid. |
| 3 | Partly succeeded: some archives or files failed. |
| 4 | A license is missing or not usable. |
| 130 | Cancelled (Ctrl+C or SIGTERM). |

Ctrl+C and SIGTERM cancel the command. `serve` then has up to 60 seconds to report running work and send the audit trail (`CliApp.cs:42`).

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
