# Licensing and Integrity

`fbmcp-w` enforces offline Ed25519 licensing (`FBM1`) for itself and its native engines, combined with compile-time Roslyn integrity generation/analysis, runtime witness/proof coupling, and signed binary manifests (`FBMINT1`).

## Offline Licensing (`FBM1`)

Implemented in `src/Fbmcp.Config/Licensing/` (`LicenseVerifier.cs`, `LicenseResolver.cs`, `Ed25519Verifier.cs`).

### License Lookup Order (`LicenseResolver`)

For `fbmcp-w`:
1. `license.path` in `fbmcp.json`
2. `FBMCP_W_LICENSE` environment variable (raw token)
3. `FBMCP_W_LICENSE_FILE` environment variable (file path)
4. `<license.dir>/fbmcp-w.lic` (default `./licenses/fbmcp-w.lic`)
5. Standard paths: `./fbmcp-w.lic`, `<AppContext.BaseDirectory>/fbmcp-w.lic`, `/etc/fbm/fbmcp-w.lic` (or `%ProgramData%\fbm\fbmcp-w.lic` on Windows).

For native modules (`fbme`, `fbmp`, `fbma`, `fbmq`, `fbmdr`), `LicenseResolver` checks the explicit `license.<module>Path` field, then `<license.dir>/<module>.lic` (falling back to each native library's own environment variable lookup when null).

### Verification Rules (`LicenseVerifier.Verify`)

1. Token format: `FBM1.<base64url-json-payload>.<base64url-64byte-ed25519-sig>`.
2. Key lookup: Looks up `kid` in `MaskedKeyVault.GetKeys()` (derived at build time from `PubKeys.Generated.cs` and verified against `CommitmentSha512`).
3. Signature: Verifies Ed25519 signature over `FBM1.<payload>`.
4. Claims: Checks revocation (`RevokedJtis`), `product == "fbmcp-w"`, `currentMajor <= max_major`, clock skew (24-hour tolerance against `FbmcpBuildEpoch`, `iat`, and optional high-water mark), and `nbf`.
5. Expiration (`exp == 0` is perpetual):
   - `Valid` -> usable.
   - Within `warn_days` before `exp` -> `ExpiringSoon` (usable, logs warning and `license.expiring` audit event).
   - Between `exp` and `exp + grace_days` -> `GracePeriod` (usable, logs warning and `license.grace` audit event).
   - Past `exp + grace_days` -> `Expired` (rejected, exit code `4`).
6. Usable verifications attach a `RuntimeSeal.LicenseProof` (per-process HMAC-SHA-256 tag over product, `jti`, state, `exp`, source, and random 16-byte nonce) verified at execution boundaries.

## Compile-Time Source Generator and Analyzers (`Fbmcp.Config.Integrity.Generators`)

- **`WorkerIntegritySourceGenerator`**:
  - Generates `MaskedKeyVault.g.cs` in `Fbmcp.Config` (XOR-masked license and integrity public keys plus SHA-512 commitments and `IsEnforcedBuild`).
  - Generates `NativeKeyVault.g.cs` in `Fbmcp.Native` (XOR-masked primary public keys extracted from sibling `<lib>/src/license/pubkeys.generated.h` for native attestation).
  - Generates `[ModuleInitializer]` witness registrations in `Fbmcp.Config`, `Fbmcp.Pipeline`, and `Fbmcp.Remote` bound to `FbmcpBuildEpoch`.
- **`WorkerLicenseIntegrityAnalyzer`**: Emits build-breaking error diagnostics if licensing or runtime seal calls are removed or bypassed:
  - `FBMINT001`: `LicenseVerifier` must retain `Verify`, `DefaultPublicKeys`, `Ed25519Verifier`, and `RuntimeSeal`.
  - `FBMINT002`: `LicenseResolver.VerifyWorkerLicense` must delegate to `LicenseVerifier`.
  - `FBMINT003`: `WorkflowRunner`, `AgentService`, and `CliApp` must retain `RuntimeSeal`, `StartupIntegrity`, and license checks.

## Startup Binary Integrity (`StartupIntegrity` & `FBMINT1`)

- During release packaging (`scripts/package.sh` / `scripts/harden.mjs`), `FbmcpIntegrityEnforce=true` embeds the integrity public key (`FbmcpIntegrityKeyId`, `FbmcpIntegrityPublicKeyHex`) into `MaskedKeyVault`.
- `scripts/harden.mjs` strips `.pdb`/`.dbg`/`.dSYM` debug files and writes `integrity.json` containing an Ed25519-signed `FBMINT1.<payload>.<sig>` token listing the size and SHA-512 digest of `fbmcp` and every `.so`/`.dylib`/`.dll` in the distribution.
- `scripts/verify-dist.mjs` validates the manifest, file hashes, absence of debug symbols, and a negative tamper check.
- At startup, `StartupIntegrity.VerifyOnStartup()` verifies `integrity.json` whenever the file exists or `IsEnforcedBuild` is `true`, failing with exit code `1` on any missing file, size mismatch, SHA-512 mismatch, or invalid signature.
