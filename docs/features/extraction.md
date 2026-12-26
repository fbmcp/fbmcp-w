# Extraction and File Ingestion

`Extraction` (`src/Fbmcp.Pipeline/Extraction.cs`) reads archives, plain files, and Excel workbooks and delivers records to `fbmp` and `ReportSink`.

## Input Kinds (`extract.kind`)

| Kind | Reader | Behavior |
| --- | --- | --- |
| `zip`, `cab` | `fbme` | Single-level ZIP or CAB archive. |
| `zipWithCab`, `cabWithZip`, `cabWithCab` | `fbme` | Nested archives; controlled by `extract.nested` (`innerDetect`: `extension` or `magic`, `innerFolder`, `innerZipMode`: `stream` or `materialize`). |
| `file` | `fbmp` directly | Each input path is parsed directly without `fbme`. When `extract.skipRows > 0`, streams the file and skips the first `skipRows` newline-terminated lines before feeding `FbmpSession.OpenStream()`. |
| `xlsx` | `XlsxWorkbook` + `fbmp` | Opens each `.xlsx` workbook, selects sheets matching `extract.sheets` globs (empty selects all sheets), converts each sheet to CSV (respecting `parse.decimal` and `extract.skipRows`), and streams it into `FbmpSession.OpenStream()`. Each sheet is reported as one file named after the sheet. |

Custom archive format names can also be passed via `extract.format` and `extract.innerFormat`.

## Archive Extraction Strategies (`extract.strategy`)

For archive kinds (`zip`, `cab`, and nested kinds), `extract.strategy` controls how bytes reach `fbmp`:

- **`auto` (default)**: Runs `fbme` in `Locations` mode first. Files whose location can be read directly by `fbmp` are parsed in place in bounded batches (up to 64 files or 64 MiB per batch, flushed at archive boundaries). Any remaining files (such as nested or non-deflate entries) fall back to `Callback` mode automatically.
- **`locations`**: In-place reading only. Files that cannot be read in place fail with an error rather than falling back to callback.
  - Stored files with a non-zero CRC32 use `FileRoute.Compressed` (stored codec with CRC verification) unless `extract.callback.skipCrcCheck` is `true`, in which case they use zero-copy `FileRoute.Ranges`.
  - Deflate files with a single extent use `FileRoute.Compressed` (`FbmpCodec.Deflate`).
- **`callback`**: Streams decoded chunks from `fbme` into `FbmpSession.OpenStream()`. Completed `FbmpResults` are passed through a bounded single-reader `CallbackReportQueue` (capacity 1) so `fbme`+`fbmp` can decode and parse the next file while `ReportSink` encodes and writes the current one.
- **`folder`**: Extracts matching files into `<runDir>/extracted/` (using `folderOutput.layout`, `overwrite`, `skipTimestamps`, `skipAttributes`, `durable`), hashes each file, parses it via `FbmpSession.ParseFile()`, and deletes `<runDir>/extracted/` in a `finally` block.

## Matching, Budgets, and Error Reporting

- `extract.folder` scopes extraction to a subfolder inside the archive.
- `extract.match` filters entries by `extensions`, `globs` (file name), `pathGlobs` (path below folder), `recursive`, and `caseSensitive`.
- `extract.context` configures `threads`, `maxOpenArchives`, `maxActiveArchives`, `maxInnerArchives`, `memoryBudgetMb`, `memoryBudgetPercent` (default 75%), `maxMemoryBudgetMb` (default 16 GB), and `maxCpuPercent`.
- `extract.callback` configures `serial`, `chunked` (default `true`), `chunkSizeKb` (default 1024 KB), and `skipCrcCheck`.
- `extract.ioMode` selects `auto`, `read`, or `map`.
- `extract.hints` passes optional `archiveCount`, `totalBytes`, and `expectedEntries` planning hints to `fbme`.
- When `workflow.audit.hashFiles` is `true`, `Extraction` computes SHA-256 of each file (reading in-place extents a second time, or hashing streamed chunks incrementally).

## Input Guardrails (`InputGuard` and `InputFiles`)

- `InputGuard.Check()` verifies that every input path exists, is a regular file, and resolves (following symlinks via `RealPaths`) under `runtime.allowedInputRoots` when configured.
- `InputFiles.Classify()` inspects magic bytes and extensions to route files in cycles to the matching workflow (`zip`, `cab`, `xlsx`, or `file`) and skips executable binaries and temporary/lock leftovers (`~$` lock files, hidden files, `.partial`, `.tmp`).
