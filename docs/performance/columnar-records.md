# Reading records as columns, writing them in parallel

## No call per row

fbmp returns records as columnar batches in native memory: arrays of times, flags, offsets, line numbers, raw-text spans and attribute spans. fbmcp-w exposes them as memory views, so reading a record or an attribute is a memory read, not a native call. The views are valid only while the batch lives, so the writer keeps the batch alive until it is done.

## Parallel NDJSON waves

- Fewer than 256 records are written on one thread; parallel work would cost more than it saves.
- Otherwise the records are cut into chunks of 1,024. A wave of one chunk per core is encoded in parallel, each into its own buffer. The buffers are then copied to the pipe in record order, in slices of 64 KiB. Output order is exact, and fbmdr is fed continuously.
- Summary counts are made inside the same wave, one accumulator per chunk, merged in order.

## Fewer allocations

- Per-worker state, such as JSON writers and attribute buffers, is pooled and reused across files.
- Attribute keys are decoded once and cached.
- The date string is reused while records stay on the same day.
- The run's columns are rendered to JSON once per run and copied raw into every record.
- JSON is written with validation off and relaxed escaping.
- Wave buffers that grow above 8 MiB are replaced, so one huge file does not pin memory for the rest of the run.
- Attributes are sorted with an insertion sort for up to 32 keys. The same sorted list feeds the summary, which finds a group's attribute by binary search.

Each summary accumulator remembers the last group it touched. Consecutive records of the same group, the common case, skip the dictionary lookup.

Related: [bridge.md](../features/bridge.md), [segment-encoding.md](segment-encoding.md).
