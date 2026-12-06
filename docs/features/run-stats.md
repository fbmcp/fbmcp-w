# Run statistics

Every run records what it cost. The numbers are in the run result and, for CPU and memory, in events while the run goes on.
fbmcp-c stores both as they come, and the portal's run page shows them (`src/Fbmcp.Pipeline/RunStats.cs`).

## `stats` in the run result

`RunResult.Stats` is written to `run.json`, to the CLI's `--json` output and to the `run.result` event, as `stats`:

| Key | Meaning |
|---|---|
| `files` | Files read, and `filesFailed`: how many of them failed |
| `records` | Log records (lines) read, the sum of each file's `recordsSeen` |
| `bytes` | Size of the archives read |
| `rows` | Rows written (`report.rowsOut`), and `rejected`: rows the workflow refused |
| `durationMs` | Start to finish of the run |
| `rowsPerSec` | `rows` over the whole run; left out for a run under one second or without rows |
| `cpuAvgPct`, `cpuPeakPct` | CPU use of the fbmcp-w process, as a share of all cores (0-100), averaged and at its peak over the run |
| `ramPeakBytes` | Peak working set of the process |

## `run.resources` events

A run reads the process's CPU and memory when it starts, every 3 seconds (`WorkflowRunner.ResourceInterval`) and when it
ends, and sends each reading as a `run.resources` event: `{ "cpuPct": 41.5, "ramBytes": 512000000 }`. The first reading has
no `cpuPct`, as CPU is measured between two readings. The portal draws them as a line. The audit trail does **not** record
them: they are telemetry every few seconds, not facts to keep in a signed trail.

The numbers are the whole process's, not one run's: runs that overlap (`runtime.maxConcurrentRuns` above 1, or a cycle's
runs one after another with other work between them) show the same process, so read them as "the agent was this busy while
the run went on".

Related: [remote-agent.md](remote-agent.md), [cycles-and-backups.md](cycles-and-backups.md).
