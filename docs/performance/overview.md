# Performance overview

fbmcp-w is glue between three fast native libraries. Its job is to keep every core busy, keep memory bounded, and not touch a byte twice without a reason.

| Tactic | Effect |
|---|---|
| One fbme and fbmp context per process, sized from one CPU budget | Concurrent runs share threads instead of oversubscribing the machine. |
| Read stored and deflate files in place, 64 files per native call | No decode in fbme, zero copy where safe, few native calls. |
| Stages overlap through bounded queues | Decoding, parsing and reporting run at once; memory stays bounded. |
| Columnar record views, parallel NDJSON | No native call per row; JSON encoding uses all cores in exact order. |
| Binary, compressed segments for fbmcp-c | Small requests that fbmcp-c indexes without decompressing. |
| Hashes and reads done once, or only on request | Less I/O in cycles; no per-byte hashing by default. |

## Where memory goes

- Matched records of one fbmp call: at most 64 files or 64 MiB of input in place, one file in callback mode. This is the largest single item, because fbmp returns all records of a call at once.
- NDJSON to fbmdr: about 17 MiB per run, plus one wave buffer per core.
- Segments: at most 4 queued requests per run and 16 in flight per process, each of at most 16 × 1,000 rows.
- Summary groups: one entry per distinct group.

To measure a workflow on real archives, run it with `fbmcp run --json`: the result's report section holds elapsed time, rows written, bytes read and fbmdr's peak memory, and each file result holds its bytes and record counts.

Related: [architecture.md](../architecture.md).
