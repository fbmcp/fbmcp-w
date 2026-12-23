# Record batches: the one shape after parsing

The run reads records only as `RecordBatchView`s (`src/Fbmcp.Pipeline/RecordBatchView.cs`). Each view holds one columnar batch of records in native memory. The view is the boundary between the library that produced the records and every stage after it.

```mermaid
flowchart LR
  p["fbmp results"] -- "RecordBatchView.Of / All" --> v["RecordBatchView"]
  v --> rs["ReportSink"]
  rs --> seg["SegmentEncoder"]
  rs --> nd["NdjsonRecordWriter → fbmdr"]
  rs --> more["DeriveEngine, summaries,<br/>categories, measures"]
  rs --> ru["RuleHits"]
  rs --> ex["ExplainCollector (sandbox)"]
```

## The columns

| Member | Meaning |
|---|---|
| `Count`, `InputIndex` | The number of records, and which input of the request they came from. |
| `TimestampNs`, `TimeFlags`, `HasTime` | The record's time in nanoseconds since 1970 (UTC), and whether it has one. |
| `Flags` | Malformed or truncated. |
| `ByteOffset`, `LineNumber` | Where the record starts. |
| `Raw` | The record as written. |
| `AttrBegin`, `AttrCount`, `AttrKey`, `AttrValue` | The record's key-value attributes. |
| `HasTags`, `TagMask` | Which filters the record passed: bit 0 the filter, bit k match tag k - 1. |
| `ProbeWords`, `ProbePassed` | Sandbox explain sessions only: which filter parts the record passed. |

## Rules

- The view is a plain struct with inlined members. There is no interface and no virtual call, so reading a column costs the same as reading the library's own view.
- The view points into native memory. `ReportSink.Write` and `NdjsonRecordWriter.Write` take the batches' owner, such as `FbmpResults`, and keep it alive until the write ends.
- A batch that fbma or fbmq hands to a callback is valid only during the call. `RecordBatchView.CopyTo` copies every column into memory of its own (`BatchCopy`), so the batch relay can write it after the call ([sources.md](sources.md)).
- Only `Extraction` turns a library's results into views. No later stage names a parsing library's types.

Related: [bridge.md](bridge.md), [segments.md](segments.md), [columnar-records.md](../performance/columnar-records.md).
