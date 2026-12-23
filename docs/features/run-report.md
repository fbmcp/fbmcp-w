# Run report

A run started from a portal work item ends with a `run.result` event, so fbmcp-c knows its status, times and stats. Runs that no work item started (the cycles of `fbmcp serve`, `fbmcp cycle` and a local `fbmcp run`) send one call instead:

`POST /ingest/runs` on the same fbmcp-c as the rows, with the same bearer token.

```json
{"run_id":"<ulid>","instance":"<agent id>","workflow":"<id>","status":"succeeded|failed|cancelled",
 "started_at":"2026-12-01T06:00:00.000Z","finished_at":"2026-12-01T06:00:05.000Z","error":"<only when set>",
 "stats":{"files":0,"filesFailed":0,"records":0,"bytes":0,"rows":0,"rejected":0,"durationMs":0,"rowsPerSec":0}}
```

- **When:** once, at the very end of the run, after its rows, segments and measures. For a `dedupe` workflow it also ends the run in fbmcp-c: a failed or cancelled run's data is dropped, any other is deduped. A run that failed or was cancelled sends it too.
- **Numbers:** `stats` is the run's [run stats](run-stats.md). `run_id` is the id on the run's rows.
- **Status:** a run that read some files and failed others is `partiallySucceeded` in `run.json`; fbmcp-c knows three statuses, so it is sent as `succeeded`, and `stats.filesFailed` shows the failures.
- **Where:** `/ingest/runs` is derived from the workflow's `/ingest/rows` reporter, like the other ingest endpoints. Without such a reporter, or without a token, nothing is sent.
- **Not for work items:** work runs and sandbox runs do not send it.
- **Failure never fails the run:** fbmcp-c answers 204, 400 or 403. A network error, 408, 429 or 5xx is retried with a growing pause. If it still fails, the run keeps its own status and a `run.reported` event carries the error.

Related: [run-stats.md](run-stats.md), [segments.md](segments.md), [remote-agent.md](remote-agent.md).
