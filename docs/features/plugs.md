# Plugs: data from a website or service with its own way in

A plug is a separate program that fetches data from one website or service and hands it over as CSV files. fbmcp-w starts it, parses the files with fbmp, and sends the rows on like any others. So filters, rules, summaries, dedupe and dashboards work as they do for files.

Use a plug only when `source.kind` `api` cannot read the site: a page to read, a file to download and sort, a sign-in with several steps. A plain JSON API needs no plug ([sources.md](sources.md)).

The plugs live in their own repository, fbmcp-plugs. fbmcp-w knows none of them by name.

## In the workflow

```jsonc
"source": {
  "kind": "plug",
  "terminal": "Dubai",
  "schedule": { "dayOfMonth": 1 },
  "plug": { "name": "dubai-dld", "settings": { "dataset": "transactions" } }
},
"parse": { "parser": "csv", "settings": { "time_keys": [ "instance_date" ] } }
```

- `parse.parser` must be `csv`. `parse.settings`, `parse.filter`, `derive` and `rules` work as for a CSV file with a header.
- `settings` are texts that only the plug understands. A secret is written as `${env:NAME}`.

## In the instance config

```jsonc
"runtime": {
  "plugs": [
    { "name": "dubai-dld", "path": "/opt/fbmcp/plugs/dubai-dld",
      "allowedHosts": [ "data.dubai", "cdn.data.dubai" ], "timeoutSec": 21600 }
  ]
}
```

Only the machine's operator writes this. A workflow names a plug and never a path, so a workflow from fbmcp-c cannot start another program. An unlisted plug is refused, in local mode too.

## A run

```mermaid
sequenceDiagram
  participant S as Schedule
  participant W as fbmcp-w run
  participant P as Plug (own process)
  participant B as Backup folder
  participant C as fbmcp-c
  S->>W: the source is due
  W->>C: read lease + stored cursor
  W->>P: request (JSON, standard input)
  P->>P: fetch, check, write CSV files
  P-->>W: reply (JSON, standard output)
  W->>B: original files, copied and checked
  Note over W: takes a run slot
  W->>C: rows
  W->>C: new cursor, once every row is stored
```

- **Slots.** A scheduled read takes a run slot only after the fetch, so hours of downloading block no other run. A run that is asked for in the portal holds its slot from start to end.
- **Counting.** The plug says how many records it wrote. Without `parse.filter`, a different number read by fbmp fails the run. With a filter fbmp does not count the records it skips, so only malformed records fail the run.
- **Failures.** A failed or cancelled run stores no cursor, so the next one fetches the same data again.

## The protocol

The request, on standard input:

| Field | Meaning |
|---|---|
| `protocol` | `1` |
| `workflow` | The workflow id. |
| `settings` | `source.plug.settings`, with `${env:}` filled in. |
| `cursor` | What the plug returned last time. Missing on the first run and after the source changed. |
| `outDir` | Where the plug writes. New for each run and deleted after it. |
| `stateDir` | A folder kept between runs of this workflow, for work in progress. It may be gone at any time. |
| `allowedHosts` | The hosts the plug may call. |
| `proxy`, `proxyAuthorization` | From `runtime.httpsProxy`. |

The reply, on standard output, with exit code 0:

| Field | Meaning |
|---|---|
| `status` | `ready`: rows, and all is up to date. `more`: rows, and the next scheduled read starts at once. `nothing`: no new data. `failed`: see `message`. |
| `files` | CSV files in `outDir` with the same header, in the order to report them. |
| `rows` | The records in all files. |
| `originals` | Files in `outDir` as the site gave them, to keep. |
| `cursor` | Required unless `failed`. Up to 4 MB. |
| `message` | The reason of a failure, or a warning for the run. |
| `requests`, `bytes` | For the run report. |

Standard error is a log. Its last lines are shown when the plug ends without a reply.

## Safety

- The plug gets **none of fbmcp-w's environment**, so it cannot see the agent's token or the audit key. It gets `PATH`, a temporary folder, and the place of the system's certificates.
- Values that came from `${env:}` are replaced by `***` in the plug's messages.
- A named file must be a real file inside `outDir`, links followed.
- A plug that runs longer than `timeoutSec` is stopped with its children, as is one whose run is cancelled.
- fbmcp-w passes `allowedHosts` on but does not watch the plug's connections: a plug is trusted code that the operator installs. The plugs of fbmcp-plugs refuse every other host.

## The original files

They are kept in `<backup.dir>/sources/<workflow>/<day>/<run id>/`, copied and checked before the first row is sent. `run.json` lists them with size and SHA-256. `backup.retentionDays` never deletes them, because a site may not offer an old file again. A file with the same name and content is kept once, so a failed run that is tried again adds no second copy; `run.json` then names the earlier one. If they cannot be kept, the run fails.

## The schedule

The time of the last good read is stored with the cursor. So a restart keeps the schedule and does not read a monthly source again.

- A read that is not due does nothing and leaves no run record. fbmcp-w looks at least every hour.
- After `more`, the next read starts at the next tick, also after a restart.
- A failed read is tried again after an hour, or at the next read when that is sooner.
- `fbmcp run` and runs from the portal always read.

Related: [sources.md](sources.md), [workflow-policy.md](workflow-policy.md), [run-report.md](run-report.md).
