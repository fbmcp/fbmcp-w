# Segments: rows for fbmcp-c

Rows bound for fbmcp-c leave fbmcp-w as compressed binary **segments**, not as fbmdr JSON. A segment holds up to 1,000 rows of one file and one UTC day, stored as columns. fbmcp-c can index a segment without decompressing it. The code is in `src/Fbmcp.Pipeline/Segments/`. fbmcp-c's reader is `fbmcp-c/src/Fbmcp.Api.Core/Segments/`.

## When it applies

A workflow asks for it with a normal fbmdr `http` reporter whose URL path ends in `/ingest/rows`:

```jsonc
"reporters": [
  { "type": "http", "url": "https://fbmcp-c.example/ingest/rows" },
  { "type": "csv", "path": "out/rows.csv" }
]
```

fbmcp-w adds the agent's own credential to every http reporter whose URL is on `remote.baseUrl` (same scheme, host and port). A config never names the token; the [workflow policy](workflow-policy.md) refuses `${env:FBMCP_API_TOKEN}`.

`SegmentRoute.Split` takes that reporter out of the fbmdr config (`Segments/SegmentRoute.cs:23`). The rows then go to `https://fbmcp-c.example/ingest/segments`, with the reporter's bearer token, expanded from the process environment. The `csv` reporter stays with fbmdr. If several reporters point at `/ingest/rows`, the last one in the list gives the URL and token, and all are removed from fbmdr.

Set `FBMCP_SEGMENTS=0` to turn segments off. Then fbmdr's http reporter sends JSON rows to `/ingest/rows` as before. Summaries always go through fbmdr.

## What a segment holds

`SegmentEncoder` (`Segments/SegmentEncoder.cs`) reads fbmp's batches directly. It makes no string per row and no JSON.

**Columns** (compressed with zstd level 1):

- the row count, then a bitmap of which rows have a time;
- times as zig-zag varint deltas, line numbers as deltas, fbmp's flags;
- raw line lengths, then the raw bytes;
- one column per `report.attributes` entry. A value that lies inside its raw line is stored as an offset and a length. Other values are stored as text, a JSON array (with `duplicateAttributes: array`), or null.
- one column per configured category ([categories.md](categories.md)), after the attributes, holding the derived value as text. It is not looked up in the batch: the category counts the value first, then the encoder stores it.

**Metadata** (not compressed, so fbmcp-c reads it directly):

- terminal, archive, inner archive and file path;
- the row count, the timed row count, and the minimum and maximum time;
- for each attribute, its set of values when there are at most 32 (a skip index for filters);
- matched rows per minute;
- for numeric attribute values, per minute: count, min, max, sum, and the first and last value with their times.

## On the wire

One HTTP request body (`application/vnd.fbmcp.segments`, `Segments/SegmentSender.cs:223`):

```
"FBS1"
u32 header length, header JSON  {"request":7,"run_id":"…","instance":"…","cycle_id":"","backup_dir":"…","workflow":"…","revision":3,"config_hash":"…"}
u32 segment count
per segment: u32 meta length, meta, u32 columns length, u32 compressed length, zstd(columns)
u32 CRC32C of everything before it
```

## Sending

- Each segment is compressed on the thread pool as soon as it is finished.
- Up to 16 segments make one request. A request also leaves after 250 ms, so a quiet workflow's rows show up quickly.
- At most `FBMCP_SEGMENT_WINDOW` requests (default 16, maximum 256) are in flight across the whole process. A run waits when it has 4 requests queued.
- Each request has a number that is never reused. A failed request is retried with the same number, so fbmcp-c can drop repeats. 408, 429, 5xx and network errors are retried up to 8 times, with backoff from 100 ms to 5 s. Any other error fails the run's report stage.

The run's report statistics list the segments as a reporter named `fbmcp-c segments`.

A snapshot workflow's run ends with a commit or an abort to `/ingest/snapshots` once every segment was acknowledged ([datasets.md](datasets.md#snapshots)).

## Dependency

Compression uses the system's libzstd (`src/Fbmcp.Native/Zstd.cs`). It looks for `libzstd.so.1`, `libzstd.1.dylib` (also under `/opt/homebrew/lib` and `/usr/local/lib`) and `zstd.dll`. The release package does not include it.

Related: [bridge.md](bridge.md), [segment-encoding.md](../performance/segment-encoding.md), [system.md](../system.md).
