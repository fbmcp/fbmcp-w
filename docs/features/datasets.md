# Datasets: what the rows are

A workflow config may describe its rows in a `dataset` section. fbmcp-w checks it, and acts on one key, `mode`: the pipeline reads, parses and reports the same way with or without the rest. Readers use it. fbmcp-c masks personal fields, and daph picks a fitting view (fbmcp-c `docs/features/datasets.md`).

Code: `src/Fbmcp.Config/Model/WorkflowConfig.cs` (`DatasetConfig`), `src/Fbmcp.Config/Validation/ConfigValidator.cs` (`ValidateDataset`).

## The section

`dataset` needs `"schemaVersion": 4`.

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
  "labels": { "one": "student", "many": "students" }, // what daph calls one row and many rows, 1-32 characters each
  "subject": { "field": "student_id", "label": "Student" }, // who the rows are about; links workflows with the same field
  "order": {                           // the order of a dimension's values, lowest first, for charts that read as a scale
    "mother_education": ["none", "primary", "5th-9th", "secondary", "higher"]
  },
  "views": [                           // the charts the portal shows for this workflow, at most 20
    { "kind": "measures", "title": "Students per school", "dimension": "school", "chart": "donut" }
  ]
}
```

`order` lists a dimension's values from lowest to highest, so the portal draws "education level" as a scale instead of
by size. The field must be a `dimension` and each list has 1 to 64 different values; values the data has but the list
lacks go last. Without `order` the portal orders names that start with a number ("< 2 h", "2-5 h", "> 10 h") by that
number, and otherwise by size.

`views` are fbmcp-c's tile specs without workflow and range. fbmcp-c checks them when the config is stored (its
`docs/features/configs.md`). fbmcp-w only keeps them: it checks that each is a JSON object and that there are at most 20,
and nothing in a run reads them.

| Shape | The rows are | Example |
|---|---|---|
| `events` | Things that happen at a time. Counted over time. | ATM errors, reboots, school incidents |
| `records` | One row per thing, with no time axis. Listed, not charted over time. | Students (KYC) |
| `measurements` | Values read at a time. | Grades per period, a wellbeing survey |

| Role | The field is |
|---|---|
| `id` | A name for one thing, such as a student id. |
| `dimension` | A value to group or filter by; measures are added up per value ([measures.md](measures.md)). |
| `measure` | A number to add up, average or spread ([measures.md](measures.md)). |
| `time` | The row's time. At most one. |
| `text` | Free text. |
| `personal` | Data about a person. Masked for users who are not admins, and never counted. |

`labels` only change words in daph: "3,132 grades" instead of "3,132 events". Without it daph says event and events.

`subject` says who the rows are about. It is not `key`: in an incident log the key is `incident_id`, but the incidents are about a student, `student_id`. Workflows whose `subject.field` is the same are linked, so daph can show one student's grades, incidents and survey answers together. The field must hold the same values in each of them.

A workflow without `dataset` is an `append` `events` workflow with no roles, as before.

## Snapshots

`mode: snapshot` is for sources exported whole every time, such as a workbook. Every successful run is the whole dataset, and it replaces the workflow's earlier runs in fbmcp-c. `append` (the default) adds every run's rows, which suits log files.

At the end of a snapshot run, after every row was acknowledged, fbmcp-w posts the outcome to fbmcp-c's `/ingest/snapshots`, next to the report's `/ingest/rows` reporter and with its token (`Segments/SnapshotCommit.cs`, `Segments/SegmentRoute.cs`):

| The run | fbmcp-w sends | fbmcp-c |
|---|---|---|
| `Succeeded`, and at least one file was read | `commit`, with the number of match rows sent | Checks the count, deletes the older runs' data, keeps this run. |
| `Failed`, `Cancelled`, `PartiallySucceeded`, or no file read (a renamed sheet, an empty folder) | `abort` | Deletes this run's data; the last snapshot stays. |

A partial run is aborted, because a snapshot must be whole. A failed commit (after 8 tries; 409, 429, 5xx and network errors are retried) fails the run. A failed abort is a warning: fbmcp-c removes the run's rows later. The run's events get `snapshot.ended` with the outcome. Sandbox runs send nothing. fbmcp-c's side is in fbmcp-c `docs/features/datasets.md`.


## Checks

| Rule | On failure |
|---|---|
| `dataset` with `schemaVersion` below 4. | Error |
| An unknown `shape` or role. | Error, when the config loads |
| A `personal` field not in `report.attributes`. fbmcp-c could not mask what it never sees named. | Error |
| Any other field not in `report.attributes`. | Warning |
| More than one `time` field. | Error |
| A `time` field not in `parse.settings.time_keys`. | Warning |
| A `time` field in a `records` dataset. | Warning |
| `key` not in `report.attributes`, not an `id`, or `personal`. | Error |
| `source.label` empty or longer than 32 characters. | Error |
| `labels.one` or `labels.many` empty or longer than 32 characters. | Error |
| `subject.field` not in `report.attributes`, or its role not `id` or `dimension` (so never `personal`). | Error |
| `subject.label` empty or longer than 32 characters. | Error |
| `mode: snapshot` without a report reporter of type `http` to `/ingest/rows`. | Error |
| A `personal` field in `categories.entries[].attr`, in `summary.groupBy` (`attrs.X`), or captured by a rule. | Error |

Personal fields are never counted, because a category, a summary group or a rule capture would show the value in a table that fbmcp-c does not mask.

## Example

`fbmcp-workflows/school` has four workflows over the school demo workbooks: students as `records` with personal names, birth dates and guardian contacts; grades and the wellbeing survey as `measurements`; the incident log as `events`. All four are snapshots, because the school exports each workbook whole.
