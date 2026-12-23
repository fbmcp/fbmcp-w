# The sandbox command

`fbmcp sandbox` runs one workflow config on one input and prints what the real pipeline found. fbmcp-c starts it once per run of the portal's sandbox; it is not meant for people at a terminal.

```
fbmcp sandbox --dir <dir> --input <name> [--max-detail 5000] [--config fbmcp.json]
stdin:  {"workflow": { …workflow config… }, "machineName": "ATM-0412"}
stdout: the result as JSON (camelCase)
```

- `--dir` is a private folder the caller made and deletes afterwards. The input is `<dir>/input/<name>`. Everything the run writes stays in `<dir>`.
- The instance config gives the licenses and native settings. Its inputs, cycles, backups and audit trail are not used.
- stdin is read up to 1 MB. Errors never quote it.
- Exit codes are those of [cli.md](cli.md): 0 for a result (even a failed run or an invalid config), 2 for bad stdin or input name, 4 for a license problem.

## What it does

1. **Refuses** a config with parse plugins: a plugin would be native code from the user.
2. **Reads the input itself** and runs it with the `extract.kind` it needs, whatever kind the workflow names: a zip, a cab, a nested archive (a zip of cabs is read as `zipWithCab`), an Excel workbook, a gzip of any of these, a plain file or pasted text all run against any workflow. A gzip is unpacked into `input/unpacked/` first. A plain file or a paste is put into a zip in `input/wrapped/` when the workflow reads archives, so its `extract.folder` and name patterns still apply; a workflow of kind `file` or `xlsx` reads it as it is, so an export can be tried before any archive exists. A paste named like an archive becomes that archive, so `terminal.source: archiveName` sees the name production would. Any other name is the entry's, and the archive is `<name>.zip`. When the input is not the kind the config names, the result says so in a warning and everything after extraction is the workflow's own.
3. **Checks** the config as `fbmcp validate` does. With errors the result is `status: invalid` and nothing runs.
4. **Rewrites** the config. Every reporter goes to an NDJSON file in `<dir>/out`; summary, category and rule-summary reporters are emptied, and every rule gets `rows: true`. So the config cannot send data anywhere or write outside `<dir>`. `${env:…}` references are not expanded.
5. **Stops at `--max-records`** (default 50,000) lines over all files. Every count, row, summary and flow is about the lines read.
6. **Runs** the workflow with `<dir>/input` as the only allowed input root, the instance id `sandbox` and the machine name from stdin.
7. **Explains** every line: it compiles one probe per leaf condition of `parse.filter` and finds the first condition a line failed. An AND reports its first failing child; an OR or a NOT reports itself. Conditions are named by JSON pointer, such as `/parse/filter/and/0`.
8. **Reads back** the NDJSON rows and returns the result. The config hash is the hash of the config as sent, before the rewrite. The run folder's paths are removed from the JSON.

## The result

| Field | What |
|---|---|
| `status` | `ok`, `invalid` (config errors in `issues`) or `failed`. |
| `run` | The run result: archives, files, terminals, summary, categories, rule counters and rule summary. |
| `lines` | Counts per verdict (`matched`, `stepOnly`, `notMatched`, `malformed`), the conditions, and up to `--max-detail` lines with their verdict, failed condition and rule steps. Text is cut at 2,000 characters. |
| `rows`, `ruleRows` | Up to `--max-detail` report rows and rule rows, with `rowsTotal` and `ruleRowsTotal`. |
| `events` | The run events. |

A sandbox run reports nothing to fbmcp-c, backs nothing up and writes nothing to the audit trail. `records_seen` counts every line, because the prefilter is off in an explain session, and every rule writes rule rows. Otherwise it gives the same matches, summaries and outcomes as a real run.

Related: [cli.md](cli.md), [workflow-policy.md](workflow-policy.md), [configuration.md](configuration.md).
