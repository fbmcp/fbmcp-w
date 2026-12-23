# Rules

A rule answers a business question about the log lines of a workflow:

- **duration:** how long does it take from a start line to an end line?
- **sequence:** did lines x1, x2, x3 happen in this order for the same transaction, with other lines between them?

- **condition:** when was a stored value outside its limits (occupancy under 40%)?

Counting lines is not a rule: the main filter selects the lines and the summary and categories count them. Duration and sequence rules (`entries`) run in the agent, in the same pass that parses and filters. Condition rules (`conditions`) are checked here and evaluated by fbmcp-c on the rows it stores, so they cover past data at once.

## A workflow that only runs rules

Rules are matched next to the main filter, so a workflow does not need rows to have rules. Set `parse.filter` to
`{ "none": true }` and the run reports 0 rows, but still reads the step lines, evaluates the rules and sends the rule
rows and summaries (checked on an ALWAYS ON LOGS archive: 0 rows, 3 completed instances). Use it to keep rules apart
from a workflow whose rows they have nothing to do with, and mark it with `dataset.dashboard.role: "rules"` so the
portal does not list it as a workflow of events. It reads the archives once more per run.

## Config

```jsonc
"schemaVersion": 10,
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
  "conditions": [
    { "name": "quiet-period", "field": "occupancy", "by": "property_id",
      "start": { "op": "below", "value": 0.4 }, "end": { "op": "above", "value": 0.7 },
      "display": { "question": "When were we quiet?", "caseOne": "quiet period", "caseMany": "quiet periods",
                   "outcomes": { "completed": { "label": "Quiet", "tone": "bad" } } } }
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
| `by` | Which lines belong to the same instance: `terminal`, `archive`, `file`, `attrs.<key>`. | `["terminal"]` |
| `within` | The longest an instance may stay open: `500ms`, `30s`, `5m`, `2h`. Past it, the instance ends as `timeout`. | no limit |
| `onRestart` | When step 1 comes again while an instance is open: `restart` ends the open one as `abandoned`; `parallel` keeps both, and the next step goes to the oldest; `ignore` drops the new start. | `restart` |
| `steps` | The steps, in order. The first and the last are `required`. | required |
| `steps[].name` | Unique in the rule. | `step1`, `step2`, … |
| `steps[].filter` | An fbmp filter, in the format of `parse.filter`. | required |
| `steps[].mode` | `required`: the instance waits for it. `expected`: missing when the next required step comes makes the instance failed. `forbidden`: seen before the next required step makes it failed. | `required` |
| `capture` | Attributes copied from a step's line into the rule row. `as` names the column; default `<step>_<attr>`. | none |
| `rows` | Whether each instance becomes a rule row. | `true` |
| `keepStepText` | Whether rule rows keep each step's text, at most 512 characters. | `true` |
| `maxHits` | The most step lines buffered for the rule in one run. Further lines are counted as `truncated`. | 1,000,000 |
| `reportOpen` | Whether an instance still open when the run ends is reported as `open`, with its length so far, instead of `abandoned`. | `false` |
| `display` | How the rule reads on the dashboards, see below. | plain words from the name |
| `rowReporters` | fbmdr reporters for rule rows. Empty: no rule rows are written. | none |
| `summaryReporters` | fbmdr reporters for rule summaries. Empty: summaries are only in the run result. | none |

### Conditions

One series per value of `by`, one number per bucket. A case starts when the number passes `start` and lasts until it passes `end`, or, without `end`, until it no longer passes `start`.

| Field | Meaning | Default |
|---|---|---|
| `name`, `description` | As for `entries`; names are unique over both lists. | `name` required |
| `field` | The dataset measure to watch. | required, except with `agg` `count` |
| `agg` | How a bucket's rows become one number: `avg`, `sum`, `min`, `max`, `count`. | `avg` |
| `by` | A dataset dimension; each value has its own cases. Never a personal field. | everything together |
| `where` | Only rows with these values, `{ "field": "value" }`. | all rows |
| `bucket` | `hour`, `day` or `month`. | `day` |
| `weekdays` | Only these days, `["sat", "sun"]`. | every day |
| `start`, `end` | `op` `below` or `above`, `value`, and `compareTo`: `fixed`, `usual` (times the median of the `usualDays` before) or `lastYear` (times the same dates a year earlier). | `start` required, `fixed` |
| `usualDays` | How many days make the usual value, 2-366. | 30 |
| `minBuckets` | Shorter cases are left out. | 1 |
| `display` | As below. | |

### Display

| Field | Meaning | Default |
|---|---|---|
| `question` | The title of the rule's section. | the description, or the name in words |
| `caseOne`, `caseMany` | What one and several cases are called. | `case`, `cases` |
| `outcomes.<outcome>` | `label`, `tone` (`good`, `bad`, `neutral`) and `hide` (left out everywhere). Bad outcomes drive the alerts and the reports. | plain labels; `failed` and `timeout` are bad |
| `splitBy` | What entries are grouped by: `terminal` or a captured column. Conditions are split by `by`. | none |
| `impact` | A number per case: `label`, `field`, `unit`; `kind` `change` with `from` compares two captured numbers; `lastYear` compares with the same dates a year earlier. | none |
| `layout` | `periods`, `groups`, `trend` or `change`. | chosen from the rule |
| `show` | `always`, `problems` (only when there is one) or `never`. | `always` |
| `minLength` | Shorter cases do not count, such as `1h`. | none |

Validation limits:

- A duration rule has exactly two required steps, plus any expected or forbidden steps between them. A sequence rule has 2 to 32 steps, at least 2 of them required.
- A workflow has at most 63 step filters over all its rules.
- Step and capture columns must not clash with the standard columns, the rule row columns, or each other across rules.
- Native validation names the step whose filter fbmp rejects.

## Matching

Each step's filter is tested in the same pass as `parse.filter`. A line that passes `parse.filter` is a row; a line that passes a step filter is buffered for its rule. A line can do both, one or neither. Adding a rule never changes the rows or the match counts.

At the end of the run every rule's lines are sorted per key by time, then file, then line, and evaluated:

1. A line without a time is not used (`untimed`).
2. A line advances an instance by at most one step: the first step, in the window before the next required step, that the line matches. The line goes to the oldest open instance that takes it.
3. An `expected` step is marked seen in its window. When the next required step comes and it is not seen, the instance ends as `failed` with `failed_step` set.
4. A `forbidden` step seen in its window makes the instance end as `failed`.
5. A failed instance still runs to its last step, so its duration is known.
6. A line that matches step 1 starts an instance, even when it also advanced one. `onRestart` decides what happens to an instance already open.
7. When a line comes later than `start + within`, open instances of its key end as `timeout` first.
8. At the end of the run, an open instance whose `start + within` lies before the last time the run saw for its terminal ends as `timeout`; every other open instance is `dropped`.

| Outcome | Meaning | Has a duration |
|---|---|---|
| `completed` | Every required step seen, no expected step missing, no forbidden step seen. | yes |
| `failed` | The last step seen, but an expected step is missing or a forbidden step appears. | yes |
| `timeout` | `within` passed before the last step. | no |
| `abandoned` | Step 1 came again with `onRestart: restart`. | no |

## Outputs

**Rule rows.** One per instance, for rules with `rows`, to `rowReporters`. A rule row is the instance's first line as a detail row, with the standard columns, then:

| Column | Notes |
|---|---|
| `rule`, `outcome`, `failed_step` | `failed_step` only for failed instances. |
| `end_ts`, `duration_ms` | Completed and failed only, in whole milliseconds. |
| `open_ms` | Open only: how long the instance had lasted at the last line read. |
| `<step>_ms`, `<step>_file`, `<step>_line` | Each step seen: its time from the first step, its file and line. |
| `<step>_raw` | With `keepStepText`. |
| captures | From `capture`. |

The step and capture columns are the union over all rules; a rule leaves the other rules' columns empty. When the workflow's report goes to fbmcp-c, rule rows also go there as rule segments.

**Rule summaries.** One row per rule, outcome, terminal and UTC day of the first step. They are in `run.json` and the remote `run.result`, and go to `summaryReporters` when set.

| Column | Meaning |
|---|---|
| run columns | `instance` to `run_id` |
| `rule`, `outcome`, `terminal`, `day` | the group |
| `count` | instances |
| `dur_count`, `dur_sum_ms`, `dur_min_ms`, `dur_max_ms` | over the instances that have a duration |
| `dur_p50_ms`, `dur_p95_ms`, `dur_p99_ms` | from a compact histogram, within 1%, kept inside min and max |
| `first_ts`, `last_ts` | the first and last instance start |

The run result also lists, per rule: `hits`, `instances`, `dropped`, `untimed`, `unkeyed` and `truncated`. `rules` is left out of the result when the workflow has no rules.

Related: [categories.md](categories.md), [summaries.md](summaries.md), [segments.md](segments.md).
