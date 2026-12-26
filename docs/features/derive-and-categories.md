# Derivations, Categories, and Summaries

During ingestion, `ReportSink` evaluates row-level derivations (`derive[]`), counts per-day categories (`categories`), and aggregates grouped summaries (`summary`).

## Row-Level Derivations (`derive[]`)

`DeriveEngine` (`src/Fbmcp.Pipeline/DeriveEngine.cs`) evaluates each `DeriveConfig` entry in config order for every matched row. Earlier derived attributes can be referenced by later entries. Derived values are appended as columns to `fbmdr` configs, segments, and dataset measures.

### Input Sources (one per entry)

- `fromAttr`: Reads a parsed attribute or an earlier derived attribute.
- `fromFile`: Regex capture (`(?<value>...)` or group 1) on the file name (cached per `FileSource`).
- `fromArchive`: Regex capture on the outer archive file name (cached per `FileSource`).
- `fromPath`: Regex capture on the inner path inside the archive (cached per `FileSource`).
- `fromSheet`: Regex capture on the XLSX sheet name (cached per `FileSource`).
- `expr`: Safe arithmetic expression evaluated by `DeriveExpression` (`src/Fbmcp.Config/Model/DeriveExpression.cs`). Supports floating-point literals, attribute identifiers (`[A-Za-z_][A-Za-z0-9_.]*`), unary `+`/`-`, binary `+`, `-`, `*`, `/`, and parentheses. Division by zero or missing/non-finite operands yield no value. Respects `parse.decimal` when reading numeric attributes.
- `dateDiffDays`: Whole-day difference (`to - from`) between two date attributes parsed using `DayReader` (respecting `parse.settings.date_order`). Unparseable dates emit run warnings without logging the raw date text.

### Post-Processing Transforms

After obtaining the source value, an entry can apply:
- `regex`: Captures `(?<value>...)` or group 1.
- `map`: Exact string lookup table replacing matched keys with display values.
- `rules`: Ordered list of `{ value, regex }` pairs; first regex match wins.
- `buckets`: Numeric range bands `[min, max)` assigning `label` (inclusive `min`, exclusive `max`).
- `fallback`: Value used when missing or unmatched (empty drops the derived attribute).
- `maxLength`: Truncation limit (default `128`, maximum `512`).

## Categories (`categories`)

`CategoryAggregator` (`src/Fbmcp.Pipeline/Categories.cs`) counts derived category values per UTC day and attaches each category name as a row attribute:
- Each entry in `categories.entries` specifies `name`, `attr`, optional `regex`, optional ordered `rules` (`{ value, regex }`), optional `fallback`, and `maxLength` (default `128`, max `512`).
- Counts are emitted in `RunResult.Categories` and, when `categories.reporters` is non-empty, written via `CategoryReport.Write()` through `fbmdr`.

## Summaries (`summary`)

`SummaryAggregator` (`src/Fbmcp.Pipeline/Summary.cs`) counts matched rows grouped by `summary.groupBy` (default `["terminal", "day"]`; valid columns are `terminal`, `archive`, `file`, `day`, or `attrs.<key>`):
- Before finishing a run, `ReportPlan.Finish()` seeds every processed archive (or every OK file when `file` is in `groupBy`) with zero matches so "checked with zero matches" is distinguished from "not checked".
- Summary rows are returned in `RunResult.Summary` and, when `summary.reporters` is non-empty, written via `SummaryReport.Write()` through `fbmdr`.
