# Measures

A dataset's `measure` and `dimension` fields are added up by fbmcp-w while the rows are read. fbmcp-c stores the result in `run_measures`, so the portal and the AI tools read an average or a breakdown without reading every row again.

## What is counted

- **Fields.** The dataset fields with role `measure` or `dimension` that are also in `report.attributes`. A dataset with neither has no measures. Personal fields have their own role, so they are never counted.
- **The subject.** `dataset.subject.field` is added up like a dimension even when its role is `id`, so the portal can rank subjects, such as students by their average grade.
- **Groups.** Rows are grouped by UTC day (`""` for rows without a time) and by the value of one dimension at a time. There is also one group of every row (dimension `""`) and one group per source (dimension `@source`, the row's terminal). Groups are not split by source further.
- **Per group.** The row count is sent as measure `""`. For each measure it sends `n`, `invalid`, `sum`, `min`, `max` and a value sketch.
- **Numbers.** A value is a number when it matches the pattern in [Numbers](#numbers); anything else counts as invalid.
- **Long values.** A dimension value is cut to 512 characters. Two values that differ only after that are counted together.

Every value is kept. No value is capped or folded into "other", even with millions of rows. Groups are sent in batches when their estimated size passes a memory budget; fbmcp-c merges repeated groups.

A dimension that looks like an id gets a run warning, but it is still sent in full. It looks like an id when it has more than 1,000 distinct values and more than 90% of the rows.

## The value sketch

The sketch keeps the spread of a measure so medians and percentiles can be read later.

- While there are at most 64 distinct values, it keeps every value with its count. Grades, ages and scores stay exact.
- Past that it uses logarithmic buckets, each within 1% of the values in it.
- Sketches merge by adding counts, and two small exact sketches stay exact.

## Sending

fbmcp-w posts JSON to fbmcp-c's `/ingest/measures`, next to `/ingest/segments` and with the same token.

- **Body.** At most 2,000 rows per request. Every row carries the run plus `day`, `dimension`, `value`, `measure`, `n`, `invalid`, `sum`, `min`, `max` and `sketch`.
- **Retries.** A failed request is retried with the same number, and fbmcp-c stores each number once. A request that keeps failing fails the run.
- **Order.** The last groups are sent when the report stage ends, before the run report.
- **Dedupe.** For a `dedupe` workflow fbmcp-c ignores these measures and computes them from the rows it keeps ([datasets.md](datasets.md)).
- **Report.** The run's report lists the sender as the reporter `fbmcp-c measures`.

## When measures are not sent

- Sandbox runs send nothing.
- Measures travel with segments. With `FBMCP_SEGMENTS=0`, or without a report reporter to fbmcp-c's `/ingest/rows`, nothing is sent.

Related: [datasets.md](datasets.md), [segments.md](segments.md), [run-stats.md](run-stats.md).

## Numbers

The whole text must match, after spaces at both ends are trimmed. Anything left over keeps it text.

`[sign] [currency] [sign] digits [decimals] [exponent] [currency or %]`

- The currency is `$`, `€`, `£`, `¥`, `EUR`, `USD`, `GBP`, `CHF` or `JPY`, before or after the number, once.
- Digits are plain, with no leading zero (`00123` is a code), or grouped in exactly three.
- An exponent needs a sign or decimals: `1E-3` and `1.5e3` are numbers, `12E4` is text.
- `parse.decimal` is `"."` (default: `1,234.50`) or `","` (`1.234,50`, or `1 234,50` with any kind of space; one kind per value). With `","`, a text shaped like an IPv4 address is text, and so is `+` before space groups (a phone number).
- `100-`, `(100)`, dates and `12 rooms` are text.

The setting never changes the stored text, only how it is read. JSON writes numbers with a point, so `jsonl` refuses a comma. Excel number cells and derived numbers are written in the workflow's way. When values are numbers only with the other mark, the run warns and names the field.

Changing the setting does not re-read stored rows: clear the workflow's data and load it again.
