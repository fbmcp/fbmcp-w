# Run statistics

Every run records what it cost. The numbers are in the run result and, for CPU and memory, in events while the run goes on.

## `stats` in the run result

`stats` is written to `run.json`, to the CLI's `--json` output and to the `run.result` event:

| Key | Meaning |
|---|---|
| `files`, `filesFailed` | Files read, and how many of them failed |
| `records` | Log lines read |
| `bytes` | Size of the archives read |
| `rows`, `rejected` | Rows written, and rows the workflow refused |
| `durationMs` | Start to finish of the run |
| `rowsPerSec` | Rows over the whole run; left out for a run under one second or without rows |
| `cpuAvgPct`, `cpuPeakPct` | CPU use of the process, as a share of all cores (0-100), averaged and at peak |
| `ramPeakBytes` | Peak working set of the process |

## `run.resources` events

A run reads the process's CPU and memory when it starts, every 3 seconds and when it ends, and sends each reading as a `run.resources` event: `{ "cpuPct": 41.5, "ramBytes": 512000000 }`. The first reading has no `cpuPct`, because CPU is measured between two readings. The portal draws them as a line. The audit trail does not record them: they are telemetry, not facts for a signed trail.

The numbers are the whole process's, not one run's. Runs that overlap show the same process, so read them as "the agent is this busy while the run goes on".

Related: [remote-agent.md](remote-agent.md), [run-report.md](run-report.md).
