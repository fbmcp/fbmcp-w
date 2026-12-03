# Extraction strategies: from archive to parsed file

fbme finds the files inside an archive. fbmp parses them. `extract.strategy` decides how the bytes travel between the two (`src/Fbmcp.Pipeline/Extraction.cs`).

## The strategies

| Strategy | What fbme does | How fbmp reads | Use it when |
|---|---|---|---|
| `auto` (default) | Locations first: says where each file's bytes are. Then one callback request for the files fbmp cannot read in place. | In place where possible, else from a stream. | Almost always. |
| `locations` | Locations only. | In place only. A file that needs fbme's decoder fails. | You want to forbid decoding in fbme. |
| `callback` | Decodes every file and hands the bytes over in chunks. | One fbmp stream per file, fed chunk by chunk. | Archive formats or methods fbmp cannot read in place. |
| `folder` | Writes the files to `work/runs/<runId>/extracted/`. | Parses each written file. The folder is deleted when the run ends. | Debugging, or a parser that needs a real file. |

## Routes

Every file result names its `route` (`Pipeline/RunModel.cs:55`). `Extraction.InPlaceRoute` picks it from fbme's location record (`Extraction.cs:74-80`):

| fbme says | Route | What happens |
|---|---|---|
| Stored, has a CRC, one byte range | `compressed` (stored codec) | fbmp loads the range and checks the CRC. |
| Stored, and the CRC check is skipped, or there is no CRC (CAB), or the bytes lie in several ranges | `ranges` | fbmp reads the ranges in place, zero copy, unchecked. |
| Deflate, one range | `compressed` (deflate codec) | fbmp decodes it and checks the CRC. |
| Anything else (MSZIP, LZX, Deflate64, a file inside a nested archive) | `stream` (with `auto`) | fbme decodes it in a second, callback request. |
| Written to disk | `file` | `folder` strategy only. |

CRC checks are on by default. `extract.callback.skipCrcCheck: true` turns them off and lets stored files take the zero-copy route.

## Two statuses per file

fbmp can report a bad input, for example a CRC mismatch, only in the input's own status while the overall status stays `Ok`. The bridge reads both (`Extraction.cs:364`). A file is good only when fbme, the overall fbmp status and the input's fbmp status all say so.

## Errors are explained

fbme's `LimitExceeded` status carries a detail code. The result turns it into words, for example detail 2: "the file is too big to deliver whole; set extract.callback.chunked or raise extract.context.memoryBudgetMb" (`Extraction.cs:409-424`).

## File hashes

- `folder`: every written file gets a SHA-256.
- `callback` and `locations`/`auto`: files get a SHA-256 only with `audit.hashFiles: true`. In-place files are then read a second time (`Extraction.HashInPlace`). Without it, the result keeps fbme's CRC32 and the archive's SHA-256, which together still identify the content.

Extracted files are never kept. Only their hashes and results are.

Related: [data-flow.md](../data-flow.md), [in-place-batching.md](../performance/in-place-batching.md), [streaming-and-back-pressure.md](../performance/streaming-and-back-pressure.md).
