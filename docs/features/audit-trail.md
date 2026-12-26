# Audit Trail

`Fbmcp.Audit` (`src/Fbmcp.Audit/`) provides an append-only, hash-chained, HMAC-SHA-256 signed NDJSON audit trail for all state-changing CLI commands, workflow runs, cycles, config syncs, and license checks.

## On-Disk Layout (`audit.dir`)

- `<yyyy-MM-dd>.ndjson`: One file per UTC day, one JSON entry per line. Sequence numbers (`seq`) and hash links (`prevHash` -> `hash`) chain continuously across day files.
- `head.json`: Records the latest `seq`, `hash`, `time`, and HMAC (`mac` over `head:<seq>:<hash>`). Written atomically via `head.json.tmp` with `Flush(flushToDisk: true)` after every append to detect tail truncation.
- `runs/<runId>.files.ndjson`: Per-file results for each run. When closed (`RunFileWriter.Close()`), its SHA-256 hash and line count are committed into a `run.files` entry in the main trail.
- `.lock`: Exclusive file lock (30-second acquisition timeout) allowing multiple `fbmcp` processes to append safely.
- `shipped.json`: Maintained by `AuditShipper` to record the last `seq` accepted by `fbmcp-c`.

## Entry Format and Cryptography (`AuditEntry`)

Each line contains sorted JSON keys: `actor`, `data`, `hash`, `host`, optional `mac`, `prevHash`, optional `runId`, `seq`, `time` (UTC ISO 8601 with milliseconds), and `type`.
- `prevHash` of `seq == 1` is 64 zero characters (`AuditEntry.Genesis`).
- `hash` is lowercase hex SHA-256 of the canonical JSON bytes (sorted keys, compact encoding) of the entry without `hash` and `mac`.
- `mac` is lowercase hex HMAC-SHA-256 of the same canonical bytes using `audit.hmacKey` (UTF-8 bytes).
- If `audit.hmacKey` is empty and `audit.allowUnsigned` is `false` (default), state-changing commands refuse to start. When `audit.allowUnsigned` is `true`, entries omit `mac` and an `audit.unsigned` entry is recorded.

## Fail-Closed Append Behavior

Before every append, `AuditTrail.ReadTail()` reads the last entry on disk and verifies it against `head.json` (checking the HMAC signature on `head.json`, verifying `head.Seq <= last.Seq`, and matching hashes). Any tampering or truncation throws `AuditException` and halts the command or `AgentService` rather than extending a broken chain.

## Verification, Export, and Shipping

- **`fbmcp audit verify`** (`AuditVerifier.Verify()`): Scans every daily file in chronological order, verifying contiguous `seq`, `prevHash` linkage, recomputed SHA-256 `hash`, day-file date matching, HMAC-SHA-256 `mac` (when key is configured), `head.json` consistency, and SHA-256 + line count of every referenced `runs/<runId>.files.ndjson`. Stops at the first `AuditProblem` and exits `1`.
- **`fbmcp audit export --run <runId>`** (`AuditVerifier.Export()`): Runs full verification and outputs JSON containing `runId`, `trailVerified`, `signaturesChecked`, `problem`, `entries`, and `files`.
- **`fbmcp audit ship`** (`AuditShipper.ShipAsync()`): Sends entries with `seq > shipped.json` in batches of 500 to `POST /audit/batches` and updates `shipped.json` atomically. Also runs every 1 minute in `fbmcp serve`.
