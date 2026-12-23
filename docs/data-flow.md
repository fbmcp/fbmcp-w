# Data flow: one log line from archive to report

This page follows one log line through `fbmcp run`. Archives and a workflow go in; report rows, a summary, `run.json` and audit entries go out.

## The example

The archive `setup.zip` holds `logs/app.log`, stored (not compressed). One line is:

```
2026-11-29T10:00:01Z [WARN] io db: timeout
```

The workflow keeps WARN and ERROR lines that mention "timeout":

```jsonc
{
  "schemaVersion": 10,
  "id": "driver-logs",
  "extract": { "kind": "zip", "match": { "extensions": [".log"], "recursive": true }, "strategy": "auto" },
  "parse": {
    "parser": "pattern",
    "settings": { "pattern": "%{ts:iso8601} [%{level}] %{thread} %{logger}: %{msg}" },
    "filter": { "and": [
      { "or": [ { "attribute": "level", "equals": "WARN" }, { "attribute": "level", "equals": "ERROR" } ] },
      { "contains": "timeout", "caseInsensitive": true } ] }
  },
  "report": {
    "attributes": [ "level", "msg" ],
    "reporters": [ { "type": "csv", "path": "out/report.csv" } ]
  }
}
```

```sh
fbmcp run --workflow driver-logs --archive setup.zip
```

## The stages

```
CLI ─► config ─► input checks ─► terminal ─► fbme (where are the bytes?) ─► fbmp (parse + filter)
    ─► bridge (record → NDJSON line) ─► fbmdr (line → CSV row)
    ─► summary, run.json, audit entries, exit code
```

1. **Start.** The command loads the instance config, checks it, claims the instance's folders, opens the audit trail, checks fbmcp-w's license and loads the native libraries. It refuses to run when the trail cannot be written.
2. **Load the workflow.** The workflow file is read with its layers and checked by fbmcp-w's rules and by the native libraries. It is recorded as a history revision.
3. **Open the run.** The run gets a ULID and a private folder `work/runs/<runId>/`. The run starts and reports `run.started`.
4. **Check the inputs.** The archive must exist, be readable and lie under `runtime.allowedInputRoots` after following symbolic links. Its SHA-256 is recorded.
5. **Prepare.** fbmp compiles the filter, the terminal is resolved, and the report section becomes an fbmdr config. Output folders are created and output files are locked for the run.
6. **Find the bytes.** With `strategy: auto`, fbme reports where each file's bytes lie without decoding. A stored file with a CRC is read by fbmp from its byte range. Files fbmp cannot read in place are decoded by fbme in a second pass. See [extraction.md](features/extraction.md).
7. **Parse and filter.** Files go to fbmp in batches of up to 64 files or 64 MiB. For this line, fbmp reads the time, matches the pattern, and keeps the record because the filter passes:

   | Field | Value |
   |---|---|
   | time | 2026-11-29 10:00:01 UTC, in nanoseconds |
   | line, offset | 1, 0 |
   | raw | `2026-11-29T10:00:01Z [WARN] io db: timeout` |
   | attributes | `level=WARN`, `thread=io`, `logger=db`, `msg=timeout` |

8. **Bridge.** Each record becomes one NDJSON line with the run, source and attributes, and streams to fbmdr through a bounded pipe:

   ```json
   {"ts":1795946401000000000,"has_time":true,"date":"2026-11-29","time":"10:00:01.000","line":1,"offset":0,
    "raw":"2026-11-29T10:00:01Z [WARN] io db: timeout",
    "run":{"instance":"example-01","cycle_id":"","backup_dir":"/srv/fbmcp/backup","workflow":"driver-logs","revision":1,"config_hash":"9f2c…","id":"01KB3Z…"},
    "source":{"archive":"/data/setup.zip","inner":"","path":"logs/app.log","terminal":""},
    "attrs":{"level":"WARN","logger":"db","msg":"timeout","thread":"io"}}
   ```

9. **Write the row.** fbmdr maps the line's fields to the configured columns and writes one CSV row. Only `level` and `msg` are extra columns; `thread` and `logger` are parsed but not reported.
10. **Record the file.** The file's result (route, CRC32, statuses, bytes, records seen, matched, malformed) goes to the audit trail.
11. **Finish.** The summary counts one group: terminal `""`, day `2026-11-29`, one match. The run writes `run.json` with the result, the effective config and the layer each value came from, then closes the audit trail and exits.

If the workflow had an `http` reporter to fbmcp-c's `/ingest/rows`, the same batch would go to `/ingest/segments` as a binary segment instead of through fbmdr. See [segments.md](features/segments.md).

## What comes in and what goes out

| In | Out |
|---|---|
| `fbmcp.json`, `workflows/<id>.json`, environment, `--set` | `work/runs/<runId>/run.json` |
| Archive paths | Report rows in every configured reporter, or segments to fbmcp-c |
| | Summary rows, if configured |
| | Category, rule and measure outputs, if configured |
| | Audit entries and a workflow history revision |

Under `fbmcp serve`, the same events stream to fbmcp-c, and a final `run.result` event carries the whole result. See [remote-agent.md](features/remote-agent.md).
