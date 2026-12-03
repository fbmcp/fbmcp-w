# Shared native contexts sized from one CPU budget

fbme and fbmp each own a thread pool inside a "context". fbmcp-w shares one context per distinct set of options across every run of the process (`src/Fbmcp.Pipeline/SharedContexts.cs`).

## Why

Both libraries document their contexts as thread-safe and meant to be reused. When each run made its own context, each run got a thread pool sized to the whole machine. Four runs at once then asked for four times the cores (`SharedContexts.cs:13-16`).

## How

- Contexts are kept in a `ConcurrentDictionary` keyed by the options record and the license path, behind `Lazy<T>`, so two runs that start together build one context. They are never disposed during the process.
- The budget is `FBMCP_CPU_CORES` (for example `4.5`, a container's quota), capped at the logical core count, or else every logical core.
- Options the workflow leaves at 0 follow the budget (`SharedContexts.cs:40-62`):

| Option | Default when unset |
|---|---|
| fbme and fbmp `threads` | ceil(budget) |
| fbme `maxActiveArchives`, `maxInnerArchives` | ceil(budget): one archive in flight per core keeps the decoders busy |
| fbme `maxOpenArchives` | 2 × ceil(budget) |
| `maxCpuPercent` | the budget as a share of all cores; a smaller workflow value is kept |

The result: all runs together stay inside one CPU budget by construction, and a bigger machine gives more throughput without retuning.

Related: [overview.md](overview.md).
