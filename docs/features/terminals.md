# Terminal Resolution

`TerminalResolver` (`src/Fbmcp.Pipeline/TerminalResolver.cs`) determines the `terminal` identifier attached to every row extracted from an archive or file. Resolution runs before extraction begins; if a terminal cannot be resolved, `terminal.onMissing` decides whether the archive is skipped or assigned a fallback value.

## Sources (`terminal.source`)

| Source | Behavior |
| --- | --- |
| `none` (default) | Reports an empty terminal (`""`). |
| `machineName` | Reports `Environment.MachineName` (or the user-supplied `machineName` in sandbox runs). |
| `archiveName` | Applies `terminal.pattern` (regex with 2-second timeout) to the archive file name. |
| `archiveFile` | Extracts `terminal.file` from the archive (or a sibling holding archive) using `fbme` in serial callback mode, decodes it, and applies `terminal.pattern`. |

## Pattern Extraction (`terminal.pattern`)

- Uses `RegexOptions.CultureInvariant | RegexOptions.Multiline` with a 2-second match timeout.
- Reads the named capture group `(?<terminal>...)` if present, otherwise capture group `1`, and trims whitespace.
- An empty captured value is treated as a resolution error.

## Reading from an Archive File (`terminal.source: "archiveFile"`)

- `terminal.file`: If it contains `/`, matched as a path glob below the archive root; otherwise matched as a file name glob in any folder (case-insensitive, recursive).
- `terminal.archive` (optional): Locates a sibling holding archive in the same directory as the log archive:
  - `match`: Regex run on the log archive's file name.
  - `name`: Template with `{groupName}` placeholders filled from `match`'s named groups (for example `"{set}_CONFIG FOLDER.cab"`).
  - The holding archive is validated against `runtime.allowedInputRoots` and cached per run so multiple log archives referencing the same holding archive read it only once.
- `terminal.kind` (optional): Overrides `extract.kind` when opening the holding archive.
- `terminal.maxFileKb` (default `1024`): Files exceeding this size fail resolution.
- `terminal.encoding`:
  - `auto` (default): Checks UTF-8, UTF-16LE, and UTF-16BE BOMs. Without a BOM, inspects zero-byte distribution across odd/even byte positions (if >40% of one parity is zero and <10% of the other is zero, decodes as UTF-16LE or UTF-16BE); otherwise decodes as UTF-8.
  - Explicit options: `utf8`, `utf16le`, `utf16be`, `latin1`.

## Missing Terminal Handling (`terminal.onMissing`)

- `fail` (default): The archive is excluded from extraction and marked `TerminalNotFound`. If no archives remain in the run, the run fails.
- `empty`: The archive is processed with `terminal = ""` and a warning is added to the run result.
- `value`: The archive is processed with `terminal = terminal.onMissing.value` and a warning is added.
