# Config sync with fbmcp-c

A workflow config can be changed on the agent machine or in the portal. Sync keeps the two in step, per workflow in `remote.workflows` (`src/Fbmcp.Remote/ConfigSync.cs`).

## The rule

For each workflow, fbmcp-w remembers the **base**: the hash both sides last agreed on, in `workflows/history/<id>.sync.json`. It compares its own canonical hashes ([configuration.md](configuration.md)), not fbmcp-c's ETags.

| Local changed | Remote changed | Outcome |
|---|---|---|
| no | no | `unchanged` |
| yes | no | `pushed`: `PUT` with `If-Match` (or `If-None-Match: *` for the first revision) |
| no | yes | `pulled`: the file is replaced and recorded with origin `remote` |
| yes | yes | `conflict`, and **the remote wins**: the local version is kept in history as `local-overridden`, and the audit trail records both hashes and the diff |

A local file without a remote one is pushed. A remote one without a local file is pulled.

## Safety

- A pulled config is loaded and validated with the native checks before it is written. An invalid one is rejected (`config.pull.rejected`) and the local file stays.
- A push is validated first. If fbmcp-c answers 412 because the remote changed meanwhile, sync looks again, now as a conflict.
- Configs travel with `${env:}` references in place, so secrets never leave the machine. Diffs in the audit trail hide secret-looking values (`src/Fbmcp.Audit/JsonDiff.cs`).
- `FBMCP__` environment overrides never take part: they are not pushed and do not count as a local change.
- If fbmcp-c is down, fbmcp-w keeps working with the last good config and records `config.sync.failed`.

## When it runs

- `fbmcp serve`: at start, then every `remote.sync.intervalSec` (default 300, at least 10), and before a work item that asks for the latest revision.
- `fbmcp config sync [-w <id>]`: the rule above.
- `fbmcp config pull`: takes the remote, whatever changed locally.
- `fbmcp config push`: pushes, but refuses when the remote changed since the last sync.
- `fbmcp config diff -w <id>`: shows the differences without changing anything.

Audit entries: `config.pushed`, `config.pulled`, `config.conflict`, `config.pull.rejected`, `config.sync.failed`.

Related: [remote-agent.md](remote-agent.md).
