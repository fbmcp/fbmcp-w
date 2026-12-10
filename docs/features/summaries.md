# Summaries

A summary counts the matched rows of a run per group. The portal draws its charts from summaries alone, without reading the rows.

## Config

```jsonc
"summary": {
  "groupBy": ["terminal", "day"],                 // the default
  "reporters": [ { "type": "http", "url": "https://fbmcp-c.example/ingest/summaries" } ]
}
```

fbmcp-w adds the agent's own credential to every http reporter whose URL is on `remote.baseUrl`. A config never names the token; the [workflow policy](workflow-policy.md) refuses `${env:FBMCP_API_TOKEN}`.

Group keys are `terminal`, `archive`, `file`, `day` (the UTC date of the record's time) and `attrs.<key>` (the attribute's first value). The reporters are normal fbmdr reporters. Without reporters, the summary is only in the run result.

## A summary row

Each row has the run columns (`instance` to `run_id`), one column per group key (`attrs.level` becomes `level`), then `matched`, `first_ts` and `last_ts`. With the default `groupBy`:

| instance | … | run_id | terminal | day | matched | first_ts | last_ts |
|---|---|---|---|---|---|---|---|
| lab-01 | … | 01KB3Z… | 0890 | 2026-11-29 | 42 | 2026-11-29 10:00:01 | 2026-11-29 17:12:09 |
| lab-01 | … | 01KB3Z… | 0891 | | 0 | | |

The second row says "terminal 0891 produced no matches". Such zero rows exist when every group key is `terminal`, `archive`, `file` or `day`. The day is only known from a matched record, so a zero row has an empty day. It is dropped when the same terminal, archive or file has a day with matches.

The counts are made while rows stream, from the same data the report uses. After the report stage, the archives and files that were read are added as zero groups. The rows go to fbmdr as NDJSON in one buffer. The summary is also in `run.json` and in the remote `run.result` event.

Related: [terminals.md](terminals.md), [bridge.md](bridge.md), [categories.md](categories.md).
