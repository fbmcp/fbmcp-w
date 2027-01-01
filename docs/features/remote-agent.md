# Remote Agent and Config Sync

`Fbmcp.Remote` (`src/Fbmcp.Remote/`) implements the outbound-only control plane client for `fbmcp-c`. The agent never opens a listening port.

## HTTP Client (`HttpRemoteApi`)

Connects to `remote.baseUrl` using `remote.auth`:
- `type: "bearer"` sends `Authorization: Bearer <token>`.
- `type: "apiKey"` sends `<headerName>: <token>` (default header `X-Api-Key`).
- Sends `User-Agent: fbmcp-w/<version>`.
- Retries network errors, timeouts, HTTP 408, 429, and 5xx up to 4 attempts (`RetryPolicy.Default`: 500 ms initial delay, exponential backoff with jitter up to 30 s, 100 s per-attempt timeout, honoring `Retry-After`).
- HTTP 401/403 throws `RemoteAuthException` immediately without exposing the token in error messages.

## Serve Loop (`AgentService`)

Started by `fbmcp serve` when `remote.enabled: true`:
1. **Registration (`POST /agents/{agentId}/register`)**: Sends `agentId` (`instanceId`), random per-process `sessionId`, `fbmcp-w` and native library versions, license snapshots for all modules, configured `workflows`, `maxConcurrentRuns`, and backup usage. If the API returns HTTP 409 (another active session with the same `agentId`), retries every 10 seconds for up to 2 minutes (`DuplicateWait`) to handle restarts cleanly before failing with `DuplicateAgentException`.
2. **Background loops**:
   - Audit shipping every 1 minute (`AuditShipper`).
   - Backup storage reporting every 10 minutes (`BackupStore.Measure()`).
   - Scheduled archive cycles (`CycleScheduler`) if `cycle.inputDir` and `cycle.intervalSec > 0`.
   - Scheduled source reads (`SourceScheduler`) using `RemoteCursorStore`.
3. **Work polling & execution**:
   - Checks `CheckWorkerLicense` and `RuntimeSeal.VerifyProof` before every poll; stops with `LicenseRejectedException` (exit code `4`) if unusable.
   - Acquires a concurrency slot from `runtime.maxConcurrentRuns` and long-polls `GET /agents/{agentId}/work?wait=30&configs=<state>`. The same poll tells of changed configs (see below).
   - Consults `WorkLedger` (`<workDir>`) so a `workId` already completed is never executed twice (if unreported, re-reports its saved `run.json`).
   - Claims work via `POST /work/{workId}/claim` (HTTP 409 skips items claimed by another agent).
   - Renews the lease in the background via `POST /work/{workId}/lease` while executing; cancels the run if the lease is lost.
   - Streams run events and final results via `RemoteEventsObserver` (`POST /runs/{runId}/events`, flushed every 1 second).
   - On shutdown (`Ctrl+C` / `SIGTERM`), waits for active runs to finish reporting, appends `agent.stopped`, and runs a final 10-second `AuditShipper` flush.

## Pull-Only Config Sync (`ConfigSync`)

Workflow configurations are authored in the portal and stored in `fbmcp-c`. `fbmcp-w` never pushes local configs back.
- **When configs are read**: All assigned configs are read once at startup. After that the open poll is the trigger: it carries the `state` from `GET /agents/{agentId}/workflows`, and `fbmcp-c` ends it when the assigned workflows or a revision changed. The agent then lists its workflows and reads only the configs with a new revision. A change made while the API could not be reached shows in the next poll. A config that cannot be read is tried again after 2 seconds, up to 5 minutes (`ErrorDelay`, `MaxErrorDelay`), and holds back no work.
- **Before a run**: A run asked for in the portal, a scheduled source read and a scheduled cycle with archives read their config first. A scheduled run waits at most 10 seconds for it (`RefreshLimit`), then runs with the config it has.
- Tracks the last synced hash per workflow in `<workflowsDir>/history/<id>.sync.json`.
- Ignores `FBMCP__*` environment overrides during sync comparisons.
- **Validation gate**: Before writing a pulled config, `ConfigSync` validates it against `ConfigValidator`, `WorkflowPolicy` (remote-mode allowlists), and `NativeValidator`. Invalid configs are rejected (`SyncOutcome.PullRejected`), audited as `config.pull.rejected`, and the existing local file is kept.
- **Conflict handling**: If the local file changed since the last synced base hash, the remote config wins (`SyncOutcome.RemoteWon`), the local file is preserved in `WorkflowStore` history with origin `local-overridden`, and `config.conflict` + `config.pulled` are audited.
- `fbmcp config diff -w <id>` computes `JsonDiff.Diff` between the local and remote configs without expanding `${env:}` references.
