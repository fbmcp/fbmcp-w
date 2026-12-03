# Reading in place, in batches

With the `auto` and `locations` strategies, fbme does not decode anything. It only reports where each file's bytes lie in the archive. fbmp then reads those bytes itself (`src/Fbmcp.Pipeline/Extraction.cs:82-223`).

## Zero copy where safe

- Stored data without a CRC check is parsed straight from the archive's byte ranges (`ranges` route): no copy and no decoder in between.
- Stored data with a CRC goes through fbmp's stored codec (`compressed` route): one copy, so the CRC can be checked. CRC checks are kept on by default; turning them off (`skipCrcCheck`) is the only way to get zero copy for ZIP stored files.
- Deflate data in one range is decoded by fbmp, not fbme, so the bytes cross only one library.

## Batches

Files go to fbmp in batches through one native call, `fbmp_session_parse_inputs` (`FbmpSession.ParseInputs`). A batch is flushed when:

- it holds 64 files, or
- it reaches 64 MiB of uncompressed data, or
- the next file belongs to another archive.

One call per batch lets fbmp parse many small files in parallel and reuse its file mappings, instead of paying a native call and a thread hand-off per file. The 64-file and 64 MiB limits bound memory, because fbmp returns all records of a batch at once.

Each record batch is mapped back to its file by its input index, so every file still gets its own result and status.

## Memory bound

fbmp's C API has no per-record callback: it returns all matched records of its inputs at once. So memory grows with the matched records of one batch (at most 64 files or 64 MiB of input), not with the whole run. In callback mode the bound is one file ([streaming-and-back-pressure.md](streaming-and-back-pressure.md)).

Related: [extraction.md](../features/extraction.md).
