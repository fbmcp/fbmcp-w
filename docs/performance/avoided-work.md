# Work that is skipped or done once

## Archive hashes once per file version

Every run hashes its archives with SHA-256. In a cycle, every workflow reads the same archives. `InputGuard.ArchiveSha256` remembers each hash by path, size and last write time, so a cycle hashes an archive once, and a changed file is hashed again (`src/Fbmcp.Pipeline/InputGuard.cs:58-70`). The memo is cleared when it holds more than 4,096 entries.

## File hashes only on request

Hashing every decoded byte in callback mode cost 6.7 µs per stored row, according to the code comment (`Extraction.cs:287`). File SHA-256s are therefore computed only with `audit.hashFiles: true`. Without it, a file is identified by fbme's CRC32, its path and the archive's SHA-256. The `folder` strategy still hashes each written file.

## Holding archives read once

For `terminal.source: archiveFile`, each holding archive is read once per run, however many log archives point to it (`TerminalResolver.cs:94-98`). The read is a small fbme callback request that stops as soon as the file is complete or exceeds `terminal.maxFileKb`.

## Early stop

When fbmp stops reading a file early (for example `parse.options.maxRecords`, or sorted input past a time range), its answer is passed back to fbme, which then skips the rest of the file, the archive or the request (`Extraction.cs:291-310`).

## fbmdr chunk size

fbmcp-w sets fbmdr's `runtime.chunk_kb` to 2048 when the workflow does not (`src/Fbmcp.Config/Native/NativeMapping.cs:260`).

## Fast start

Release packages are NativeAOT binaries with invariant globalization, and every JSON type uses source-generated serializers (`src/Fbmcp.Cli/Fbmcp.Cli.csproj`). There is no JIT warm-up and no reflection-based serialization.

Related: [overview.md](overview.md).
