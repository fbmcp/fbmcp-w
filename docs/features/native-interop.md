# Native libraries

fbmcp-w runs fbme, fbmp, fbma, fbmq and fbmdr inside its own process through each library's C# binding.

## Building

`scripts/build-native.sh` (Windows: `scripts/build-native.ps1`) builds the libraries from the sibling repositories (`../fbme`, `../fbmp`, `../fbma`, `../fbmq` and `../fbmdr`), or from `$FBMCP_SRC`. It writes to `native/<rid>/`:

| File | Purpose |
|---|---|
| `libfbme`, `libfbmp`, `libfbma`, `libfbmq`, `libfbmdr` | The libraries. PCRE2 is linked into libfbmp statically when a static PCRE2 is found. |
| `libduckdb` | Linux only: DuckDB, which no distribution packages. libfbmq finds it next to itself. |
| `abi.json` | The C struct sizes and field offsets. |
| `versions.json` | The versions the libraries report. |
| `test-plugins/` | fbmp's example parser plugin, for the tests only. |

The build copies the libraries to `runtimes/<rid>/native/` next to the program.

## Loading

At startup fbmcp-w looks for fbme, fbmp and fbmdr at `native.fbme`, `native.fbmp` and `native.fbmdr` in `fbmcp.json` (a file or a folder) first, then `runtimes/<rid>/native/`, then the program's folder. It loads the file and tells each binding which file to use, so all bindings share it.

At startup fbmcp-w compares the versions the libraries report with `versions.json`, which is embedded at build time. It refuses to run against other versions unless `native.checkVersions` is false.

fbma and fbmq (`native.fbma`, `native.fbmq`) are loaded when the first source run needs them, and pass the same version and attestation checks then. fbmq links the database clients (libpq 17 or newer, MariaDB Connector/C, unixODBC, SQLite, DuckDB), so a machine without them still runs every file workflow. A source run there fails with the name of the missing library, and `fbmcp version` shows the same reason.

libzstd, used for segments, is taken from the system.

## Bindings

Each library's C# binding lives in its own repository, so there is one C# copy of each ABI, and other programs use it without fbmcp-w: the `Fbme`, `Fbmp`, `Fbma`, `Fbmq` and `Fbmdr` bindings.

fbmcp-w references them all and keeps the loader, the version check and the zstd binding.

The C struct layouts are checked against the C headers, and every native field has a config key or a stated reason for being set by fbmcp-w.

## Parser plugins

`parse.plugins` lists fbmp parser plugin files or folders, relative to the workflow file. fbmp's parser registry is process-wide, so each plugin file is loaded once, shared by every run and check, and unloaded when its last user is done. Validation refuses two workflows that bring different plugins for the same parser name.

Related: [architecture.md](../architecture.md), [deployment.md](deployment.md), [licensing.md](licensing.md).
