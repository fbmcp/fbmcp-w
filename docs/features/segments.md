# Segments: rows for fbmcp-c

Rows bound for fbmcp-c leave fbmcp-w as compressed binary **segments**, not as fbmdr JSON. A segment holds up to 1,000 rows of one file and one UTC day, stored as columns. fbmcp-c indexes a segment without decompressing it.

## When it applies

A workflow asks for it with a normal fbmdr `http` reporter whose URL path ends in `/ingest/rows`:

```jsonc
"reporters": [
  { "type": "http", "url": "https://fbmcp-c.example/ingest/rows" },
  { "type": "csv", "path": "out/rows.csv" }
]
```

fbmcp-w adds the agent's own credential to every http reporter whose URL is on `remote.baseUrl` (same scheme, host and port). A config never names the token; the [workflow policy](workflow-policy.md) refuses `${env:FBMCP_API_TOKEN}`.

The `/ingest/rows` reporter is taken out of the fbmdr config. Its rows go to `https://fbmcp-c.example/ingest/segments` with the reporter's token; the `csv` reporter stays with fbmdr. If several reporters point at `/ingest/rows`, the last one gives the URL and token, and all are removed from fbmdr.

Set `FBMCP_SEGMENTS=0` to turn segments off. Then fbmdr sends JSON rows to `/ingest/rows`. Summaries always go through fbmdr.

## What a segment holds

The encoder reads fbmp's columnar batches directly. It makes no string per row and no JSON.

- **Columns** in one FC2 container, each section compressed with zstd level 1 on its own: which rows have a time and their times as varint deltas; line numbers and fbmp's flags; raw line lengths and bytes; one column per `report.attributes` entry and one per category. A column of few distinct values is dictionary-encoded, and a numeric one is stored as float64 with its range, so fbmcp-c reads one column, or a column's range, without the rest (fbmcp-c docs/segment-format.md).
- **Metadata**, not compressed so fbmcp-c can read it directly: terminal, archive, inner archive and file path; row counts and time range; each attribute's set of values when there are at most 32; matched rows per minute; and for numeric attribute values, per-minute count, min, max, sum, first and last.

## Sending

- One request carries `application/vnd.fbmcp.segments`: a header with the run, a header JSON, then the segments and a CRC32C.
- Each segment is compressed on the thread pool as soon as it is finished.
- Up to 16 segments make one request. A request also leaves after 250 ms, so a quiet workflow's rows show up quickly.
- At most `FBMCP_SEGMENT_WINDOW` requests (default 16, maximum 256) are in flight across the process. A run waits when it has 4 requests queued.
- Each request has a number that is never reused. A failed request is retried with the same number, so fbmcp-c drops repeats. 408, 429, 5xx and network errors are retried with backoff; any other error fails the run's report stage.

The run's report statistics list the segments as a reporter named `fbmcp-c segments`.

A `dedupe` workflow's segments are stored as sent; fbmcp-c drops repeated rows once the run has ended. See [datasets.md](datasets.md).

## Dependency

Compression uses the system's libzstd. The release package does not include it, so install it on hosts that send segments.

Related: [bridge.md](bridge.md), [segment-encoding.md](../performance/segment-encoding.md), [system.md](../system.md).
