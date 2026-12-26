# Binary Segment Shipping and Run Reporting

When a workflow has an `http` reporter whose URL path ends in `/ingest/rows`, `fbmcp-w` automatically routes those rows through its binary columnar segment pipeline (`src/Fbmcp.Pipeline/Segments/`) instead of sending NDJSON through `fbmdr`.

## Routing (`SegmentRoute`)

- `SegmentRoute.Split()` inspects `report.reporters`. Any `http` reporter targeting `.../ingest/rows` is removed from the `fbmdr` config and rewritten to `.../ingest/segments` with its expanded Bearer token. All other reporters (files, SQLite, DuckDB, custom HTTP endpoints) stay on `fbmdr`.
- Setting `FBMCP_SEGMENTS=0` disables segment routing and keeps all reporters on `fbmdr`.
- `SegmentRoute.Runs()` derives `.../ingest/runs` from the last `/ingest/rows` reporter (if it has a Bearer token) so `WorkflowRunner.Publish()` posts finished run metadata and stats to `fbmcp-c` (`RunReport.Send()`). A run-report failure is recorded in the `run.reported` event without failing the run.

## Columnar Encoding (`SegmentEncoder`, `FC2`)

`SegmentEncoder` batches up to `MaxRows = 1000` rows belonging to the same `FileSource` and UTC day into one segment:
- **Time section**: Presence bitset plus zigzag delta-encoded nanosecond timestamps.
- **Meta section**: Zigzag delta-encoded line numbers plus record flags.
- **Raw section**: Varint lengths plus raw record bytes.
- **Attribute columns**: Each reported/derived/category attribute is encoded as one of:
  - `ColStandard (0)`: Tagged per-row values (`TagNull=0`, `TagString=2`, `TagJson=3`).
  - `ColDictString (1)`: Dictionary-encoded strings (up to `MaxDictEntries = 512`).
  - `ColFloat64 (2)` / `ColFloat64WithText (3)`: Typed `float64` column with numeric zone maps (`min`, `max`).
- **Segment metadata**: Terminal, archive, inner archive, file path, row count, timed count, `[tsMin, tsMax]`, per-attribute skip-index value sets (up to `MaxValueSet = 32` distinct values), per-minute row counts, and per-minute numeric rollups (`count`, `min`, `max`, `sum`, `first`, `last`).

## Wire Envelope and Shipping (`SegmentSender`, `FBS1`)

1. Each `EncodedSegment` is formatted into `FC2\0` per-column sections and compressed on the thread pool with `libzstd` at compression level `1` (`Zstd.Compress`).
2. `SegmentSender` batches up to `SegmentsPerRequest = 16` segments per HTTP request, or flushes early after `FlushAfter = 250 ms` so low-volume workflows appear promptly.
3. Each HTTP body uses content type `application/vnd.fbmcp.segments` and the `FBS1` binary envelope:
   - 4-byte magic `"FBS1"`
   - 4-byte little-endian JSON header length + JSON header (`request`, `run_id`, `instance`, `cycle_id`, `backup_dir`, `workflow`, `revision`, `config_hash`, and optional `rule`)
   - 4-byte segment count + concatenated segment frames
   - 4-byte trailing `CRC32C` checksum over the entire preceding payload.
4. **Concurrency & back-pressure**:
   - Process-wide in-flight HTTP requests are bounded by `FBMCP_SEGMENT_WINDOW` (default `16`, max `256`).
   - Each run holds at most 4 queued requests (`_queued` semaphore) before applying back-pressure to the pipeline.
5. **Retries & deduplication**:
   - Retries network errors, timeouts, HTTP 408, 429, and 5xx up to `MaxAttempts = 8` times with exponential backoff (100 ms to 5,000 ms).
   - Every request carries a monotonically increasing `request` number per run so `fbmcp-c` deduplicates retried deliveries.
   - Non-retryable 4xx responses or exhausted retries raise `SegmentReportException` and stop the run.
