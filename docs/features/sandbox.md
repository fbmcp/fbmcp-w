# The sandbox command

`fbmcp sandbox` runs one workflow config on one input and prints what the real pipeline found. fbmcp-c starts it once
per run of the portal's sandbox (fbmcp-c `docs/features/sandbox.md`); it is not meant for people at a terminal.

```
fbmcp sandbox --dir <dir> --input <name> [--max-detail 5000] [--config fbmcp.json]
stdin:  {"workflow": { …workflow config… }, "machineName": "ATM-0412"}
stdout: the result as JSON (camelCase)
```

- `--dir` is a private folder the caller made and deletes afterwards. The input is `<dir>/input/<name>`.
  Everything the run writes stays in `<dir>`.
- The instance config gives the licenses and native settings. Its inputs, cycles, backups and audit trail are not used.
- stdin is read up to 1 MB. Errors never quote it.
- Exit codes are those of [cli.md](cli.md): 0 for a result (even a failed run or an invalid config), 2 for bad stdin
  or input name, 4 for a license problem.

## What it does (`src/Fbmcp.Pipeline/Sandbox/SandboxRunner.cs`)

1. **Refuses** a config with parse plugins: a plugin would be native code from the user.
2. **Wraps** plain input into a zip in `input/wrapped/`, the entry placed under `extract.folder`, because workflows
   read only zip and cab archives. This works for `extract.kind: zip`. gzip input is refused. A paste named like an
   archive (`ATM-0412_logs.zip`) becomes that archive, so `terminal.source: archiveName` sees the name production
   would; its entry is `ATM-0412_logs.log` (the stem with the first of `extract.match.extensions`, else `.log`). Any
   other name (`app.log`) is the entry's, and the archive is `app.log.zip`.
3. **Checks** the config as `fbmcp validate` does. Issues at paths the sandbox replaces (reporters) are dropped.
   With errors the result is `status: invalid` and nothing runs.
4. **Rewrites** the config. Every reporter goes to an NDJSON file in `<dir>/out` (`report.reporters` and
   `rules.rowReporters`). The summary, category and rule-summary reporters are emptied, and `report.runtime` is
   removed. Every rule gets `rows: true`. So the config cannot send data anywhere or write outside `<dir>`.
   `${env:…}` references are not expanded.
   `extract.strategy: folder` becomes `auto`, with a warning: the folder strategy writes every extracted byte to
   disk, and fbme's output limits cannot be set from fbmcp-w, so a small zip bomb could fill the disk. `auto` reads
   the same files in memory, which the caller's memory cap covers. Rows still go to files in `<dir>/out`: the caller
   caps the folder's size (fbmcp-c's `Sandbox:MaxDiskMb`).
5. **Stops at `--max-records`** (default 50,000) lines over all files: the explain session's record limit (fbmp
   `docs/features/filters.md`) cuts the input at exactly that line. Then `lines.limited` is true, files not reached
   have parse status `NotRead`, and the run is not "partially succeeded" for that alone. Every count, row, summary
   and flow is about the lines read.
6. **Runs** the workflow through `WorkflowRunner` with `<dir>/input` as the only allowed input root, the instance id
   `sandbox`, an in-memory observer for the run events, and the machine name from stdin for
   `terminal.source: machineName`.
7. **Explains** every line: the parse session is an fbmp explain session (fbmp `docs/features/filters.md`, "Explain sessions").
   `Sandbox/FilterExplainer.cs` compiles one probe per leaf condition of `parse.filter` and finds the first condition
   a line failed: an AND reports its first failing child, an OR or a NOT reports itself. Conditions are named by
   JSON pointer, such as `/parse/filter/and/0`.
8. **Reads back** the NDJSON rows and returns the result. The config hash is the hash of the config as sent, before
   the rewrite. The run folder's paths are removed from the JSON.

The sandbox hooks (`RunRequest.Sandbox`) are internal: no config and no public API can turn explain mode on for a
real run (`SandboxTests.Only_the_sandbox_can_turn_explain_on`).

## The result

| Field | What |
|---|---|
| `status` | `ok`, `invalid` (config errors in `issues`) or `failed`. |
| `run` | The run result: archives, files, terminals (with their source), summary, categories, rule counters and rule summary. |
| `lines` | Counts per verdict (`matched`, `stepOnly`, `notMatched`, `malformed`), the conditions, and up to `--max-detail` lines with their verdict, failed condition and rule steps. Text is cut at 2,000 characters. `limited` and `maxRecords` say whether the line limit cut the input. |
| `rows`, `ruleRows` | Up to `--max-detail` report rows and rule rows, as the reporters wrote them, with `rowsTotal` and `ruleRowsTotal`. |
| `events` | The run events the observer saw. |

## How it differs from a real run

- `records_seen` counts every line, because the prefilter is off in an explain session.
- Every rule writes rule rows, even without `rows` in the config.
- Nothing is reported to fbmcp-c, nothing is backed up, and nothing is written to the audit trail.

Tests: `tests/Fbmcp.Pipeline.Tests/SandboxTests.cs` (the same fixture gives the same matches, summaries and rule
outcomes as a real run; the line limit over one file and over an archive), `tests/Fbmcp.Cli.Tests/CliTests.cs`.
fbmcp-c's `RealSandboxTests` run this command end to end through its API.

Start-up cost: on an Apple M4, the NativeAOT `fbmcp` answers `version` in 7 ms and runs the sandbox on 2 lines in
21 ms and on 5 MB (74,841 lines) in 70 ms (medians of 20 runs), so fbmcp-c starts one process per run.
