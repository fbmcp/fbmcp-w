# Datasets: what the rows are

A workflow config may describe its rows in a `dataset` section. fbmcp-w checks it; the pipeline reads, parses and reports the same way with or without it. Readers use it, fbmcp-c masks personal fields, and daph picks a fitting view. `dataset` needs `schemaVersion` 4.

## The section

```jsonc
"dataset": {
  "shape": "records",                  // events (default) | records | measurements
  "dedupe": true,                      // fbmcp-c stores a row read again once
  "key": "student_id",                 // the field(s) that name one thing: "a" or ["a", "@source", "@time"]
  "fields": {                          // attribute name: role
    "student_id": "id",
    "school": "dimension",
    "age": "measure",
    "first_name": "personal",
    "guardian_email": "personal"
  },
  "source": { "label": "Workbook" },   // what daph calls a terminal here, 1-32 characters
  "labels": { "one": "student", "many": "students" },
  "subject": { "field": "student_id", "label": "Student" },
  "order": { "mother_education": ["none", "primary", "5th-9th", "secondary", "higher"] },
  "views": [ { "kind": "measures", "title": "Students per school", "dimension": "school", "chart": "donut" } ]
}
```

| Shape | The rows are | Example |
|---|---|---|
| `events` | Things that happen at a time, counted over time. | ATM errors, reboots, incidents |
| `records` | One row per thing, with no time axis. | Students |
| `measurements` | Values read at a time. | Grades per period, a survey |

| Role | The field is |
|---|---|
| `id` | A name for one thing, such as a student id. |
| `dimension` | A value to group or filter by; measures are added up per value. |
| `measure` | A number to add up, average or spread. |
| `time` | The row's time. At most one. |
| `text` | Free text. |
| `personal` | Data about a person. Masked for users who are not admins, and never counted. |

`labels` only change words in daph: "3,132 grades" instead of "3,132 events". `source.label` is what daph calls a terminal here.

`subject` says who the rows are about. It is not `key`: in an incident log the key is `incident_id`, but the incidents are about a student, `student_id`. Workflows whose `subject.field` is the same are linked, so daph can show one student's grades, incidents and survey answers together.

`order` lists a dimension's values from lowest to highest, so charts read as a scale. The field must be a `dimension`, and each list has 1 to 64 different values. Values the data has but the list lacks go last.

`views` are fbmcp-c's tile specs without workflow and range. fbmcp-c checks them when the config is stored; fbmcp-w only keeps them, checks that each is a JSON object, and allows at most 20.

A workflow without `dataset` is an `events` workflow with no roles, whose every row is stored.

## Rows read again: `dedupe`

Exports often repeat rows: a daily bookings file lists every open booking again, and a corrected file is sent twice. With `dedupe: true`, fbmcp-c stores a row it already has only once, so totals count each row once. fbmcp-w sends every row as usual; fbmcp-c does the work after the run ends (fbmcp-c docs/features/datasets.md).

- **Same row.** Two rows are the same when their terminal, time and stored fields are equal. The line, file, archive and raw text are not compared, nor fields taken from file, archive, path or sheet names.
- **Key.** With `key`, the rows one read has for a key are one version of one thing (every line of an order, every day of a booking). A changed version replaces the one stored before as a whole, which stays as history, so the data can be read as it stood at an earlier time (pace). `@source` is the terminal and `@time` the row's time: `["symbol", "@time"]` keeps one bar per symbol and time.
- **Without key**, only exact repeats are dropped.
- **Failed and cancelled runs** keep nothing. Every other run's rows count.
- **Totals.** fbmcp-c counts summaries, categories, measures and rules from the rows it keeps. fbmcp-w still sends its own totals; fbmcp-c ignores them for these workflows.
- **Rules.** fbmcp-c keeps each flow instance once, by its rule and first line, and the newest version of an open flow. So every rule must write rows.

A single key field must be in `report.attributes` or `derive` and have role `id`. A list has 1 to 8 different fields, each in `report.attributes`, `categories` or `derive`, or `@source` or `@time`, and none a measure.

## Checks

| Rule | Result |
|---|---|
| An unknown `shape` or role. | Error |
| A `personal` field not in `report.attributes`. | Error |
| Any other field not in `report.attributes`. | Warning |
| More than one `time` field. | Error |
| A `time` field not in `parse.settings.time_keys`. | Warning |
| A `time` field in a `records` dataset. | Warning |
| A single `key` field not in `report.attributes` or `derive`, or not an `id`. | Error |
| A `key` list with more than 8 fields, a field twice, an unknown field or a measure. | Error |
| An empty `source.label`, `labels.one` or `labels.many`, or one longer than 32 characters. | Error |
| `subject.field` not in `report.attributes`, or its role not `id` or `dimension`. | Error |
| An empty or overlong `subject.label`. | Error |
| `dedupe` without a report reporter of type `http` to `/ingest/rows`. | Error |
| With `dedupe`: a `measure` or `dimension` field, or a summary `attrs.X` group, that is not in `report.attributes`, `categories` or `derive`. | Error |
| With `dedupe`: a rule with `rows: false`. | Error |
| A `personal` field used by a category, a summary group or a rule capture. | Error |

Personal fields are never counted, because a category, a summary group or a rule capture would show the value in a table that fbmcp-c does not mask.

Related: [measures.md](measures.md), [segments.md](segments.md), [configuration.md](configuration.md).
