# Reading in place, in batches

With the `auto` and `locations` strategies, fbme does not decode anything. It reports where each file's bytes lie in the archive. fbmp then reads those bytes itself.

## Zero copy where safe

- Stored data without a CRC check is parsed straight from the archive's byte ranges: no copy and no decoder in between.
- Stored data with a CRC goes through fbmp's stored codec: one copy, so the CRC can be checked. CRC checks are on by default; turning them off with `skipCrcCheck` gives zero copy for ZIP stored files.
- Deflate data in one range is decoded by fbmp, not fbme, so the bytes cross only one library.

## Batches

Files go to fbmp in batches through one native call. A batch is flushed when:

- it holds 64 files, or
- it reaches 64 MiB of uncompressed data, or
- the next file belongs to another archive.

One call per batch lets fbmp parse many small files in parallel and reuse its file mappings, instead of paying a native call and a thread hand-off per file. The 64-file and 64 MiB limits bound memory, because fbmp returns all records of a batch at once.

Each record batch is mapped back to its file by its input index, so every file still gets its own result and status.

Related: [extraction.md](../features/extraction.md), [streaming-and-back-pressure.md](streaming-and-back-pressure.md).
