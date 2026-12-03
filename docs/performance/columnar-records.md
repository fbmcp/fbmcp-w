# Reading records as columns, writing them in parallel

## No call per row

fbmp returns records as columnar batches in native memory: arrays of times, flags, offsets, line numbers, raw-text spans and attribute spans. `FbmpBatchView` (`src/Fbmcp.Native/Fbmp/FbmpResults.cs:216`) exposes them as `ReadOnlySpan<byte>` views. Reading a record or an attribute is a memory read, not a P/Invoke call (`NdjsonRecordWriter.cs:111`). The views are valid only while the results live, so the writer keeps them alive (`GC.KeepAlive`) until it is done.

## Parallel NDJSON waves

`NdjsonRecordWriter.Write` (`src/Fbmcp.Pipeline/NdjsonRecordWriter.cs:113-230`):

- Fewer than 256 records: written on one thread; parallel work would cost more than it saves.
- Otherwise the records are cut into chunks of 1,024. A "wave" of one chunk per core is encoded in parallel, each into its own buffer. The buffers are then copied to the pipe in record order, in slices of 64 KiB. Output order is exact, and fbmdr is fed continuously.
- Summary counts are made inside the same wave, one accumulator per chunk, merged in order.

## Fewer allocations

- Per-worker state (two `Utf8JsonWriter`s, an attribute buffer, an attribute list) is pooled and reused across files.
- Attribute keys are decoded once: each worker caches up to 64 keys of up to 64 bytes.
- The date string is reused while records stay on the same day.
- The run's columns (`instance`, `workflow`, `run_id`, …) are rendered to JSON once per run and copied raw into every record (`RowContext.ToJson`).
- JSON is written with validation off and relaxed escaping.
- Wave buffers that grew above 8 MiB are replaced, so one huge file does not pin memory for the rest of the run.
- Attributes are sorted with an insertion sort for up to 32 keys. The same sorted list feeds the summary, which then finds a group's attribute by binary search (`Summary.cs:159`).

## Summary accumulators

Each `LocalAccumulator` remembers the last group it touched. Consecutive records of the same group, the common case, skip the dictionary lookup (`Summary.cs:188-224`).

Related: [bridge.md](../features/bridge.md), [segment-encoding.md](segment-encoding.md).
