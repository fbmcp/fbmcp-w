# Safety: inputs, instances, secrets

fbmcp-w reads files on behalf of remote callers and holds secrets. These rules keep that safe.

## Allowed input roots

Before a run reads anything, each archive must exist, be a readable file, and lie under one of `runtime.allowedInputRoots`. Symbolic links are followed first, so a link cannot point outside a root. The same check applies to a holding archive for terminals.

- An empty list means no limit. That is the default for local use.
- With `remote.enabled: true` the list must not be empty, so a remote request cannot make the agent read any file on the machine.
- When roots are set, `cycle.inputDir` is always allowed too.

`extract.kind` `file` and `xlsx` inputs pass the same check. fbme never reads them, so fbme's archive limits do not apply. A plain file is parsed from disk as it is. A workbook is unzipped by fbmcp-w itself: each sheet is streamed, but the shared strings are held in memory while it is read. Only read workbooks from sources you trust as much as the archives.

## Workflow policy

In remote mode a workflow config comes from fbmcp-c. The instance config lists the plugins, environment variables, output folders and report hosts a workflow may use; anything else is refused before the config is written or run. See [workflow-policy.md](workflow-policy.md).

## One id per instance

- `instanceId` is required. It is on every row and is the agent id towards fbmcp-c. There is no fallback to the machine name.
- Each instance writes a marker file `.fbmcp-instance` with its id into the folders it owns: work, audit, backup and the cycle input folder. A command that changes state refuses to start when a folder belongs to another id. The CLI and the service of the same instance share the folders.
- Across machines, each `serve` process registers with a random session id. fbmcp-c answers 409 when another session uses the same agent id, and the second agent stops.

## Secrets

- Secrets are written as `${env:NAME}` and resolved only in the copy used to run.
- The API token is sent only in request headers. It is not in logs, error messages, the audit trail or the User-Agent.
- The audit trail and the run folders, which can briefly hold extracted log content, are created readable only by their owner.

## Outbound only

fbmcp-w never listens on a port. Every connection to fbmcp-c is made by fbmcp-w.

## Native code

- Every native handle is wrapped so it is always freed.
- No .NET exception crosses into native code: callbacks catch everything, stop the native call and rethrow after it returns.
- Native strings are UTF-8 and are copied out before the native object that owns them is freed.

Related: [audit-trail.md](audit-trail.md), [native-interop.md](native-interop.md), [workflow-policy.md](workflow-policy.md).
