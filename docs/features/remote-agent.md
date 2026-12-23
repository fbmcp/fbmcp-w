# Remote agent: `fbmcp serve`

With `remote.enabled: true`, `fbmcp serve` makes fbmcp-w an agent of fbmcp-c. It takes work from fbmcp-c, runs it and reports back. It makes outbound HTTPS calls only, so it works behind firewalls and NAT. The contract is [the agent API](../api/openapi.yaml).

## The calls

| Call | Purpose |
|---|---|
| `POST /agents/{agentId}/register` | Announces the agent: versions, license states, workflows, run slots and a random session id per process. It is sent again every 10 minutes with what the backup folder holds. 409 means another session of the same id is active. |
| `GET /agents/{agentId}/work?wait=30` | Long-polls for a work item. 204 means none. |
| `POST /work/{workId}/claim` | Claims an item and gets a lease. 409 means another agent got it. |
| `POST /work/{workId}/lease` | Renews the lease. 409 means the lease is lost. `cancelRequested: true` asks to cancel. |
| `POST /runs/{runId}/events` | The run's events in order, in batches; the last is `run.result`. |
| `GET/PUT /workflows/{id}/config[/{revision}]` | Config sync. |
| `POST /audit/batches` | A copy of the audit entries. |
| `POST`/`DELETE /workflows/{id}/source/lease`, `PUT /workflows/{id}/source/cursor` | The read lease and cursor of a workflow that reads an API or a database ([sources.md](sources.md)). |

Every call carries `Authorization: Bearer <token>` or an API key header (`remote.auth`). The token comes from `${env:…}` and never appears in logs, errors, the audit trail or the User-Agent. 408, 429, 5xx and network errors are retried with backoff; 401 and 403 are not.

## The loop

1. Register, retrying until fbmcp-c answers. Record `agent.started`.
2. Sync every workflow in `remote.workflows`, then again every `remote.sync.intervalSec`.
3. In the background: send audit entries every minute, and run scheduled cycles if configured.
4. While a run slot is free (`runtime.maxConcurrentRuns`), check the license, then long-poll for work. An unusable license stops the agent.
5. For each item:
   - If this agent already finished that work id, also before a restart, it does not run it again; it only reports it again.
   - Otherwise claim it. A 409 skips it.
   - Refuse workflows not in `remote.workflows` and archives outside `runtime.allowedInputRoots`. The refusal is reported as a failed result.
   - Load the requested revision, or sync and take the latest. Apply the item's `sets`. Validate with the native checks.
   - Run it like `fbmcp run`, with the audit trail and the event stream as observers.
   - Renew the lease every third of its time. A lost lease or `cancelRequested` cancels the run.
   - Send `run.result`, record the work id and record `work.finished`.
6. On Ctrl+C or SIGTERM: cancel running work, report it, send the last audit entries and record `agent.stopped`.

When fbmcp-c does not answer, the agent waits 2 seconds, then doubles the pause up to 5 minutes. Unreachable and reachable are recorded once per change. If the audit trail cannot be written, the agent stops.

## A work item

```json
{ "workId": "w-123", "workflowId": "driver-logs", "revision": 7,
  "archives": ["/data/inbox/setup.zip"], "sets": ["parse.options.maxRecords=1000"],
  "requestedBy": "alice", "requestId": "r-9" }
```

A work item for a workflow that reads a source has an empty `archives` list ([sources.md](sources.md)).

fbmcp-w never downloads archives. The paths must already be readable on the agent machine, on a local disk or a mounted share. The audit trail records remote work with `remote:<requestedBy>` as the actor, and the names of the `sets`, not their values.

## Run events

Each event is queued and sent in batches of up to 200, or whatever arrived within one second, from a background task. A slow API never slows the run. Each event has a `seq` per run, so a resent batch is safe. After the run, `run.result` carries the whole result, and the run waits up to two minutes for delivery.

With `remote.enabled: false`, `fbmcp serve` only runs scheduled cycles.

Related: [config-sync.md](config-sync.md), [audit-trail.md](audit-trail.md), [deployment.md](deployment.md).
