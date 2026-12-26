# Business Rules

`fbmcp-w` supports two rule types under `workflow.rules` (`src/Fbmcp.Config/Model/RulesConfig.cs` and `src/Fbmcp.Pipeline/Rules/`):
1. **Step-based rules (`rules.entries`)**: Evaluated by `fbmcp-w` during a run across matched step lines (`duration` and `sequence`).
2. **Condition rules (`rules.conditions`)**: Validated by `fbmcp-w` and evaluated by `fbmcp-c` over stored rows across runs.

## Step-Based Rules (`rules.entries`)

Each rule's step filters are compiled into native rule tags (`NativeMapping.CompileRuleTags` / `CompileFbmaRuleTags` / `CompileFbmqRuleTags`) and evaluated alongside `parse.filter` inside `fbmp`, `fbma`, or `fbmq`. Matching hits are collected by `RuleCollector` and evaluated at the end of the run by `RuleEngine.Evaluate()` (rule instances never span runs).

### Configuration Fields (`RuleConfig`)

- `name`: Unique lowercase identifier (`[a-z][a-z0-9_-]{0,63}`).
- `kind`: `duration` (time between a start step and end step) or `sequence` (2–32 ordered steps).
- `by`: Correlation key columns (`terminal`, `archive`, `file`, or `attrs.<key>`, default `["terminal"]`). Lines missing an `attrs.*` key are counted as unkeyed.
- `within`: Optional timeout duration (`ms`, `s`, `m`, `h`, parsed by `RuleDuration.TryParse`). Open instances exceeding `within` end as `timeout`.
- `onRestart`: Behavior when step 1 matches while an instance is already open for the same key:
  - `restart` (default): Ends the open instance as `abandoned` and starts a new one.
  - `parallel`: Keeps both open; subsequent steps advance the oldest open instance.
  - `ignore`: Ignores the new start line.
- `steps`: Ordered list of `{ name, filter, mode }`. Default step names are `step1`, `step2`, .... First and last steps must be `required`.
  - `required`: The instance waits for this step in order.
  - `expected`: If missing when the next `required` step arrives, marks the instance `failed`.
  - `forbidden`: If seen before the next `required` step arrives, marks the instance `failed`.
- `capture`: Copies parsed attributes (`{ step, attr, as }`, default column `<step>_<attr>`) from step lines into the rule row.
- `rows` (default `true`), `keepStepText` (default `true`, truncated to 512 chars), `maxHits` (default `1,000,000`; truncates further hits when exceeded), `reportOpen` (default `false`; emits still-open instances at run end as `open` with `open_ms`).
- `display`: Portal presentation metadata (`question`, `caseOne`, `caseMany`, `outcomes` with `label`/`tone`/`hide`, `splitBy`, `impact` with `sum`/`change`, `layout`, `show`, `minLength`).

### Outcomes (`RuleOutcome`)

- `completed`: All required steps matched, no expected step missing, no forbidden step seen.
- `failed`: Final required step matched, but an expected step was missing or a forbidden step occurred.
- `timeout`: `within` elapsed before completion.
- `abandoned`: Replaced by a new step 1 under `onRestart: "restart"`.
- `open`: Still open at run end when `reportOpen: true`.

### Rule Outputs

- `RunResult.Rules`: Holds per-rule counters (`RuleSummary`) and summary aggregations (including duration percentiles via `DurationSketch`).
- `rules.rowReporters` / `rules.summaryReporters`: Optional `fbmdr` reporters written by `RuleReport.WriteRows()` and `RuleReport.WriteSummary()`.
- **Rule segments**: When shipping segments to `fbmcp-c`, `RuleSegmentEncoder.Send()` ships rule instance rows to `/ingest/segments` tagged with `"rule": "<name>"`.

## Condition Rules (`rules.conditions`)

Condition rules define threshold stretches evaluated by `fbmcp-c` across stored rows:
- `name`, `description`, `field` (null only with `agg: "count"`), `agg` (`avg`, `sum`, `min`, `max`, `count`), `by` (field or `@source`), `bucket` (`hour`, `day`, `month`), `weekdays` (`mon`–`sun`), `where` exact-match filters.
- `start` and optional `end` limits (`op`: `below`/`above`, `value`, `compareTo`: `fixed`/`usual`/`lastYear`), `usualDays` (default `30`), `minBuckets` (default `1`), and `display`.
