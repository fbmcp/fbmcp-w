# Reading records as columns, writing them in parallel

## No call per row

fbmp returns records as columnar batches in native memory: arrays of times, flags, offsets, line numbers, raw-text spans and attribute spans. fbmcp-w exposes them as `RecordBatchView`s ([record-batches.md](../features/record-batches.md)), so reading a record or an attribute is a memory read, not a native call. The views are valid only while the batch lives, so the writer keeps the batch alive until it is done.

## Parallel NDJSON waves

- Fewer than 256 records are written on one thread; parallel work would cost more than it saves.
- Otherwise the records are cut into chunks of 1,024. A wave of one chunk per core is encoded in parallel, each into its own buffer. The buffers are then copied to the pipe in record order, in slices of 64 KiB. Output order is exact, and fbmdr is fed continuously.
- Summary counts are made inside the same wave, one accumulator per chunk, merged in order.

## Fewer allocations

- Per-worker state, such as JSON writers and attribute buffers, is pooled and reused across files.
- Attribute keys are decoded once and cached.
- Attribute values and the raw text are written to the JSON straight from the batch's UTF-8 bytes. A value becomes a string only when a summary, a category or a repeated key (`last` or `array`) needs one. Text that is not valid UTF-8 goes through a string, so it gets replacement characters as before.
- The time (`HH:mm:ss.fff`) is written digit by digit. The date string is reused while records stay on the same day.
- The run's columns are rendered to JSON once per run and copied raw into every record.
- JSON is written with validation off and relaxed escaping.
- Wave buffers that grow above 8 MiB are replaced, so one huge file does not pin memory for the rest of the run.
- Attributes are sorted with an insertion sort for up to 32 keys. The same sorted list feeds the summary, which finds a group's attribute by binary search.

`tests/Fbmcp.Pipeline.Tests/NdjsonBytesTests.cs` compares the lines byte for byte with saved files, for awkward text (invalid UTF-8, emoji, control characters, `<>&`), times before 1970 and repeated keys, on one thread and in parallel.

Writing values, raw text and times from bytes, measured on 2026-12-21 (10,000,000 rows, Apple M4, NativeAOT, null reporter, median of 3 interleaved runs):

| Workflow | Before | After |
|---|---|---|
| DuckDB | 4.75 s | 3.86 s |
| JSONL file | 5.00 s | 4.02 s |
| SQLite (its read is the limit) | 4.94 s | 4.68 s |
| DuckDB, summary on two attributes and two categories | 5.44 s | 4.52 s |
| JSONL file, the same summary and categories | 5.70 s | 4.85 s |

A profile before the change (macOS `sample`, grouped roughly by function name) put most of the busy time in writing the lines: the JSON writer and its escaping, copies, attribute handling, and converting bytes to strings and back. fbmdr took about a sixth. No thread was busy all the time: the writer threads waited for each other part of the time.

Each summary accumulator remembers the last group it touched. Consecutive records of the same group, the common case, skip the dictionary lookup.

Related: [bridge.md](../features/bridge.md), [segment-encoding.md](segment-encoding.md).
