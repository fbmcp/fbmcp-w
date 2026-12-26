# Datasets and Streaming Measures

`workflow.dataset` (`DatasetConfig`) describes the semantic structure of a workflow's rows for `fbmcp-c` and the portal (`daph`), and drives streaming measure aggregation in `fbmcp-w`.

## Dataset Configuration (`dataset`)

- `shape`:
  - `events` (default): Timestamped occurrences (logs, incidents).
  - `records`: Entities without a time axis (students, devices, listings).
  - `measurements`: Values measured at a time or over a period.
- `dedupe` (boolean): When `true`, `fbmcp-c` deduplicates stored rows (keeping latest version per `key` for as-of reads and computing summaries/categories/measures server-side). Requires a reporter targeting `fbmcp-c`'s `/ingest/rows`.
- `key`: Single field name or list of field names identifying one entity (special tokens `@source` and `@time` are supported).
- `fields`: Map of report/derived attribute names to a `FieldRole` shorthand string or a full `DatasetFieldConfig` object (`role`, `label`, `unit`, `format`, `defaultAgg`, `polarity`):
  - Roles: `id`, `dimension`, `measure`, `time`, `text`, `personal` (masked by `fbmcp-c` and never counted or charted).
  - Formats: `plain`, `currency`, `percent`, `integer`, `compact`, `durationMs`.
  - Default aggregations: `avg`, `sum`, `min`, `max`, `p50`, `p90`, `p95`, `count`.
  - Polarity: `higherBetter`, `lowerBetter`, `neutral`.
- `group`: Optional logical group name (1–64 chars).
- `source`: `{ label }` overriding the portal's `"Terminal"` column label.
- `labels`: `{ one, many }` overriding `"event"` / `"events"`.
- `subject`: `{ field, label }` linking multiple workflows on a shared non-personal `id` or `dimension` field.
- `views`: Up to 20 portal dashboard tile specs (stored by `fbmcp-w`, validated by `fbmcp-c`).
- `order`: Explicit value ordering for `dimension` fields (up to 64 values per field).
- `dashboard`: Domain preset configuration (`preset`: `monitoring`, `schools`, `hotels`, `financial`, `real-estate`; `role`, `title`, `defaultRange`, `severity`, `currency`, `slots`).

## Streaming Measure Aggregation (`MeasureAggregator`)

In non-sandbox runs targeting `fbmcp-c` segments, `MeasureAggregator.For()` (`src/Fbmcp.Pipeline/Measures/MeasureAggregator.cs`) automatically aggregates every `measure` field grouped by:
- Overall (all rows per UTC day),
- `@source` (the row's terminal per UTC day),
- Every `dimension` field present in report/derived/category attributes (per UTC day),
- The `dataset.subject.field` (if non-personal and present).

Key behaviors:
- Tracks `N`, `Invalid` (non-numeric values), `Sum`, `Min`, `Max`, and a `ValueSketch` distribution per group and measure.
- Truncates dimension values to `MaxValue = 512` characters.
- Bounds memory by estimating held bytes (`GroupBytes = 160`, `StatBytes = 300`, `EntryBytes = 56` per sketch entry) and flushing groups via `MeasureSender` whenever `HeldBytes > FlushBytes` (default `64 MB`). `fbmcp-c` merges flushed chunks.
- Emits a run warning (`UniqueDimensions()`) if any non-subject dimension has more than `1,000` distinct values and >90% unique values across up to 100,000 sampled rows.
- Ships aggregated rows to `POST /ingest/measures` (derived from the segment target URL by `SegmentRoute.Measures()`) with the same Bearer token.
- If `FBMCP_SEGMENTS=0` disables segments, measures are not sent and a warning is recorded.
