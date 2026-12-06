# Audit trail

The audit trail is an append-only record of what fbmcp-w did, meant as evidence. It is separate from the operational log lines on stderr. The code is `src/Fbmcp.Audit/`.

## Files

In `audit.dir` (`AuditTrail.cs:11-21`):

| File | Content |
|---|---|
| `<yyyy-MM-dd>.ndjson` | One file per UTC day, one entry per line. The chain continues across files. |
| `head.json` | The last entry's seq and hash, signed. It shows when lines were cut off the end. |
| `runs/<runId>.files.ndjson` | The per-file results of one run. Its SHA-256 and line count are in the main trail as `run.files`. |
| `shipped.json` | The last seq fbmcp-c accepted. |
| `.lock` | Held while appending, so the CLI and the service can share the folder. |

The folder is created readable only by its owner (0700 on macOS and Linux, `PrivateDirectory.cs`).

## An entry

```json
{"actor":"alice","data":{"path":"/data/setup.zip","sha256":"5e88…","size":18233},"host":"lab-mac","hash":"a41f…",
 "mac":"0c9e…","prevHash":"77d0…","runId":"01KB3Z…","seq":1042,"time":"2026-11-29T10:00:02.118Z","type":"archive.checked"}
```

- Keys are sorted.
- `hash` is the SHA-256 of the entry's canonical form without `hash` and `mac`. That form includes `prevHash`. So changing, removing, adding or reordering any line breaks the chain. The first entry chains to 64 zeros.
- `mac` is the HMAC-SHA-256 of the same bytes with the key from `audit.hmacKey`. Someone who can edit the file but lacks the key can recompute the hashes, but not the signatures.

## Writing

- Every append takes the lock, re-reads the last entry on disk, and checks it against `head.json`. If they disagree, the append fails instead of extending a broken chain (fail closed).
- Every append is flushed to disk before it returns.
- fbmcp-w refuses to start without the key unless `audit.allowUnsigned: true` (local development only); running unsigned is itself recorded as `audit.unsigned`.
- Commands that change state refuse to start when the trail cannot be written, and a run stops if it cannot record its start or end.
- Secrets are never written: configs keep `${env:}` references, diffs hide secret-looking values, and overrides are recorded by name only.

## What is recorded

| Area | Entry types |
|---|---|
| Commands | `command.started`, `command.finished`, `audit.unsigned` |
| Config | `config.validated`, `workflow.revision.recorded`, `config.pushed`, `config.pulled`, `config.conflict`, `config.pull.rejected`, `config.sync.failed` |
| Runs | `run.started`, `archive.checked`, `terminal.resolved`, `stage.started`, `stage.finished`, `run.files`, `run.finished` (and one line per file in the run file). `run.resources` is sent to fbmcp-c but not recorded here ([run-stats.md](run-stats.md)) |
| Cycles | `cycle.started`, `archive.backed_up`, `archive.backup.failed`, `cycle.finished` |
| Agent | `agent.started`, `agent.stopped`, `agent.duplicate`, `work.claimed`, `work.skipped`, `work.duplicate`, `work.lease.lost`, `work.cancel.requested`, `work.finished` |
| API | `remote.unreachable`, `remote.reachable`, `remote.auth.failed` |
| Licenses | `license.checked`, `license.expiring`, `license.grace`, `license.rejected` |

## Checking

- `fbmcp audit verify` walks the whole trail and reports the first broken entry (file, line, seq, reason): content changed, signature wrong, entry missing or out of order, entry in the wrong day file, run file changed or missing, end cut off.
- `fbmcp audit export --run <id>` prints a run's entries and per-file results as one JSON document, with the verification result.

## Limits

Someone who has the key can rewrite the whole trail. Deleting the whole folder leaves nothing to check locally. Shipping entries to fbmcp-c (`POST /audit/batches`, every minute under `serve`, or `fbmcp audit ship`) keeps a second copy off the machine, and fbmcp-c checks the chain itself.

Related: [remote-agent.md](remote-agent.md), [safety.md](safety.md).
