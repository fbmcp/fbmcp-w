# Workflow Sandbox

`fbmcp sandbox` (`src/Fbmcp.Pipeline/Sandbox/SandboxRunner.cs`) executes an untrusted workflow config against a single uploaded file or pasted text through the production `WorkflowRunner`, returning per-line filter explanations, matched rows, rule rows, summary, categories, and events as JSON on stdout without writing outside its private working directory.

`fbmcp-c` spawns `fbmcp sandbox` (using the embedded binary at `/app/fbmcp-w/fbmcp`) one process per sandbox request from the portal.

## Invocation and Input Protocol

```bash
fbmcp sandbox --dir <private-work-dir> --input <filename> [--max-detail 5000] [--max-records 50000]
```

- Reads a JSON `SandboxInput` (`{ "workflow": { ... }, "machineName": "..." }`) from stdin up to `MaxSandboxRequest = 1 MiB`.
- `<filename>` must be a plain file name (no path separators) located inside `<dir>/input/`.
- Writes nothing to the audit trail, workflow store, or external reporters.

## Isolation and Config Rewriting

Before running `WorkflowRunner`:
1. **Refusals (`SandboxRunner.Refuse`)**: Rejects workflows that specify `parse.plugins` (native parser plugins are never loaded in the sandbox).
2. **Zero environment access**: Loads the workflow with an empty `LoadOptions()` dictionary so `${env:}` references cannot read server environment variables.
3. **Input sniffing (`SandboxRunner.PrepareInput`)**:
   - Unpacks `.gz` streams first (gzip magic `0x1F 0x8B`).
   - Inspects magic bytes: `MSCF` -> `cab` (preserving `cabWithZip`/`cabWithCab`); `PK\x03|\x05|\x07` containing `xl/workbook.xml` -> `xlsx`, containing `.cab` entries -> `zipWithCab`, else `zip`.
   - Plain files or pasted text are wrapped in a temporary ZIP inside `<dir>/input/` placed under `extract.folder` when the workflow expects archives, so folder and match globs behave identically to production.
4. **Config rewriting (`SandboxRunner.Rewrite`)**:
   - Replaces `report.reporters` with a single local NDJSON file reporter (`<dir>/out/rows.ndjson`) and strips `report.runtime`.
   - Empties `summary.reporters`, `categories.reporters`, and `rules.summaryReporters`.
   - Replaces `rules.rowReporters` with `<dir>/out/rule-rows.ndjson` and sets `rows: true` on every rule entry.
   - Rewrites `extract.strategy: "folder"` to `"auto"` (with a warning) so extracted bytes stay under the in-memory budget instead of filling disk.

## Filter Explanations (`FilterExplainer` & `ExplainCollector`)

- `WorkflowRunner` opens an explain session via `FbmpSession.CreateExplain()`, attaching `FilterExplainer.Probes` (one probe per condition in `parse.filter`) and enforcing `maxRecords` (default `50,000`; `0` means unlimited).
- `ExplainCollector` records per-line verdicts (kept/dropped, probe results, matched rule step labels) up to `maxDetail` (default `5,000`) while tracking exact total counts.
- `SandboxRunner.ToJson()` strips `<dir>` from every path in the serialized `SandboxResult` JSON before writing to stdout.
