# Categories

A category counts the findings a workflow cares about, per UTC day, apart from the rows. Its value comes from one parsed attribute: the attribute as it is, or a regex capture of it. A stacktrace signature, an exception type or an error code is a typical category. The portal ranks the values and draws them over time; fbmcp-c stores them in `run_categories`.

## Config

```jsonc
"categories": {
  "entries": [
    { "name": "exception", "attr": "msg", "regex": "^\\s*(?<value>[\\w.]+Exception)", "fallback": "(none)" },
    { "name": "code", "attr": "code" }
  ],
  "reporters": [ { "type": "http", "url": "https://fbmcp-c.example/ingest/categories" } ]
}
```

fbmcp-w adds the agent's own credential to every http reporter whose URL is on `remote.baseUrl`. A config never names the token; the [workflow policy](workflow-policy.md) refuses `${env:FBMCP_API_TOKEN}`.

| Field | Meaning |
|---|---|
| `name` | The category's name. It is also the row attribute that holds the derived value. It must not clash with a standard column or with a `report.attributes` name. |
| `attr` | The parsed attribute to derive the value from. |
| `regex` | Optional. The value is the named group `value`, or group 1, or the whole match. A row that does not match is not counted, unless `fallback` is set. |
| `rules` | Optional. A list of `{ "value": …, "regex": … }`. The first rule whose regex matches gives the value. The rules read the capture of `regex`, or the whole attribute when there is no `regex`. |
| `fallback` | The value used when the attribute is missing, or when the regex or every rule does not match. Empty: such a row is not counted. |
| `maxLength` | The most characters kept of a value. `0` means 128; at most 512. |

A category keeps every distinct value it sees, with no cap. There is no `other` bucket: each value is counted on its own.

## Labels

`rules` turn many different texts into a few broad labels, so logs with new messages still land in a known group. Order matters: put the most specific rule first. Add `(?i)` to a rule to ignore case.

```jsonc
{ "name": "symptom", "attr": "msg",
  "rules": [ { "value": "Timeout", "regex": "(?i)timed? ?out" },
             { "value": "Not found", "regex": "(?i)not found|missing" } ],
  "fallback": "Unknown" }
```

The `reporters` are normal fbmdr reporters. Without reporters, the categories are only in the run result.

## A category row

Each row has the run columns (`instance` to `run_id`), then `name`, `value`, `day`, `matched`, `first_ts` and `last_ts`:

| instance | … | run_id | name | value | day | matched | first_ts | last_ts |
|---|---|---|---|---|---|---|---|---|
| lab-01 | … | 01KB3Z… | exception | System.TimeoutException | 2026-11-29 | 12 | 2026-11-29 10:00:01 | 2026-11-29 17:12:09 |
| lab-01 | … | 01KB3Z… | exception | System.IO.IOException | 2026-11-29 | 3 | 2026-11-29 11:02:44 | 2026-11-29 16:40:10 |

The day is the UTC date of the matched record's time; it is empty when the record has no time.

The derived value is also stored as a row attribute named like the category. Rows that go to fbmcp-c as segments carry it as an extra column, so a portal can drill into the rows behind a category.

Related: [summaries.md](summaries.md), [bridge.md](bridge.md), [segments.md](segments.md).
