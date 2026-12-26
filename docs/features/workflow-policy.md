# Workflow policy (remote mode)

In remote mode, workflow configs come from fbmcp-c. The workflow policy keeps a config from making an agent load code, read its secrets or send its rows anywhere. The policy is written in the instance config, which only the machine's operator writes. A workflow cannot change it.

## What a workflow may do

| Workflow key | Rule | Instance setting |
|---|---|---|
| `parse.plugins`, `reporters[].plugin`, `report.runtime.plugin_dirs` | The path, links followed, must be listed exactly | `runtime.allowedPlugins` (empty: no plugins) |
| `${env:NAME}` anywhere | `NAME` must be listed | `runtime.allowedEnv` (empty: none) |
| reporter `path`, `dead_letter_path`, `ca_file` | Must be under a listed folder, links followed. `-` (stdout) is allowed | `runtime.allowedOutputRoots`; `runtime.workDir` is always allowed |
| reporter `url`, `proxy` | `https` (http only for localhost), and the host must be listed | `runtime.allowedReportHosts`; the host of `remote.baseUrl` is always allowed |
| reporter `verify_tls` | Must not be `false` | none |
| `source.api.url` | The host and port must be listed; plain http needs the second list too. No secret-looking query parameter in the URL | `runtime.allowedApiHosts`, `runtime.allowedHttpApiHosts` |
| `source.api.headers`, `source.api.query` | Secret-looking names (auth, token, key, secret, password, cookie, signature, session) must be `${env:NAME}` | none |
| `source.api.caFile` | Must be under a listed folder | `runtime.allowedOutputRoots`; `runtime.workDir` is always allowed |
| `source.db.connection` (postgres) | Every host and port must be listed; no `service`, `servicefile` or `passfile`; a password must be `${env:NAME}` | `runtime.allowedConnections` |
| `source.plug.name` | Must be the name of a listed plug | `runtime.plugs` |
| `source.plug.settings` | Secret-looking names must be `${env:NAME}` | none |
| `source.db.connection` (sqlite) | The file must be under a listed folder | `runtime.allowedInputRoots` |

Some variables are never readable, whatever `allowedEnv` says:

- `FBMCP_API_TOKEN` and `FBMCP_AUDIT_KEY`;
- every name starting with `KEYCLOAK_` or `FBMCP__`;
- the variables that `remote.auth.token` and `audit.hmacKey` of this instance use, whatever their name.

The rules cover every reporter list: `report.reporters`, `summary.reporters`, `categories.reporters`, `rules.rowReporters` and `rules.summaryReporters`. `--set` values of a work item are checked too, because the policy runs on the final config.

## Reporters that send to fbmcp-c

A workflow never names the agent token. Before a run, fbmcp-w adds its own credential (`remote.auth`) to every http reporter whose URL has the same scheme, host and port as `remote.baseUrl`, and replaces any auth that reporter names itself. Reporters to other hosts never get it. The credential is added only to the copy used to run, so it is not in the hash, the audit trail or `run.json`.

## When it runs

- When a config is pulled: a config that breaks the policy is rejected and never written.
- Before every run: in `fbmcp serve` (work items, cycles and source schedules), `fbmcp run`, `fbmcp cycle` and `fbmcp validate`. This is a second line of defence for files changed on disk.

The policy goes before the native checks, because those load `parse.plugins`. A local instance has no policy: its workflow files are written by its own operator.

## Example

```json
"runtime": {
  "workDir": "./work",
  "allowedInputRoots": ["/data/inbox"],
  "allowedOutputRoots": ["/data/reports"],
  "allowedReportHosts": ["siem.example.com"],
  "allowedEnv": ["SIEM_TOKEN"],
  "allowedPlugins": []
}
```

Related: [safety.md](safety.md), [config-sync.md](config-sync.md), [sandbox.md](sandbox.md).
