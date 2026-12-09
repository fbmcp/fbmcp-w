# Terminals

A terminal is the device an archive came from. Every row carries it, and summaries group by it by default. One run may hold archives from many terminals, so the terminal is found per archive (`src/Fbmcp.Pipeline/TerminalResolver.cs`), before extraction starts.

## Sources

| `terminal.source` | The terminal is |
|---|---|
| `none` (default) | Empty. |
| `machineName` | The name of the machine fbmcp-w runs on. |
| `archiveName` | A regex match on the archive's file name. For `extract.kind` `file` and `xlsx`, the input's file name. |
| `archiveFile` | A regex match on the text of a file inside the archive, or inside a sibling archive. Archives only. |

The terminal is the regex group named `terminal`, or else group 1. Each regex has a 2-second time limit.

## Examples

From the archive name: `ArchMan_0890_250105030357_ALWAYS ON LOGS.cab` gives `0890`.

```jsonc
"terminal": { "source": "archiveName", "pattern": "^ArchMan_(?<terminal>\\d+)_" }
```

From a file in a sibling archive. For `ArchMan_0890_250105_LOGS.cab`, fbmcp-w opens `ArchMan_0890_250105_CONFIG FOLDER.cab` in the same folder and reads `Config/terminal.ini`:

```jsonc
"terminal": {
  "source": "archiveFile",
  "file": "Config/terminal.ini",                 // with '/': a path; without: the name anywhere
  "pattern": "TerminalId=(?<terminal>\\w+)",
  "archive": { "match": "^(?<set>ArchMan_\\d+_\\d+)_", "name": "{set}_CONFIG FOLDER.cab" },
  "kind": null,                                  // the holding archive's kind; null = extract.kind
  "encoding": "auto",                            // auto | utf8 | utf16le | utf16be | latin1
  "maxFileKb": 1024
}
```

The file is read with its own small fbme callback request. `auto` encoding looks for a byte order mark, then for UTF-16 without one (many zero bytes in odd or even positions), then falls back to UTF-8. A holding archive is read once per run, however many archives point to it. It must be under `runtime.allowedInputRoots` too.

## When no terminal is found

`terminal.onMissing.action` decides:

| Action | Result |
|---|---|
| `fail` (default) | The archive is left out of the run. Its status is `TerminalNotFound` and the run is partial. If no archive has a terminal, the run fails. |
| `empty` | The terminal is empty. |
| `value` | The terminal is `onMissing.value`. |

Every archive's terminal, its source, the holding archive and file, and any error are in the run result and in a `terminal.resolved` event.

Related: [summaries.md](summaries.md), [bridge.md](bridge.md).
