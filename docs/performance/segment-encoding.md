# Compact segments for fbmcp-c

Rows for fbmcp-c travel as binary segments instead of one JSON object per row. A segment is built once, compressed once and indexed by fbmcp-c without decompressing it. See [segments.md](../features/segments.md).

## Encoding

- **Straight from fbmp's batches.** The encoder reads the columnar views and appends bytes. It makes no string per row and no JSON, except for attributes with repeated keys in `array` mode.
- **Deltas and varints.** Times and line numbers are stored as zig-zag LEB128 deltas from the previous row. Sorted logs give deltas of a few bytes.
- **Attributes as slices.** Most attribute values are part of the raw line. Such a value is stored as an offset and a length into the raw bytes, which are stored anyway.
- **Bitmaps.** Whether a row has a time is one bit.
- **Bounded segments.** A segment holds at most 1,000 rows of one file and one UTC day. Its buffers are reused after each segment.

## Work fbmcp-c does not have to do

The metadata travels uncompressed, so fbmcp-c can index without decompressing: the time range, each attribute's value set when it has at most 32 values, matched rows per minute, and per-minute count, min, max, sum, first and last of numeric attribute values.

## Compression and transport

- zstd level 1, chosen for speed, runs on the thread pool as soon as a segment is finished, while the run keeps encoding.
- 16 segments per request, or what arrived within 250 ms.
- A process-wide window of 16 requests in flight and one shared HTTP client with pooled connections.
- CRC32C over the body uses the CPU's CRC instruction.
- Retries reuse the request number, so fbmcp-c drops a repeat instead of storing rows twice.

Related: [columnar-records.md](columnar-records.md), [streaming-and-back-pressure.md](streaming-and-back-pressure.md).
