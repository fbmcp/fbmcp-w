# Remote agent: `fbmcp serve`

With `remote.enabled: true`, `fbmcp serve` makes fbmcp-w an agent of fbmcp-c. It takes work from fbmcp-c, runs it, and reports back. It only makes outbound HTTPS calls, so it works behind firewalls and NAT. The code is `src/Fbmcp.Remote/AgentService.cs`. The contract is `docs/api/openapi.yaml`, mirrored in `src/Fbmcp.Remote/Contract.cs`.

## The calls

| Call | Purpose |
|---|---|
| `POST /agents/{agentId}/register` | Announce the agent: versions, license states, workflows, run slots, and a random `sessionId` per process. It is sent again every 10 minutes (`StorageReportInterval`) with `native.storage` `{retentionDays, storageBytes, archives}`: what the backup folder holds ([cycles-and-backups.md](cycles-and-backups.md)). 409 means another session of the same id is active. A restart right after a stop meets its own old session, which the API keeps for 90 seconds, so the agent tries again every 10 seconds for up to 2 minutes (`DuplicateWait`, `AgentService.cs`). If the other session is still active then, another process runs with the same id: the agent records `agent.duplicate` and stops. |
| `GET /agents/{agentId}/work?wait=30` | Long-poll for a work item. 204 means none. |
| `POST /work/{workId}/claim` | Claim an item and get a lease. 409 means another agent got it. |
| `POST /work/{workId}/lease` | Renew the lease. 409 means it was lost. `cancelRequested: true` asks to cancel. |
| `POST /runs/{runId}/events` | The run's events in order, in batches; the last is `run.result`. |
| `GET/PUT /workflows/{id}/config[/{revision}]` | Config sync ([config-sync.md](config-sync.md)). |
| `POST /audit/batches` | A copy of the audit entries ([audit-trail.md](audit-trail.md)). |

Every call carries `Authorization: Bearer <token>` or an API key header (`remote.auth`). The token comes from `${env:…}` and never appears in logs, errors, the audit trail or the User-Agent. 408, 429, 5xx and network errors are retried up to 4 times with exponential backoff and jitter, honoring `Retry-After`; 401 and 403 are not retried (`HttpRemoteApi.cs`).

## The loop

1. Register, retrying until fbmcp-c answers. Record `agent.started`.
2. Sync every workflow in `remote.workflows`, then again every `remote.sync.intervalSec`.
3. In the background: send audit entries every minute, and run scheduled cycles if configured.
4. While a run slot is free (`runtime.maxConcurrentRuns`), check the license, then long-poll for work. An unusable license stops the agent ([licensing.md](licensing.md)).
5. For each item:
   - If this agent already finished that work id, also before a restart, it does not run it again; it only reports it again. Finished work ids live in `<workDir>/remote/work/` (`WorkLedger.cs`).
   - Otherwise claim it. A 409 skips it.
   - Refuse workflows not in `remote.workflows` and archives outside `runtime.allowedInputRoots`. The refusal is reported as a failed result.
   - Load the requested revision, or sync and take the latest. Apply the item's `sets`. Validate with the native checks.
   - Run it like `fbmcp run`, with the audit trail and the event stream as observers.
   - Renew the lease every third of its time. A lost lease or `cancelRequested` cancels the run.
   - Send `run.result`, record the work id, record `work.finished`.
6. On Ctrl+C or SIGTERM: cancel running work, report it, send the last audit entries, record `agent.stopped`.

When fbmcp-c does not answer, the agent waits 2 seconds, then doubles the pause up to 5 minutes. `remote.unreachable` and `remote.reachable` are recorded once per change, not per call. If the audit trail cannot be written, the agent stops.

## A work item

```json
{ "workId": "w-123", "workflowId": "driver-logs", "revision": 7,
  "archives": ["/data/inbox/setup.zip"], "sets": ["parse.options.maxRecords=1000"],
  "requestedBy": "alice", "requestId": "r-9" }
```

fbmcp-w never downloads archives. The paths must already be readable on the agent machine, on a local disk or a mounted share. The audit trail records remote work with `remote:<requestedBy>` as the actor, and the names of the `sets`, not their values.

## Run events

`RemoteEventsObserver` queues each event and sends batches of up to 200, or whatever arrived within one second, from a background task. A slow API never slows the run. Each event has a `seq` per run, so a resent batch is safe. After the run, `run.result` carries the whole result. The run waits up to two minutes for delivery.

## Without fbmcp-c

With `remote.enabled: false`, `fbmcp serve` only runs scheduled cycles ([cycles-and-backups.md](cycles-and-backups.md)).

Related: [system.md](../system.md), [deployment.md](deployment.md).
