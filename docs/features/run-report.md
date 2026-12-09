# Run report

A run started from a portal work item ends with a `run.result` event, so fbmcp-c knows its status, times and stats.
Runs that no work item started (the cycles of `fbmcp serve` and `fbmcp cycle`, and a local `fbmcp run`) have no such event.
They send their rows, but fbmcp-c would keep them at status `unknown` with no times. So these runs end with one call:

`POST /ingest/runs` on the same fbmcp-c as the rows, with the same bearer token.

```json
{"run_id":"<ulid>","instance":"<agent id>","workflow":"<id>","status":"succeeded|failed|cancelled",
 "started_at":"2026-12-01T06:00:00.000Z","finished_at":"2026-12-01T06:00:05.000Z","error":"<only when set>",
 "stats":{"files":0,"filesFailed":0,"records":0,"bytes":0,"rows":0,"rejected":0,"durationMs":0,"rowsPerSec":0}}
```

- **When:** once, at the very end of the run, after its rows, segments, measures and snapshot commit or abort. A run
  that failed or was cancelled sends it too. A snapshot commit that fbmcp-c refuses makes the run `failed`, and the report says so.
- **Same numbers as `run.result`:** `stats` is the run's [run stats](run-stats.md) (`rowsPerSec` is 0 for a run under a second).
  `run_id` is the id on the run's rows.
- **Status:** a run that read some files and failed others is `partiallySucceeded` in `run.json`; fbmcp-c knows only three
  statuses, so it is sent as `succeeded`, and `stats.filesFailed` shows the failures.
- **Where it goes:** `/ingest/runs` is derived from the workflow's `/ingest/rows` report reporter, like `/ingest/snapshots`.
  Without such a reporter, or without a token (an agent that is not remote-enabled), nothing is sent.
- **Not for work items:** `RunRequest.ReportRun` is set by the cycle and by `fbmcp run` only. Work runs and sandbox runs leave it off.
- **Failure never fails the run:** fbmcp-c answers 204 (stored; sending again is harmless), 400 or 403. A network error, 408, 429 or 5xx is
  retried up to 8 times with a growing pause. If it still fails, the run keeps its own status and a `run.reported` event carries the error.

Code: `Segments/RunReport.cs`, `SegmentRoute.Runs`, `WorkflowRunner`.
