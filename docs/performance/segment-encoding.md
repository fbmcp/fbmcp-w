# Compact segments for fbmcp-c

Sending rows to fbmcp-c as fbmdr JSON meant one JSON object per row, built, sent and parsed again. Segments replace that for fbmcp-c ([segments.md](../features/segments.md)). The tactics below are in `src/Fbmcp.Pipeline/Segments/`.

## Encoding

- **Straight from fbmp's batches.** `SegmentEncoder.Add` reads the columnar views and appends bytes. It makes no string per row and no JSON, except for attributes with repeated keys in `array` mode.
- **Deltas and varints.** Times and line numbers are stored as zig-zag LEB128 deltas from the previous row (`ByteWriter.cs`). Sorted logs give deltas of a few bytes.
- **Attributes as slices.** Most attribute values are a part of the raw line. Such a value is stored as an offset and a length into the raw bytes, which are stored anyway. The offset is found by pointer arithmetic when fbmp's span points into the raw line, else by a search.
- **Bitmaps.** Whether a row has a time is one bit.
- **Bounded segments.** A segment holds at most 1,000 rows, of one file and one UTC day. Its buffers are reused after each segment.

## Work fbmcp-c does not have to do

The metadata travels uncompressed, so fbmcp-c can index without decompressing: the time range, each attribute's value set when it has at most 32 values (a skip index for filters), matched rows per minute, and per-minute count, min, max, sum, first and last of numeric attribute values.

## Compression and transport

- zstd level 1, chosen for speed, runs on the thread pool as soon as a segment is finished, while the run keeps encoding.
- 16 segments per request, or what arrived within 250 ms.
- A process-wide window of 16 requests in flight and one shared `HttpClient` with pooled connections.
- CRC32C over the body uses the CPU's CRC instruction, 8 bytes at a time (`SegmentSender.cs:306`).
- Retries reuse the request number, so fbmcp-c can drop a repeat instead of storing rows twice.

Related: [columnar-records.md](columnar-records.md), [streaming-and-back-pressure.md](streaming-and-back-pressure.md).
