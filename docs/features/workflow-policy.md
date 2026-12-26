# Remote-Mode Workflow Policy

When `remote.enabled` is `true`, workflow configs come from `fbmcp-c`. `WorkflowPolicy` (`src/Fbmcp.Config/Validation/WorkflowPolicy.cs`) enforces machine-local allowlists defined by the operator in `fbmcp.json` so a remote workflow cannot load arbitrary native plugins, read host secrets, write files outside approved directories, or contact unapproved hosts or databases.

When `remote.enabled` is `false`, `WorkflowPolicy.From()` returns `null` and only `runtime.plugs` and `runtime.allowedInputRoots` (when non-empty) are enforced.

## Environment Variable Restrictions (`runtime.allowedEnv`)

- Every `${env:NAME}` reference in the written workflow config must be listed in `runtime.allowedEnv`.
- Even if listed in `runtime.allowedEnv`, the following are unconditionally blocked:
  - `FBMCP_API_TOKEN`, `FBMCP_AUDIT_KEY`
  - Any variable referenced by `remote.auth.token` or `audit.hmacKey` in `fbmcp.json`
  - Any variable starting with `KEYCLOAK_` or `FBMCP__` (case-insensitive).

## Plugin and File Path Restrictions

- **`runtime.allowedPlugins`**: Every path in `parse.plugins[]`, `report.runtime.plugin_dirs[]`, and any reporter `plugin` field must resolve (following symlinks via `RealPaths`) to an entry in `runtime.allowedPlugins`. Empty means no plugins are allowed.
- **`runtime.allowedOutputRoots`**: Every reporter `path`, `dead_letter_path`, and `ca_file` (across `report`, `summary`, `categories`, `rules.rowReporters`, `rules.summaryReporters`) and `source.api.caFile` must resolve under `runtime.workDir` or `runtime.allowedOutputRoots` (`"-"` stdout is permitted).
- **`runtime.allowedInputRoots`**: Required in remote mode. Archive inputs and `sqlite`/`duckdb` database files must resolve under `runtime.allowedInputRoots`.

## Reporter Network Restrictions (`runtime.allowedReportHosts`)

- Reporter `url` and `proxy` fields must be absolute `https://` URLs (`http://` is permitted only for loopback hosts).
- The host must be listed in `runtime.allowedReportHosts` (the host of `remote.baseUrl` is automatically included).
- `verify_tls: false` is always rejected.

## Source Restrictions

- **API sources (`source.api`)**:
  - Host and port must match `runtime.allowedApiHosts` (`host` or `host:port`).
  - Plain `http://` additionally requires the host/port in `runtime.allowedHttpApiHosts`.
  - Query parameters in `url` whose names contain secret keywords (`auth`, `token`, `key`, `secret`, `password`, `cookie`, `signature`, `session`) are rejected.
  - Any `headers` or `query` entry whose name contains a secret keyword must use `${env:NAME}` (not a literal secret).
- **Database sources (`source.db`)**:
  - `sqlite` and `duckdb`: file path must be under `runtime.allowedInputRoots`.
  - `postgres`: `service`, `servicefile`, and `passfile` options are forbidden; `host` or `hostaddr` is required and every target host:port (or Unix socket folder) must match `runtime.allowedConnections`; `password` must be `${env:NAME}`.
  - `mysql` and `sqlserver`: host/server and port must match `runtime.allowedConnections` (SQL Server named instances with `\` are rejected so the port is explicit); password must be `${env:NAME}`.
- **Plug sources (`source.plug`)**:
  - `source.plug.name` must match an entry in `runtime.plugs`.
  - Any setting key containing a secret keyword must use `${env:NAME}`.
