# Work that is skipped or done once

## Archive hashes once per file version

Every run hashes its archives with SHA-256. In a cycle, every workflow reads the same archives. fbmcp-w remembers each hash by path, size and last write time, so a cycle hashes an archive once, and a changed file is hashed again. The memo holds at most 4,096 entries.

## File hashes only on request

Hashing every decoded byte in callback mode is expensive. File SHA-256s are computed only with `audit.hashFiles: true`. Without it, a file is identified by fbme's CRC32, its path and the archive's SHA-256. The `folder` strategy still hashes each written file.

## Holding archives read once

For `terminal.source: archiveFile`, each holding archive is read once per run, however many log archives point to it. The read is a small fbme callback request that stops as soon as the file is complete or exceeds `terminal.maxFileKb`.

## Early stop

When fbmp stops reading a file early, for example at `parse.options.maxRecords` or past a time range on sorted input, its answer goes back to fbme, which skips the rest of the file, the archive or the request.

## fbmdr chunk size

fbmcp-w sets fbmdr's `runtime.chunk_kb` to 2048 when the workflow does not.

## Fast start

Release packages are NativeAOT binaries with invariant globalization, and every JSON type uses source-generated serializers. There is no JIT warm-up and no reflection-based serialization.

Related: [overview.md](overview.md).
