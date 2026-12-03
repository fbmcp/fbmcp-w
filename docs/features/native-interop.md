# Native libraries

fbmcp-w runs fbme, fbmp and fbmdr inside its own process, through each library's C# binding. The loader is `src/Fbmcp.Native/`.

## Building them

`scripts/build-native.sh` (Windows: `scripts/build-native.ps1`) builds the three libraries from the sibling repositories `../fbme`, `../fbmp`, `../fbmdr`, or from `$FBMCP_SRC`. It writes to `native/<rid>/`:

| File | Purpose |
|---|---|
| `libfbme`, `libfbmp`, `libfbmdr` (`.dylib`/`.so`) | The libraries. PCRE2 is linked into libfbmp statically when a static PCRE2 is found. |
| `abi.json` | The C struct sizes and field offsets, from `scripts/abi_probe.c`. |
| `versions.json` | The versions the libraries report, from `scripts/version_probe.c`, for example `{"fbme": "0.5.0", "fbmp": "0.1.0", "fbmdr": "0.1.0"}`. |
| `test-plugins/` | fbmp's example parser plugin, for the tests only. |

Run it again after any change in a sibling repository. The build copies the libraries to `runtimes/<rid>/native/` next to the program.

## Loading

At startup fbmcp-w calls `NativeLibraries.Initialize` (`src/Fbmcp.Native/NativeLibraries.cs`). For each library it looks at `native.fbme`, `native.fbmp`, `native.fbmdr` in `fbmcp.json` (a file or a folder) first, then `runtimes/<rid>/native/`, then the program's folder. It loads the file and sets `FBME_LIBRARY`, `FBMP_LIBRARY` and `FBMDR_LIBRARY`, which each binding reads on first use, so the bindings use the same files.
Without `Initialize` (in some tests), each binding finds its library in `runtimes/<rid>/native/` by itself, and no version is checked. libzstd, used only for [segments](segments.md), is taken from the system through `NativeLibraries`' own resolver.

At startup fbmcp-w reads the versions the libraries report and compares them with `versions.json`, which is embedded at build time. It refuses to run against other versions unless `native.checkVersions` is false.

## Bindings

Each library's C# binding lives in its own repo, so there is one C# copy of each ABI, and programs other than fbmcp-w (fbmcp-ai's fbme-mcp, fbmp-mcp and fbmdr-mcp) use it without fbmcp-w:

- **fbme**: `../fbme/bindings/csharp/Fbme` (namespace `Fbme`: `FbmeContext`, `FbmeRequest`, `FbmeManifest`, …).
- **fbmp**: `../fbmp/bindings/csharp/Fbmp` (namespace `Fbmp`: `FbmpContext`, `FbmpSession`, `FbmpResults`, `FbmpStream`, …).
- **fbmdr**: `../fbmdr/bindings/csharp/Fbmdr` (namespace `Fbmdr`).

`src/Fbmcp.Native` references all three as projects. It keeps the loader, the version check and the zstd binding.

## Checks that keep them in step

- **ABI.** Every C struct the fbme and fbmp bindings mirror is listed in `scripts/abi_probe.c`. `tests/Fbmcp.Native.Tests/AbiTests.cs` compares sizes and offsets with the C# structs (the bindings let these tests see their internal structs). A stale build fails fast.
- **Parity.** `src/Fbmcp.Config/Native/NativeParity.cs` lists every native field with its config key, or the reason fbmcp-w sets it. Tests fail when a native field has no entry, or a key does not reach its field.

## Parser plugins

`parse.plugins` lists fbmp parser plugin files or folders, relative to the workflow file. fbmp's parser registry is process-wide, so plugins are loaded only through `FbmpPluginRegistry`: each file is loaded once, shared by every run and check, and unloaded when its last user is done. Validation refuses two workflows that bring different plugins for the same parser name.

Related: [architecture.md](../architecture.md), [deployment.md](deployment.md).
