# Native Interop

`Fbmcp.Native` (`src/Fbmcp.Native/NativeLibraries.cs` and `Zstd.cs`) manages loading, version checking, attestation, and process-shared contexts for the five C++ engines (`fbme`, `fbmp`, `fbmdr`, `fbma`, `fbmq`) and system `libzstd`.

## Library Resolution (`NativeLibraries`)

- Each engine's C# P/Invoke binding project is referenced directly from `$(FbmcpSrc)/<lib>/bindings/csharp/`.
- `NativeLibraries.Initialize(NativeLibraryPaths?)` runs once at startup:
  1. Locates `fbme`, `fbmp`, and `fbmdr` from explicit paths in `fbmcp.json` (`native.<lib>`), or from `<AppContext.BaseDirectory>/runtimes/<rid>/native/<file>`, then `<AppContext.BaseDirectory>/<file>` (`lib<name>.dylib` on macOS, `lib<name>.so` on Linux, `<name>.dll` on Windows).
  2. Sets `FBME_LIBRARY`, `FBMP_LIBRARY`, and `FBMDR_LIBRARY` so each C# binding resolves to the exact handle loaded by `NativeLibraries`.
  3. Compares reported versions (`fbme_version`, `fbmp_version`, `fbmdr_version`) against the embedded `native-versions/<rid>/versions.json` resource when `native.checkVersions` is `true` (default).
  4. Runs native attestation (`fbme_attest`, `fbmp_attest`, `fbmdr_attest`).
- **Lazy source libraries (`NativeLibraries.LoadSource`)**: `fbma` (links `libcurl`) and `fbmq` (links `libpq`, SQLite, DuckDB, MariaDB Connector/C, unixODBC) are loaded only when a workflow reads an `api` or `db` source, or when `fbmcp version` / `fbmcp license` inspects them. They undergo the same version check and attestation (`fbma_attest`, `fbmq_attest`).

## Native Attestation

For every loaded engine (`fbme`, `fbmp`, `fbmdr`, `fbma`, `fbmq`), `VerifyNativeAttestation()` verifies that the `<lib>_attest` export:
1. Rejects a null nonce pointer.
2. Produces deterministic, distinct 64-byte outputs for two random 32-byte nonces (`nonce1`, `nonce2`) and matches on a repeated call with `nonce1`.
3. When `NativeKeyVault` (generated at compile time from `<lib>/src/license/pubkeys.generated.h`) holds the library's primary public key, verifies that the 64-byte output equals `SHA-512("FBMATTEST1|<lib>|<version>|" || nonce1 || expectedKey)`.

## ABI and Build Probes

`scripts/build-native.sh` compiles and runs two C11 probes against the built libraries:
- `scripts/abi_probe.c` -> `native/<rid>/abi.json`: Records C struct sizes and field offsets verified by `Fbmcp.Native.Tests` against the C# interop structs.
- `scripts/version_probe.c` -> `native/<rid>/versions.json`: Embedded as a manifest resource into `Fbmcp.Native` for startup version checks.

## Shared Native Contexts (`SharedContexts`)

`src/Fbmcp.Pipeline/SharedContexts.cs` maintains process-shared `FbmeContext`, `FbmpContext`, `FbmaContext`, and `FbmqContext` instances so concurrent runs share thread pools and memory budgets instead of oversubscribing CPU cores.

## Zstd Compression (`Zstd`)

`Zstd.cs` binds `ZSTD_compressBound`, `ZSTD_compress`, `ZSTD_decompress`, and `ZSTD_isError` via `[LibraryImport]`. Its custom `DllImportResolver` probes `libzstd.so.1`, `libzstd.so`, `libzstd.1.dylib`, `/opt/homebrew/lib/libzstd.1.dylib`, `/usr/local/lib/libzstd.1.dylib`, `libzstd.dll`, and `zstd.dll`. Used by `SegmentSender` to compress `FC2` column sections at level 1.
