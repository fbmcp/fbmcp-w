# Extraction strategies: from archive to parsed file

fbme finds the files inside an archive. fbmp parses them. `extract.strategy` decides how the bytes travel between the two (`src/Fbmcp.Pipeline/Extraction.cs`).

## The strategies

| Strategy | What fbme does | How fbmp reads | Use it when |
|---|---|---|---|
| `auto` (default) | Locations first: says where each file's bytes are. Then one callback request for the files fbmp cannot read in place. | In place where possible, else from a stream. | Almost always. |
| `locations` | Locations only. | In place only. A file that needs fbme's decoder fails. | You want to forbid decoding in fbme. |
| `callback` | Decodes every file and hands the bytes over in chunks. | One fbmp stream per file, fed chunk by chunk. | Archive formats or methods fbmp cannot read in place. |
| `folder` | Writes the files to `work/runs/<runId>/extracted/`. | Parses each written file. The folder is deleted when the run ends. | Debugging, or a parser that needs a real file. |

## Plain files and workbooks

Not every input is an archive. `extract.kind` has two kinds that fbme never sees (`Extraction.cs`, `PlainFiles` and `Workbooks`):

| Kind | Input | What fbmcp-w does | Route |
|---|---|---|---|
| `file` | Any file, for example a CSV or a log. | fbmp parses the file from disk as it is. | `file` |
| `xlsx` | An Excel workbook (`.xlsx`). | Writes each worksheet as CSV and streams it to fbmp, in pieces of about 1 MB (`XlsxWorkbook.cs`). | `stream` |

The input stands in for the archive: a file result's `archive` is the input's path. Its `path` is the file name for `file`, and the sheet name for `xlsx`. So one workbook gives one file result per sheet. `extract.sheets` picks sheets by name with globs (`*` and `?`, case ignored); empty reads every worksheet. Chart sheets have no cells and are left out.

How a worksheet becomes CSV:

- Each cell gives its value: the text of a string, the cached value of a formula, `TRUE` or `FALSE`, or an error's text such as `#N/A`.
- A number with a date or time format becomes ISO 8601 text: `2025-09-15`, `2025-09-15T09:15:00` or `09:15:00`. Both the 1900 and the 1904 date systems are read.
- Blank rows are left out. The first row left is the header, and shorter rows are padded to its width. Empty cells between filled ones stay empty fields.
- The CSV uses commas, double quotes and `\n`. fbmcp-w sets the csv parser's `delimiter`, `quote`, `header` and `quoted_newlines` itself, so the config may not set them.

Neither kind needs an fbme license. Both need `parse.parser` to fit the data: `xlsx` needs `csv`. The validator also refuses the settings that only make sense for archives: `format`, `innerFormat`, `folder`, `match.pathGlobs`, `match.recursive`, `nested`, a `strategy` other than `auto`, and the terminal source `archiveFile` (`ConfigValidator.ValidateInputKind`). `match.globs` and `match.extensions` are allowed: in a cycle they pick which files of the input folder the workflow reads, for example `"match": { "globs": ["grades*.csv"] }` ([cycles-and-backups.md](cycles-and-backups.md)).

Written dates, such as `15/09/2025 08:56`, are read by fbmp. Set `parse.settings.date_order` (`dmy`, `mdy` or `ymd`) when day and month could be swapped, and `time_zone` (an IANA name such as `Europe/Lisbon`, or an offset) for times written without one.

## Routes

Every file result names its `route` (`Pipeline/RunModel.cs:55`). `Extraction.InPlaceRoute` picks it from fbme's location record (`Extraction.cs:74-80`):

| fbme says | Route | What happens |
|---|---|---|
| Stored, has a CRC, one byte range | `compressed` (stored codec) | fbmp loads the range and checks the CRC. |
| Stored, and the CRC check is skipped, or there is no CRC (CAB), or the bytes lie in several ranges | `ranges` | fbmp reads the ranges in place, zero copy, unchecked. |
| Deflate, one range | `compressed` (deflate codec) | fbmp decodes it and checks the CRC. |
| Anything else (MSZIP, LZX, Deflate64, a file inside a nested archive) | `stream` (with `auto`) | fbme decodes it in a second, callback request. |
| Written to disk | `file` | `folder` strategy, and `extract.kind: file`. |

CRC checks are on by default. `extract.callback.skipCrcCheck: true` turns them off and lets stored files take the zero-copy route.

## Two statuses per file

fbmp can report a bad input, for example a CRC mismatch, only in the input's own status while the overall status stays `Ok`. The bridge reads both (`Extraction.cs:364`). A file is good only when fbme, the overall fbmp status and the input's fbmp status all say so.

## Errors are explained

fbme's `LimitExceeded` status carries a detail code. The result turns it into words, for example detail 2: "the file is too big to deliver whole; set extract.callback.chunked or raise extract.context.memoryBudgetMb" (`Extraction.cs:409-424`).

## File hashes

- `folder`: every written file gets a SHA-256.
- `extract.kind` `file` and `xlsx`: with `audit.hashFiles: true`, the file, or the CSV written for each sheet.
- `callback` and `locations`/`auto`: files get a SHA-256 only with `audit.hashFiles: true`. In-place files are then read a second time (`Extraction.HashInPlace`). Without it, the result keeps fbme's CRC32 and the archive's SHA-256, which together still identify the content.

Extracted files are never kept. Only their hashes and results are.

Related: [data-flow.md](../data-flow.md), [in-place-batching.md](../performance/in-place-batching.md), [streaming-and-back-pressure.md](../performance/streaming-and-back-pressure.md).
