# Rows and columns: the fbmp-to-fbmdr bridge

fbmp returns records in memory. fbmdr reads JSON or NDJSON. The bridge (`src/Fbmcp.Pipeline/NdjsonRecordWriter.cs`) turns each record into one NDJSON line and streams it to fbmdr. fbmdr then writes the rows to every reporter in the workflow's `report` section.

## The workflow's `report` section

It is fbmdr's own config, passed through, with one addition: `attributes`.

```jsonc
"report": {
  "attributes": [ "level", "msg" ],                 // one text column each, in this order
  "runtime": { "on_row_error": "skip" },             // fbmdr's runtime settings
  "reporters": [ { "type": "sqlite", "path": "out/report.db", "mode": "append" } ]
}
```

fbmcp-w changes three things before fbmdr sees it (`src/Fbmcp.Config/Native/NativeMapping.cs:225`):

- It sets `input.format` to `ndjson` and writes `input.fields` itself. A workflow may not set them.
- It makes relative `path`, `dead_letter_path`, `ca_file`, `plugin` and `runtime.plugin_dirs` absolute against the workflow file's folder, and creates missing output folders. fbmdr would resolve them against the process's current folder and would not create folders.
- It sets `runtime.chunk_kb` to 2048 when the workflow leaves it out.

## The columns

Every row starts with the standard columns (`src/Fbmcp.Config/Native/ReportColumns.cs:32`), then one text column per listed attribute. Every reporter gets the same columns.

| Column | Value |
|---|---|
| `instance` | `instanceId` |
| `cycle_id` | The cycle, or empty for `fbmcp run` and remote work |
| `backup_dir` | The instance's backup folder |
| `workflow`, `workflow_revision`, `config_hash` | Which workflow config produced the row |
| `run_id` | The run (a ULID) |
| `terminal` | The archive's terminal ([terminals.md](terminals.md)) |
| `archive`, `file`, `line` | Where the record is |
| `raw` | The record as written |
| `event_ts` | The record's time in nanoseconds since 1970, or null without a time |
| `event_date`, `event_time` | That time as `yyyy-MM-dd` and `HH:mm:ss.fff` |
| `inner_archive` | The nested archive the file came from, or empty |
| one per `report.attributes` entry | The attribute's value, or null if the record has none |

An attribute the parser found but the workflow does not list is not a column.

## The NDJSON record

```json
{"ts":1795946401000000000,"has_time":true,"date":"2026-11-29","time":"10:00:01.000","line":1,"offset":0,
 "raw":"…","run":{…},"source":{"archive":"…","inner":"","path":"logs/app.log","terminal":""},
 "attrs":{"level":"WARN","logger":"db","msg":"timeout","thread":"io"}}
```

`flags` is added when fbmp set any (malformed or truncated). Attributes are sorted by key. Text that is not valid UTF-8 is written with replacement characters instead of failing the run. The columns map to this record with JSONPath; for example `level` is `$.attrs['level']`.

## Repeated attribute keys

fbmp's attributes are a list, so a key can repeat. `bridge.duplicateAttributes` decides:

| Value | Record `a=1 a=2` gives |
|---|---|
| `first` (default) | `"1"` |
| `last` | `"2"` |
| `array` | `["1","2"]`; the column holds the JSON array as text |

## Shared output files

Several workflows may write to the same file. A run holds `<file>.lock` next to each of its output files, taken in sorted order so two runs never deadlock (`src/Fbmcp.Pipeline/OutputLocks.cs`). A run waits up to one hour for another run to finish with a shared file.

## Where rows for fbmcp-c go

An `http` reporter whose URL ends in `/ingest/rows` does not go through this bridge. Its rows go to fbmcp-c as segments ([segments.md](segments.md)).

Related: [data-flow.md](../data-flow.md), [columnar-records.md](../performance/columnar-records.md).
