# Installing and running fbmcp-w

## Install (macOS ARM64)

```sh
shasum -a 256 -c fbmcp-w-0.1.0-osx-arm64.tar.gz.sha256
tar xzf fbmcp-w-0.1.0-osx-arm64.tar.gz
cd fbmcp-w-0.1.0-osx-arm64
./fbmcp version
```

The package needs no .NET: `fbmcp` is a native binary. Keep `runtimes/osx-arm64/native/` next to it, or point `native.fbme`, `native.fbmp` and `native.fbmdr` in `fbmcp.json` at the libraries.

- It needs macOS 15 or later.
- The binary is not signed with an Apple Developer ID or notarized. A downloaded copy is blocked by Gatekeeper until you remove the quarantine flag (`xattr -dr com.apple.quarantine fbmcp-w-0.1.0-osx-arm64`), or until the release process signs and notarizes it.
- fbmcp-w refuses to start when the native libraries report other versions than the ones it was built and tested with. Keep the files of one package together.

## Configure

1. Copy `examples/fbmcp.json` and `examples/workflows/` to where the instance should live, for example `/usr/local/var/fbmcp`.
2. Give the instance its own `instanceId` (required). Every instance on every machine needs a different one: it is reported on every row and is the instance's agent id towards the API. Two instances on one machine also need their own work, audit, backup and input folders; fbmcp-w refuses to start when a folder belongs to another instance (it keeps the owner's id in `.fbmcp-instance`).
3. Set `backup.dir` and `backup.mode` (`copy` or `move`). For scheduled cycles, set `cycle.inputDir` and `cycle.intervalSec` (docs/plan.md, 10.5).
4. Set the audit key in the environment, never in the file: `FBMCP_AUDIT_KEY` (32 or more random characters, for example `openssl rand -hex 32`). Keep it somewhere safe: without it the audit trail cannot be verified.
5. For remote mode, set `remote.enabled`, `remote.baseUrl`, `remote.workflows`, `runtime.allowedInputRoots`, and the token in `FBMCP_API_TOKEN` (`"token": "${env:FBMCP_API_TOKEN}"`).
6. Check it: `fbmcp validate -c /usr/local/var/fbmcp/fbmcp.json`.

The audit and run folders are created readable by their owner only. Run fbmcp-w as a dedicated user that can read the input folders and write its own folder.

## Run as a service (macOS, launchd)

`fbmcp serve` runs until it is stopped; launchd starts it at boot and restarts it if it exits. Save as `/Library/LaunchDaemons/com.example.fbmcp.plist` (change the paths and the user), then `sudo launchctl bootstrap system /Library/LaunchDaemons/com.example.fbmcp.plist`.

```xml
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key><string>com.example.fbmcp</string>
  <key>ProgramArguments</key>
  <array>
    <string>/usr/local/opt/fbmcp-w/fbmcp</string>
    <string>serve</string>
    <string>--config</string>
    <string>/usr/local/var/fbmcp/fbmcp.json</string>
  </array>
  <key>UserName</key><string>_fbmcp</string>
  <key>WorkingDirectory</key><string>/usr/local/var/fbmcp</string>
  <key>EnvironmentVariables</key>
  <dict>
    <!-- Better: load these from a file only that user can read, through a wrapper script. -->
    <key>FBMCP_AUDIT_KEY</key><string>REPLACE_ME</string>
    <key>FBMCP_API_TOKEN</key><string>REPLACE_ME</string>
  </dict>
  <key>RunAtLoad</key><true/>
  <key>KeepAlive</key><true/>
  <key>StandardErrorPath</key><string>/usr/local/var/log/fbmcp.log</string>
</dict>
</plist>
```

`fbmcp serve` also starts a cycle every `cycle.intervalSec` when `cycle.inputDir` is set: every workflow runs on the ready archives in that folder, then they are copied or moved to `backup.dir`. Without the remote API (`remote.enabled: false`), `serve` runs only these cycles. A one-off cycle is `fbmcp cycle` (the input folder) or `fbmcp cycle -a <archive> ...`.

On stop (SIGTERM, Ctrl+C) `fbmcp serve` cancels running work, reports it to the API, sends the remaining audit entries and exits.

## Windows x64

`scripts/build-native.ps1` and `scripts/package.ps1` build a `win-x64` package. They are not verified yet: fbme and fbmp have not compiled their Windows code. A Windows service needs a service host around `fbmcp serve` (for example .NET's Windows Services hosting); that is not built yet.
