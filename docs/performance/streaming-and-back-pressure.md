# Streaming stages with back-pressure

The stages of a run do not wait for each other to finish. A file goes to the report as soon as it is parsed. Each hand-off between stages is a bounded queue, so a slow stage slows the one before it instead of letting memory grow.

```
fbme decode ─► fbmp stream ─►[queue: 1 file]─► encoder ─►[pipe: 16 × 1 MiB]─► fbmdr thread
                                                     └──►[4 requests/run, 16/process]─► fbmcp-c
```

## fbme callbacks to fbmp streams

In callback mode fbme decodes on its own threads and calls back with chunks. Each file gets one fbmp stream, fed chunk by chunk (`Extraction.cs:266-312`). fbmp's answer goes straight back to fbme: if fbmp stops early (for example `maxRecords` reached), fbme skips the rest of the file, the archive, or everything.

## Parse and report overlap

`CallbackReportQueue` is a channel with room for one finished file (`Extraction.cs:473-603`). While the report stage writes file N, fbme and fbmp already decode and parse file N+1. When the queue is full, the decoder thread waits. The queue owns every parsed result and frees it on success, stop or error.

## The pipe to fbmdr

`ChunkPipe` (`src/Fbmcp.Pipeline/ChunkPipe.cs`) carries NDJSON bytes to fbmdr, which reads on its own long-running thread (`ReportSink.cs:61`).

- The writer fills a 1 MiB buffer and hands it over as a chunk in a buffer rented from `ArrayPool`.
- At most 16 chunks wait. When the queue is full, the writer blocks.
- When fbmdr stops (an error or a cancel), writes return false instead of blocking, and the run stops producing.

So the bytes between the bridge and fbmdr never exceed about 17 MiB per run.

## Segments to fbmcp-c

`SegmentSender` (`Segments/SegmentSender.cs`) bounds the network side:

- a run waits when it has 4 requests queued;
- the process has at most `FBMCP_SEGMENT_WINDOW` (16) requests in flight, shared by all runs;
- each request holds at most 16 segments of at most 1,000 rows.

## Run events to fbmcp-c

Events go to an unbounded queue and are sent from a background task in batches ([remote-agent.md](../features/remote-agent.md)). The run never waits for the network.

Related: [in-place-batching.md](in-place-batching.md), [data-flow.md](../data-flow.md).
