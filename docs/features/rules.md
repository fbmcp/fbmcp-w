# Rules

A rule answers a business question about the log lines of a workflow:

- **duration:** how long does it take from a start line to an end line?
- **sequence:** did lines x1, x2, x3 happen in this order for the same transaction, with other lines between them?
  Did an expected line go missing, or a forbidden line appear?

Counting lines is not a rule: that is what a workflow does without rules. The main filter picks the lines, and the
summary and the categories count them.

Rules run in the agent, in the same pass that parses and filters. They need `schemaVersion` 3. The code is
`src/Fbmcp.Pipeline/Rules/`. The plan across all repositories is in daph's `docs/plans/workflow-rules.md`.

## How a line reaches a rule

Each step of a rule has an fbmp filter. fbmp tests every line against `parse.filter` and against every step filter,
in one pass, and marks each kept line with a mask: bit 0 is `parse.filter`, bit k + 1 is step filter k
(fbmp's match tags; `NativeMapping.CompileRuleTags`).

- A line that passes `parse.filter` is a row, as without rules. It is counted in the summary and the categories.
- A line that passes a step filter is buffered for its rule (`RuleCollector`).
- A line can do both, one or neither. Adding a rule never changes the rows or the match counts.

At the end of the run every rule's lines are sorted per key by time, then file, then line, and evaluated
(`RuleEngine`). Instances never span runs.

## Config

```jsonc
"schemaVersion": 3,
"rules": {
  "entries": [
    { "name": "payment", "kind": "sequence",
      "by": ["terminal", "attrs.txn"], "within": "5m",
      "steps": [
        { "name": "start", "filter": { "contains": "PAYMENT START" } },
        { "name": "auth",  "filter": { "attribute": "msg", "regex": "AUTH (OK|DECLINED)" }, "mode": "expected" },
        { "name": "error", "filter": { "attribute": "level", "equals": "ERROR" }, "mode": "forbidden" },
        { "name": "end",   "filter": { "contains": "PAYMENT END" } }
      ],
      "capture": [ { "step": "start", "attr": "amount" } ] },
    { "name": "card-read", "kind": "duration", "within": "30s",
      "steps": [ { "filter": { "contains": "CARD INSERTED" } }, { "filter": { "contains": "CARD READ" } } ] }
  ],
  "rowReporters": [ { "type": "csv", "path": "out/rules.csv" } ],
  "summaryReporters": [ { "type": "csv", "path": "out/rule-summary.csv" } ]
}
```

| Field | Meaning | Default |
|---|---|---|
| `name` | Unique in the workflow. Lower-case letters, digits, `_` and `-`, at most 64, starting with a letter. | required |
| `kind` | `duration` or `sequence`. | `sequence` |
| `description` | Shown in the portal. | none |
| `by` | Which lines belong to the same instance: `terminal`, `archive`, `file`, `attrs.<key>`. A line without an `attrs.` key is not used (`unkeyed`). | `["terminal"]` |
| `within` | The longest an instance may stay open: `500ms`, `30s`, `5m`, `2h`. Past it, the instance ends as `timeout`. | no limit |
| `onRestart` | When step 1 comes again while an instance is open for the key. `restart`: the open one ends as `abandoned`. `parallel`: both stay open; the next step goes to the oldest. `ignore`: the new start is ignored. | `restart` |
| `steps` | The steps, in order. The first and the last must be `required`. | required |
| `steps[].name` | Unique in the rule, same pattern as rule names. | `step1`, `step2`, … |
| `steps[].filter` | An fbmp filter, the format of `parse.filter`. | required |
| `steps[].mode` | `required`: the instance waits for it. `expected`: missing when the next required step comes → `failed`. `forbidden`: seen before the next required step → `failed`. | `required` |
| `capture` | Attributes copied from a step's line into the rule row. `as` names the column; default `<step>_<attr>`. | none |
| `rows` | Whether each instance becomes a rule row. | `true` |
| `keepStepText` | Whether rule rows keep each step's text (at most 512 characters). | `true` |
| `maxHits` | The most step lines buffered for the rule in one run. Further lines are counted as `truncated`. | 1,000,000 |
| `rowReporters` | fbmdr reporters for the rule rows. Empty: no rule rows are written. | none |
| `summaryReporters` | fbmdr reporters for the rule summaries. Empty: the summaries are only in the run result. | none |

Validation (`ConfigValidator.ValidateRules`):

- A duration rule has exactly 2 required steps, plus any expected or forbidden steps
  between them. A sequence rule has 2 to 32 steps, at least 2 of them required.
- A workflow has at most 63 step filters over all its rules (one fbmp tag each).
- Step and capture columns must not clash with the standard columns, the rule row columns, or each other across rules.
- Native validation builds the tagged fbmp session, and names the step whose filter fbmp rejects.

## Matching

Per rule and per key, in time order:

1. A line without a time is not used (`untimed`).
2. A line advances an instance by one step at most: the first step, in the window before the next required step,
   that the line matches. The line goes to the oldest open instance that takes it.
3. An `expected` step is marked seen in its window. When the next required step comes and it was not seen, the
   instance will end as `failed` with `failed_step` set.
4. A `forbidden` step seen in its window makes the instance end as `failed`. The first failure names `failed_step`.
5. A failed instance still runs to its last step, so its duration is known.
6. A line that matches step 1 starts an instance, even when it also advanced one (a "tick" line ends one interval
   and starts the next). `onRestart` decides what happens to an instance already open.
7. When a line comes later than `start + within`, open instances of its key end as `timeout` first.
8. At the end of the run, an open instance whose `start + within` lies before the last time the run saw for its
   terminal ends as `timeout`. Every other open instance is dropped and counted as `dropped`.

| Outcome | Meaning | Has a duration |
|---|---|---|
| `completed` | Every required step seen; no expected step missing; no forbidden step seen. | yes |
| `failed` | The last step seen, but an expected step was missing or a forbidden step appeared. | yes |
| `timeout` | `within` passed before the last step. | no |
| `abandoned` | Step 1 came again with `onRestart: restart`. | no |

## Outputs

### Rule rows

One per instance, for rules with `rows`, to `rowReporters`. A rule row is the instance's first line as a detail
row (the standard columns of [bridge.md](bridge.md)), then:

| Column | Notes |
|---|---|
| `rule`, `outcome`, `failed_step` | `failed_step` only for failed instances. |
| `end_ts`, `duration_ms` | Completed and failed only. Whole milliseconds. |
| `<step>_ms`, `<step>_file`, `<step>_line` | Each step seen: its time from the first step, its file and line. |
| `<step>_raw` | With `keepStepText`. |
| captures | From `capture`. |

The step and capture columns are the union over all rules (`ReportColumns.RuleRowColumns`); a rule leaves the other
rules' columns empty.

When the workflow's report goes to fbmcp-c (its `/ingest/rows` reporter, [segments.md](segments.md)), the rule rows also
go there, as **rule segments** (`Segments/RuleSegmentEncoder.cs`), after the rules are evaluated:

- One request names one rule (`"rule"` in the header). The rows are the instances' first lines; the rule row columns
  are attributes, every value as text. A rule without `rows` sends nothing.
- Each segment's metadata ends with the rule section: per minute of the first step and outcome, the instances and
  their durations' count, sum, min, max and sketch buckets. fbmcp-c turns it into its rule rollups.
- The requests of all rules are numbered from one counter; fbmcp-c keeps those numbers apart from the match
  segments' numbers.
- The run result's `rules.segments` gives the rows, bytes and requests sent.

fbmcp-c's `docs/features/rules.md` and `docs/segment-format.md` describe what it does with them.

### Rule summaries

One row per rule, outcome, terminal and UTC day of the first step. They are in `run.json` and the remote
`run.result` (`rules.summary`), and go to `summaryReporters` when set.

| Column | Meaning |
|---|---|
| run columns | `instance` to `run_id` |
| `rule`, `outcome`, `terminal`, `day` | the group |
| `count` | instances |
| `dur_count`, `dur_sum_ms`, `dur_min_ms`, `dur_max_ms` | over the instances that have a duration |
| `dur_p50_ms`, `dur_p95_ms`, `dur_p99_ms` | from the sketch, within 1%, kept inside min and max |
| `dur_sketch` | the duration sketch as JSON text, for merging (below) |
| `first_ts`, `last_ts` | the first and last instance start |

The run result also lists, per rule: `hits`, `instances`, `dropped`, `untimed`, `unkeyed`, `truncated`. `rules` is
left out of the result when the workflow has no rules.

### The duration sketch

Percentiles cannot be added up across runs or days, so each summary row keeps a sparse histogram
(`DurationSketch`):

- Bucket `i` holds whole milliseconds `ms` with `floor(ln(ms) / ln(1.02)) == i`, in double precision. Durations
  under 1 ms go to bucket `-1`.
- JSON: `{"b":[index,…],"n":[count,…]}`, indexes ascending, empty buckets left out.
- Merging adds counts per bucket.
- A percentile `q` is the bucket holding the value of rank `ceil(q × count)`, read as `2 × 1.02^(i+1) / 2.02`
  (0 for bucket -1). That is within 1% of every value in the bucket.

Golden vectors (`DurationSketchTests`; fbmcp-c must give the same):

| ms | 0 | 1 | 2 | 3 | 10 | 59 | 60 | 61 | 100 | 1000 | 5000 | 60000 | 3600000 | 86400000 |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| bucket | -1 | 0 | 35 | 55 | 116 | 205 | 206 | 207 | 232 | 348 | 430 | 555 | 762 | 922 |

## Cost

- Without rules nothing changes: fbmp gets no tags and the batches have no mask column.
- With rules, fbmp tests every step filter on every line, and its literal prefilter uses the literals of
  `parse.filter` OR every step, so it skips fewer lines. A step filter with no literal (an attribute test only) turns
  the prefilter off. fbmp's `docs/performance/benchmarks.md` shows the cost of tags.
- Each step line costs one small object until the end of the run; `maxHits` caps that per rule.
