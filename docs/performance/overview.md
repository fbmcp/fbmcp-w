# Performance overview

fbmcp-w is glue between three fast native libraries. Its job is not to become the bottleneck: keep every core busy, keep memory bounded, and never touch a byte twice without a reason.

| Tactic | Effect | Page |
|---|---|---|
| One fbme and fbmp context per process, sized from one CPU budget | Concurrent runs share threads instead of oversubscribing the machine. | [shared-native-contexts.md](shared-native-contexts.md) |
| Read stored and deflate files in place, 64 files per native call | No decode in fbme, zero copy where safe, few native calls. | [in-place-batching.md](in-place-batching.md) |
| Stages overlap through bounded queues | Decoding, parsing and reporting run at once; memory stays bounded. | [streaming-and-back-pressure.md](streaming-and-back-pressure.md) |
| Columnar record views, parallel NDJSON | No P/Invoke per row; JSON encoding uses all cores in exact order. | [columnar-records.md](columnar-records.md) |
| Binary, compressed segments for fbmcp-c | Small requests that fbmcp-c indexes without decompressing. | [segment-encoding.md](segment-encoding.md) |
| Hashes and reads done once, or only on request | Less I/O in cycles; no per-byte hashing by default. | [avoided-work.md](avoided-work.md) |

## Where memory goes

- Matched records of one fbmp call: at most 64 files or 64 MiB of input in place, one file in callback mode. fbmp's C API returns all records of a call at once, so this is the largest single item.
- NDJSON to fbmdr: about 17 MiB per run, plus one wave buffer per core.
- Segments: at most 4 queued requests per run and 16 in flight per process, each of at most 16 × 1,000 rows.
- Summary groups: one entry per distinct group.

## Benchmarks

This repository has no benchmark suite. The native libraries have their own (`fbmdr-bench` in fbmdr, and the `*_BUILD_BENCH` options that `build-native.sh` turns off). To measure fbmcp-w, run a workflow on real archives with `fbmcp run --json`: the result's `report` section holds `elapsedMs`, `rowsOut`, `bytesIn` and fbmdr's `peakMemory`, and each file result holds its bytes and record counts.

Related: [architecture.md](../architecture.md).
