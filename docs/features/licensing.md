# Licensing

fbmcp-w, fbme and fbmp each need an offline license file. fbmcp-w checks its own license in C# (`src/Fbmcp.Config/Licensing/`). It hands the fbme and fbmp license paths to the native libraries, which check their own (`Fbme/FbmeContext.cs`, `Fbmp/FbmpContext.cs`).

## The token

A license is one line of text: `FBM1.<payload>.<signature>`, both parts base64url. The signature is Ed25519 over `FBM1.<payload>`, checked against public keys built into the program (`Licensing/Ed25519Verifier.cs`, `Licensing/PubKeys.Generated.cs`). The payload is JSON:

```json
{"v":1,"kid":"k1","jti":"lic-0042","product":"fbmcp-w","customer":"Example Ltd",
 "iat":1764547200,"nbf":1764547200,"exp":1796083200,"warn_days":30,"grace_days":14,"max_major":0}
```

`LicenseVerifier.Verify` (`Licensing/LicenseVerifier.cs:39`) checks, in this order: format, known key, signature, revocation, product name, major version (`max_major`), clock (the time may not be more than a day before the build, the issue time, or a given high-water mark), and the time window. `exp: 0` is a perpetual license.

| State | Usable | When |
|---|---|---|
| `Valid` | yes | Before the warning window. |
| `ExpiringSoon` | yes | Within `warn_days` of `exp`. |
| `GracePeriod` | yes | After `exp`, within `grace_days`. |
| `Expired` | no | After the grace period. |
| `Missing`, `InvalidFormat`, `UnknownKey`, `InvalidSignature`, `Revoked`, `WrongProduct`, `UnsupportedVersion`, `ClockSkew`, `NotYetValid` | no | As named. |

## Where the files are found

fbmcp-w's own license, first found wins (`Licensing/LicenseResolver.cs`):

1. `license.path` in `fbmcp.json`;
2. the token in `FBMCP_W_LICENSE`;
3. the file named in `FBMCP_W_LICENSE_FILE`;
4. `<license.dir>/fbmcp-w.lic` (default `./licenses`);
5. `./fbmcp-w.lic`, then `fbmcp-w.lic` next to the program, then `/etc/fbm/fbmcp-w.lic` (Windows: `%ProgramData%\fbm\fbmcp-w.lic`).

fbme and fbmp: `license.fbmePath` / `license.fbmpPath`, else `<license.dir>/fbme.lic` / `fbmp.lic` if it exists. Otherwise the libraries look on their own (for example `FBME_LICENSE*`, `FBMP_LICENSE*`).

```jsonc
"license": { "dir": "./licenses", "path": null, "fbmePath": null, "fbmpPath": null }
```

## Enforcement

- `run`, `cycle`, `config sync|pull|push` and `serve` check fbmcp-w's license first. An unusable license stops the command with exit code 4 and a `license.rejected` audit entry. A usable one is recorded as `license.checked`, `license.expiring` or `license.grace`, with a warning on stderr for the last two.
- `serve` checks again before it polls for each work item. When the license is no longer usable, it records `license.rejected` and stops.
- The fbme and fbmp license paths go into the shared native contexts and into the native validation of workflows. The shared contexts are keyed by options and license path ([shared-native-contexts.md](../performance/shared-native-contexts.md)).
- On register, the agent sends the state of all three licenses to fbmcp-c (`licenses` in `AgentRegistration`).

## Commands

```sh
fbmcp license status [--json]                   # all three; exit 4 if one is not usable
fbmcp license verify my.lic --product fbme      # one file, offline
```

## Test keys

Debug and test builds also trust a test signing key (`TestPubKeys.Generated.cs`); NativeAOT release builds do not (`FbmcpEnableTestLicenseKey` in `Directory.Build.props`). `FBMCP_TEST_LICENSE_KEYS=1 scripts/build-native.sh` builds fbme and fbmp with their test keys too. The tests use the vectors in `tests/TestVectors/`.

This feature is in the working tree but not committed yet.

Related: [cli.md](cli.md), [audit-trail.md](audit-trail.md).
