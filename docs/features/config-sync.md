# Config sync with fbmcp-c

Workflow configs are stored only in fbmcp-c, through the portal (daph) or fbmcp-admin. fbmcp-w only pulls them, per workflow in `remote.workflows` (`src/Fbmcp.Remote/ConfigSync.cs`). An agent token cannot store a config: fbmcp-c has no such call for agents.

## The rule

For each workflow, fbmcp-w remembers the **base**: the hash it last pulled, in `workflows/history/<id>.sync.json`. It compares its own canonical hashes ([configuration.md](configuration.md)), not fbmcp-c's ETags.

| Local file | Remote | Outcome |
|---|---|---|
| any | none | `nothing`: a local file is never sent; store the config in the portal |
| same as remote | same | `unchanged` |
| unchanged since the last pull | changed | `pulled`: the file is replaced and recorded with origin `remote` |
| changed locally | changed or not | `remotewon`: the remote is taken again; the local version is kept in history as `local-overridden`, and the audit trail records both hashes and the diff |

## Safety

- A pulled config is loaded and checked before it is written: the validator, then the instance's [workflow policy](workflow-policy.md), then the native checks. An invalid one is rejected (`config.pull.rejected`) and the local file stays. The policy goes before the native checks, because those load `parse.plugins`.
- Configs travel with `${env:}` references in place, so secrets never leave the machine. Diffs in the audit trail hide secret-looking values (`src/Fbmcp.Audit/JsonDiff.cs`).
- `FBMCP__` environment overrides never take part: they do not count as a local change.
- If fbmcp-c is down, fbmcp-w keeps working with the last good config and records `config.sync.failed`.

## When it runs

- `fbmcp serve`: at start, then every `remote.sync.intervalSec` (default 300, at least 10), and before a work item that asks for the latest revision.
- `fbmcp config sync [-w <id>]`: the rule above.
- `fbmcp config pull`: takes the remote, whatever changed locally.
- `fbmcp config diff -w <id>`: shows the differences without changing anything.

Audit entries: `config.pulled`, `config.conflict`, `config.pull.rejected`, `config.sync.failed`.

Related: [remote-agent.md](remote-agent.md).
