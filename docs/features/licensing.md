# Licensing

fbmcp-w, fbme, fbmp and fbmdr each need an offline license file. fbmcp-w checks its own license and hands the fbme, fbmp and fbmdr license paths to the native libraries, which check theirs. A workflow that reads an API also needs a license for fbma, and one that reads a database for fbmq.

## The token

A license is one line of text: `FBM1.<payload>.<signature>`, both parts base64url. The signature is Ed25519 over `FBM1.<payload>`, checked against public keys built into the program. The payload is JSON:

```json
{"v":1,"kid":"k1","jti":"lic-0042","product":"fbmcp-w","customer":"Example Ltd",
 "iat":1764547200,"nbf":1764547200,"exp":1796083200,"warn_days":30,"grace_days":14,"max_major":0}
```

A license is checked in this order: format, known key, signature, revocation, product name, major version, clock and time window. `exp: 0` is a perpetual license.

| State | Usable | When |
|---|---|---|
| `Valid` | yes | Before the warning window. |
| `ExpiringSoon` | yes | Within `warn_days` of `exp`. |
| `GracePeriod` | yes | After `exp`, within `grace_days`. |
| `Expired` | no | After the grace period. |
| `Missing`, `InvalidFormat`, `UnknownKey`, `InvalidSignature`, `Revoked`, `WrongProduct`, `UnsupportedVersion`, `ClockSkew`, `NotYetValid` | no | As named. |

## Where the files are found

fbmcp-w's own license, first found wins:

1. `license.path` in `fbmcp.json`;
2. the token in `FBMCP_W_LICENSE`;
3. the file named in `FBMCP_W_LICENSE_FILE`;
4. `<license.dir>/fbmcp-w.lic` (default `./licenses`);
5. `./fbmcp-w.lic`, then the file next to the program, then `/etc/fbm/fbmcp-w.lic` (Windows: `%ProgramData%\fbm\fbmcp-w.lic`).

fbme, fbmp and fbmdr: `license.fbmePath` / `license.fbmpPath` / `license.fbmdrPath`, else `<license.dir>/fbme.lic` / `fbmp.lic` / `fbmdr.lic` if it exists. Otherwise the libraries look on their own. fbma and fbmq work the same way (`license.fbmaPath`, `license.fbmqPath`, `fbma.lic`, `fbmq.lic`).

```jsonc
"license": { "dir": "./licenses", "path": null, "fbmePath": null, "fbmpPath": null, "fbmdrPath": null }
```

## Enforcement

- `run`, `cycle`, `config sync|pull|push` and `serve` check fbmcp-w's license first. An unusable license stops the command with exit code 4 and a `license.rejected` audit entry. A usable one is recorded, with a warning on stderr when it is expiring or in grace.
- `serve` checks again before it polls for each work item and stops when the license is no longer usable.
- The fbme and fbmp license paths go into the shared native contexts and into the native validation of workflows.
- Every fbmdr context of a run gets the fbmdr license path. An unusable fbmdr license fails the run before it reads any input.
- On register, the agent sends the state of the four licenses to fbmcp-c, and of fbma's and fbmq's.
- A missing fbma or fbmq license stops only the workflows that need it.

## Commands

```sh
fbmcp license status [--json]                   # all six; exit 4 if fbmcp-w's, fbme's, fbmp's or fbmdr's is not usable
fbmcp license verify my.lic --product fbme      # one file, offline
```

Every build trusts only fbmcp-l's real keys.

Related: [cli.md](cli.md), [audit-trail.md](audit-trail.md).
