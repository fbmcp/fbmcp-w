# Shared native contexts sized from one CPU budget

fbme and fbmp each own a thread pool inside a context. fbmcp-w shares one context per distinct set of options across every run of the process. Both libraries document their contexts as thread-safe and meant to be reused, and one context per run would give each run a thread pool sized to the whole machine.

## How

- Contexts are kept by their options record and license path, and built once even when two runs start together. They are never disposed during the process.
- The budget is `FBMCP_CPU_CORES` (for example `4.5`, a container's quota), capped at the logical core count, or else every logical core.
- Options a workflow leaves at 0 follow the budget:

| Option | Default when unset |
|---|---|
| fbme and fbmp `threads` | ceil(budget) |
| fbme `maxActiveArchives`, `maxInnerArchives` | ceil(budget): one archive in flight per core keeps the decoders busy |
| fbme `maxOpenArchives` | 2 × ceil(budget) |
| `maxCpuPercent` | the budget as a share of all cores; a smaller workflow value is kept |

All runs together stay inside one CPU budget by construction, and a bigger machine gives more throughput without retuning.

Related: [overview.md](overview.md).
