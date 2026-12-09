# Measures

A dataset's `measure` and `dimension` fields ([datasets.md](datasets.md)) are added up by fbmcp-w while the rows are read. fbmcp-c stores the result in `run_measures`. The portal and the AI tools read it from there, so an average or a breakdown never has to read every row again.

## What is counted

The aggregator is `MeasureAggregator` in `src/Fbmcp.Pipeline/Measures/MeasureAggregator.cs`.

- **Fields.** It uses the dataset fields with role `measure` or `dimension` that are also in `report.attributes`. A dataset with neither has no measures. Personal fields have their own role, so they are never counted.
- **The subject.** `dataset.subject.field` is added up like a dimension, even when its role is `id`, so the portal can rank subjects ("students by their average grade"). It never gets the "looks like an id" warning: one value per few rows is what a subject is.
- **Groups.** It groups rows by UTC day (`""` for rows without a time) and by the value of one dimension at a time. There is also one group of every row (dimension `""`) and one group per source (dimension `@source`, the row's terminal). Groups are not split by source further.
- **Per group.**
  - The row count is sent as measure `""`.
  - For each measure it sends `n` (how many numbers), `invalid` (rows whose value is not a number), `sum`, `min`, `max` and a value sketch.
  - A row without the measure, or with an empty value, adds nothing to it.
- **Numbers.** A value is a number when fbmcp-c's numeric rule accepts it (`SegmentEncoder.TryNumber`): optional spaces and minus, digits, decimals and an exponent.
- **Long values.** A dimension value is cut to 512 characters, fbmcp-c's column width. Two values that differ only after that are counted together.

## Every value is kept

No value is capped or folded into "other", even with millions of rows.

- **Memory.** Memory stays bounded by a budget of 64 MB (`FlushBytes`). When the groups' estimated size passes it, the aggregator hands them to the sender and starts again, and fbmcp-c adds a group that arrives more than once to what it holds.
  - The size is estimated, not measured: about 160 bytes per group (plus its value), 300 per measure of a group, and 56 per value or bucket a sketch holds.
  - Groups differ a lot in size. A group of 0-20 grades holds at most 21 values, but one of payment amounts can hold hundreds of buckets. Counting bytes sends the large groups sooner and keeps the small ones together.
  - Sending more often changes no result; fbmcp-c only merges the same group more times.
- **Ids.** A dimension that looks like an id gets a run warning, but it is still sent in full. It looks like an id when it has more than 1,000 distinct values and more than 90% of the rows, judged on up to 100,000 distinct values. A breakdown by an id has a group per row.

## The value sketch

`ValueSketch` (`src/Fbmcp.Pipeline/Measures/ValueSketch.cs`) keeps the spread of a measure, so medians and percentiles can be read later.

- **Exact values.** While there are at most 64 distinct values, it keeps every value with its count. Grades, ages and scores stay exact. JSON: `{"v":[value,…],"n":[count,…]}`, values ascending.
- **Buckets.** Past 64 distinct values it switches to buckets.
  - A positive value `x` goes to bucket `floor(ln(x) / ln(1.02))`.
  - A negative value goes to the same bucket of `-x`, on the negative side.
  - Zero has its own count.
  - A bucket's value is within 1% of every value in it.
  - JSON: `{"b":[…],"n":[…],"nb":[…],"nn":[…],"z":count}`.
- **Merging.** Sketches merge by adding counts. Two exact sketches stay exact while they hold at most 64 distinct values together.

fbmcp-c keeps a copy of this class (`MeasureSketch`). Both test suites assert the same JSON bytes.

## Sending

`MeasureSender` (`src/Fbmcp.Pipeline/Measures/MeasureSender.cs`) posts JSON to fbmcp-c's `/ingest/measures`.

- **Where.** The endpoint sits next to `/ingest/segments` and uses the same token (`SegmentRoute.Measures`).
- **Body.** The body is `{"request": n, "rows": [...]}`, with at most 2,000 rows per request. Every row carries the run (`run_id`, `instance`, `workflow`, `workflow_revision`, `config_hash`, `cycle_id`) plus `day`, `dimension`, `value`, `measure`, `n`, `invalid`, `sum`, `min`, `max` and `sketch`.
- **Retries.** A failed request is retried with the same number, and fbmcp-c stores each number once. A request that keeps failing fails the run, like a segment request.
- **Order.** The last groups are sent when the report stage ends, before a snapshot commit ([datasets.md](datasets.md)). A committed snapshot therefore always has its measures.
- **Report.** The run's report lists the sender as the reporter `fbmcp-c measures`.

## When measures are not sent

- **Sandbox runs.** The sandbox sends nothing.
- **Without segments.** Measures travel with segments. With `FBMCP_SEGMENTS=0`, or without a report reporter to fbmcp-c's `/ingest/rows`, nothing is sent. In the first case the run gets a warning.
