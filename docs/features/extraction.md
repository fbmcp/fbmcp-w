# Extraction: from archive to parsed file

fbme finds the files inside an archive and fbmp parses them. `extract.strategy` decides how the bytes travel between the two.

## Strategies

| Strategy | fbme | fbmp | Use it when |
|---|---|---|---|
| `auto` (default) | Reports where each file's bytes lie, then decodes the files fbmp cannot read in place. | Reads in place where possible, else from a stream. | Almost always. |
| `locations` | Reports locations only. | Reads in place only; a file that needs fbme's decoder fails. | Decoding in fbme is not allowed. |
| `callback` | Decodes every file and hands the bytes over in chunks. | One stream per file, fed chunk by chunk. | Archive formats or methods fbmp cannot read in place. |
| `folder` | Writes the files to the run folder. | Parses each written file. The folder is deleted when the run ends. | Debugging, or a parser that needs a real file. |

## Plain files and workbooks

`extract.kind` has two kinds that fbme never sees:

| Kind | Input | What fbmcp-w does | Route |
|---|---|---|---|
| `file` | Any file, such as a CSV or a log. | fbmp parses the file from disk as it is. | `file` |
| `xlsx` | An Excel workbook (`.xlsx`). | Writes each worksheet as CSV and streams it to fbmp in pieces. | `stream` |

The input stands in for the archive: a file result's `archive` is the input's path. Its `path` is the file name for `file` and the sheet name for `xlsx`, so one workbook gives one file result per sheet. `extract.sheets` picks sheets by name with globs (`*` and `?`, case ignored); empty reads every worksheet. Chart sheets are left out.

A worksheet becomes CSV as follows:

- Each cell gives its value: the text of a string, the cached value of a formula, `TRUE` or `FALSE`, or an error's text such as `#N/A`.
- A number with a date or time format becomes ISO 8601 text. Both the 1900 and the 1904 date systems are read.
- Blank rows are left out. `extract.skipRows` then skips a title block, and the first row left is the header. Shorter rows are padded to its width. Empty cells between filled ones stay empty fields.
- The CSV uses commas, double quotes and `\n`. fbmcp-w sets the csv parser's `delimiter`, `quote`, `header` and `quoted_newlines` itself, so the config may not set them.

Neither kind needs an fbme license. Both need `parse.parser` to fit the data: `xlsx` needs `csv`. `match.globs` and `match.extensions` are allowed: in a cycle they pick which files of the input folder the workflow reads. Settings that only make sense for archives are refused.

Exports in a Windows or ISO code page are read with `parse.options.encoding` (`windows1250` to `windows1258`, `iso88591`, `iso88592`, `iso88597`, `iso885915`); `auto` also follows an XML declaration. XML exports use the `xml` parser.

Written dates, such as `15/09/2025 08:56`, are read by fbmp. Set `parse.settings.date_order` (`dmy`, `mdy` or `ymd`) when day and month could be swapped, and `time_zone` (an IANA name such as `Europe/Lisbon`, or an offset) for times written without one.

### Days between two dates

`derive` with `dateDiffDays` counts the days from one date field to another, such as nights or lead time:

```jsonc
"parse": { "parser": "csv", "settings": {
  "columns": "ts=Arrival,arrival_date=Arrival,departure_date=Departure",
  "date_order": "dmy" } },
"derive": [ { "name": "nights", "dateDiffDays": { "from": "arrival_date", "to": "departure_date" } } ]
```

- **The dates are read like the row's time.** `date_order` decides. Without it, a `time_format` layout such as `%d/%m/%Y` does. Without either, `02/11/2026` is refused, because it could be February or November.
- **The time column needs a second name.** `ts=Arrival` alone makes it the row's time and not a field. In `jsonl`, `logfmt` and `xml` the time key is never a field, so `dateDiffDays` cannot use it.
- **The day is the one written.** `time_zone` does not move it.
- **A date that cannot be used gives no number, and the run says so** in its warnings: either no row has the field, or some of its values cannot be read as a date.

## Routes

Every file result names its `route`:

| fbme says | Route | What happens |
|---|---|---|
| Stored, has a CRC, one byte range | `compressed` (stored codec) | fbmp loads the range and checks the CRC. |
| Stored, CRC check skipped, no CRC (CAB), or several ranges | `ranges` | fbmp reads the ranges in place, zero copy, unchecked. |
| Deflate, one range | `compressed` (deflate codec) | fbmp decodes it and checks the CRC. |
| Anything else (MSZIP, LZX, Deflate64, a file in a nested archive) | `stream` with `auto` | fbme decodes it in a callback pass. |
| Written to disk | `file` | `folder` strategy and `extract.kind: file`. |

CRC checks are on by default. `extract.callback.skipCrcCheck: true` turns them off and lets stored files take the zero-copy route.

## Statuses and errors

fbmp can report a bad input, such as a CRC mismatch, in the input's own status while the overall status stays `Ok`. A file is good only when fbme, the overall fbmp status and the input's fbmp status all say so.

fbme's `LimitExceeded` status carries a detail code. The result turns it into words, for example: "the file is too big to deliver whole; set extract.callback.chunked or raise extract.context.memoryBudgetMb".

## File hashes

- `folder`: every written file gets a SHA-256.
- `file` and `xlsx`: with `audit.hashFiles: true`, the file, or the CSV written for each sheet.
- `callback`, `locations` and `auto`: files get a SHA-256 only with `audit.hashFiles: true`. In-place files are then read a second time. Without it, fbme's CRC32 and the archive's SHA-256 identify the content.

Extracted files are never kept. Only their hashes and results are.

Related: [data-flow.md](../data-flow.md), [in-place-batching.md](../performance/in-place-batching.md), [streaming-and-back-pressure.md](../performance/streaming-and-back-pressure.md).
