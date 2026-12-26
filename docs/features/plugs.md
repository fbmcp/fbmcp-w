# External Plugs

Plugs (`source.kind: "plug"`) are standalone executables that fetch data from external websites or services and emit CSV files for `fbmcp-w` to parse with `fbmp`. Implementation lives in `src/Fbmcp.Pipeline/PlugRunner.cs` and `SourceRunner.ReadPlug()`.

## Instance Registration (`runtime.plugs`)

A workflow never specifies an executable path. The operator registers allowed plugs in `fbmcp.json` under `runtime.plugs` (required in both local and remote mode):
- `name`: Lowercase letters, digits, and `-`. Referenced by `workflow.source.plug.name`.
- `path`: Full path to the executable (in `fbmcp-docker`, plugs from `fbmcp-plugs` live in `/opt/fbmcp/plugs`).
- `allowedHosts`: Hosts (`host` or `host:port`) the plug is permitted to contact. Passed to the plug in the request JSON.
- `timeoutSec`: Maximum fetch duration before the process tree is killed (default `21600`, 6 hours).

## Process Isolation

When `PlugRunner.Fetch()` starts a plug:
- Clears the child process environment completely so the plug cannot read `FBMCP_API_TOKEN`, `FBMCP_AUDIT_KEY`, or other host secrets.
- Passes only `SSL_CERT_FILE` and `SSL_CERT_DIR` (when set), `PATH=/usr/bin:/bin`, `HOME=<outDir>/.tmp`, `TMPDIR=<outDir>/.tmp` (plus `TEMP`, `TMP`, and `SystemRoot` on Windows).
- Sets `WorkingDirectory` to `<runDir>/plug` (an owner-only directory deleted after the run).
- Creates a persistent `<workDir>/plugs/<workflowId>` directory passed as `stateDir` for multi-batch downloads.
- Redacts any resolved `${env:}` setting values and `httpsProxyAuthorization` from stderr logs and reply messages (replacing them with `***`) before recording them in run results.
- Kills the entire process tree on cancellation or timeout.

## Protocol v1 (JSON over stdin / stdout)

### Request (written to stdin)

```json
{
  "protocol": 1,
  "workflow": "<workflow-id>",
  "settings": { "...": "..." },
  "cursor": "<previous-cursor-or-null>",
  "outDir": "<runDir>/plug",
  "stateDir": "<workDir>/plugs/<workflow-id>",
  "allowedHosts": ["example.com"],
  "proxy": "http://proxy:3128",
  "proxyAuthorization": "Basic ..."
}
```

### Reply (read from stdout, max 8 MiB)

```json
{
  "status": "ready | more | nothing | failed",
  "files": ["relative/output.csv"],
  "rows": 1234,
  "originals": ["relative/raw-download.xlsx"],
  "cursor": "<opaque-next-cursor>",
  "message": "optional note or failure reason",
  "requests": 5,
  "bytes": 65536
}
```

Validation rules enforced by `PlugRunner`:
- `status` must be `ready`, `more`, `nothing`, or `failed`.
- Non-failed replies must include a non-empty `cursor` under 4 MB (`(4 * 1024 * 1024) - 64` bytes).
- `more` must advance `cursor` relative to the input cursor.
- `nothing` must not return `files` or non-zero `rows`.
- Every path in `files` and `originals` must be a relative path that resolves inside `outDir` (following symlinks via `RealPaths`).

## Cursor Packaging (`PlugCursor`)

`fbmcp-w` prefixes the plug's cursor with `more:` when `status == "more"` and `done:` otherwise. When `SourceScheduler` sees a `more:` cursor, it triggers the next fetch immediately instead of waiting for `source.schedule`.

## Original File Archiving and Parsing

1. Before parsing begins, `PlugRunner.KeepOriginals()` copies all files listed in `reply.originals` into `<backup.dir>/sources/<workflowId>/<yyyy-MM-dd>/<runId>/`, verifying each copy's SHA-256 via a `.partial` temp file. If an earlier run already archived a file with the same name, size, and SHA-256, it reuses that copy. `backup.retentionDays` never prunes `sources/`.
2. `SourceRunner.ReadPlug()` parses each file in `reply.files` in order with `fbmp` using `workflow.parse.parser` and `workflow.parse.settings`.
3. When `workflow.parse.filter` is null, `ReadPlug()` verifies that `malformed == 0` and that total `recordsSeen` equals `reply.rows`; any mismatch fails the run and prevents the cursor from advancing.
4. `<runDir>/plug` is deleted after the run completes.
