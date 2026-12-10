# Datasets: what the rows are

A workflow config may describe its rows in a `dataset` section. fbmcp-w checks it and acts on one key, `mode`: the pipeline reads, parses and reports the same way with or without the rest. Readers use it, fbmcp-c masks personal fields, and daph picks a fitting view. `dataset` needs `schemaVersion` 4.

## The section

```jsonc
"dataset": {
  "shape": "records",                  // events (default) | records | measurements
  "mode": "snapshot",                  // append (default) | snapshot
  "key": "student_id",                 // the attribute that names one thing; its role must be id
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

A workflow without `dataset` is an `append` `events` workflow with no roles.

## Snapshots

`mode: snapshot` is for sources exported whole every time, such as a workbook. Every successful run is the whole dataset, and it replaces the workflow's earlier runs in fbmcp-c. `append` adds every run's rows, which suits log files.

At the end of a snapshot run, after every row is acknowledged, fbmcp-w posts the outcome to fbmcp-c's `/ingest/snapshots`:

| The run | fbmcp-w sends | fbmcp-c |
|---|---|---|
| `Succeeded` with at least one file read | `commit`, with the number of match rows sent | Checks the count, deletes older runs' data, keeps this run. |
| `Failed`, `Cancelled`, `PartiallySucceeded`, or no file read | `abort` | Deletes this run's data; the last snapshot stays. |

A partial run is aborted, because a snapshot must be whole. A failed commit after retries fails the run. A failed abort is a warning: fbmcp-c removes the run's rows later. Sandbox runs send nothing.

## Checks

| Rule | Result |
|---|---|
| `dataset` with `schemaVersion` below 4. | Error |
| An unknown `shape` or role. | Error |
| A `personal` field not in `report.attributes`. | Error |
| Any other field not in `report.attributes`. | Warning |
| More than one `time` field. | Error |
| A `time` field not in `parse.settings.time_keys`. | Warning |
| A `time` field in a `records` dataset. | Warning |
| `key` not in `report.attributes`, not an `id`, or `personal`. | Error |
| An empty `source.label`, `labels.one` or `labels.many`, or one longer than 32 characters. | Error |
| `subject.field` not in `report.attributes`, or its role not `id` or `dimension`. | Error |
| An empty or overlong `subject.label`. | Error |
| `mode: snapshot` without a report reporter to `/ingest/rows`. | Error |
| A `personal` field used by a category, a summary group or a rule capture. | Error |

Personal fields are never counted, because a category, a summary group or a rule capture would show the value in a table that fbmcp-c does not mask.

Related: [measures.md](measures.md), [segments.md](segments.md), [configuration.md](configuration.md).
