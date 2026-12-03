# Native libraries

fbmcp-w runs fbme, fbmp and fbmdr inside its own process. The code is `src/Fbmcp.Native/`.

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

`NativeLibraries` registers a resolver for the P/Invoke calls (`NativeLibraries.cs:35`). It looks at `native.fbme`, `native.fbmp`, `native.fbmdr` in `fbmcp.json` (a file or a folder) first, then `runtimes/<rid>/native/`, then the program's folder. libzstd, used only for [segments](segments.md), is taken from the system.

At startup fbmcp-w reads the versions the libraries report and compares them with `versions.json`, which is embedded at build time. It refuses to run against other versions unless `native.checkVersions` is false.

## Bindings

- **fbme and fbmp**: P/Invoke in `Fbme/FbmeInterop.cs` and `Fbmp/FbmpInterop.cs`, with managed wrappers (`FbmeContext`, `FbmpSession`, `FbmpResults`, `FbmpStream`, …).
- **fbmdr**: the C# binding project in `../fbmdr/bindings/csharp/Fbmdr`, used as a project reference so there is only one C# copy of its ABI.

## Checks that keep them in step

- **ABI.** Every C struct fbmcp-w mirrors is listed in `scripts/abi_probe.c`. `tests/Fbmcp.Native.Tests/AbiTests.cs` compares sizes and offsets with the C# structs. A stale build fails fast.
- **Parity.** `src/Fbmcp.Config/Native/NativeParity.cs` lists every native field with its config key, or the reason fbmcp-w sets it. Tests fail when a native field has no entry, or a key does not reach its field.

## Parser plugins

`parse.plugins` lists fbmp parser plugin files or folders, relative to the workflow file. fbmp's parser registry is process-wide, so plugins are loaded only through `FbmpPluginRegistry`: each file is loaded once, shared by every run and check, and unloaded when its last user is done. Validation refuses two workflows that bring different plugins for the same parser name.

Related: [architecture.md](../architecture.md), [deployment.md](deployment.md).
