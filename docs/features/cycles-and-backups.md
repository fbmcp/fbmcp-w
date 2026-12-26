# Cycles and Backups

Cycles (`src/Fbmcp.Pipeline/Cycle.cs` and `BackupStore.cs`) process a set of input archives/files across every matching workflow in an instance, then back up the processed inputs and prune expired backup folders.

## Input Scanning (`CycleRunner.Scan`)

When `fbmcp cycle` runs without `--archive`, or when `CycleScheduler` triggers on `cycle.intervalSec` inside `fbmcp serve`:
1. Scans `cycle.inputDir` (recursively if `cycle.recursive` is `true`, skipping hidden files).
2. Matches file names against `cycle.patterns` (case-insensitive `*` and `?` globs, default `["*"]`).
3. Skips files modified less than `cycle.settleSec` seconds ago (default `30`) so files still being written are ignored.
4. Skips programs and temporary leftovers (`InputFiles.Skipped`: executables, `~$` lock files, hidden files, `.partial`, `.tmp`).
5. Skips files already recorded in `<workDir>/cycles/processed.tsv` (keyed by path, size, and last-write time) so `backup.mode: "copy"` does not reprocess the same files.

## Workflow Routing and Execution (`CycleRunner.Run`)

For each cycle:
1. Generates a ULID `cycleId` and creates `<workDir>/cycles/<cycleId>/`.
2. Classifies every input once via `InputFiles.Classify()`.
3. Iterates through all validated workflows in the instance:
   - Skips workflows with `source` set (sources run on `SourceScheduler`, emitting `cycle.workflow.skipped`).
   - Filters inputs to those matching `extract.kind` (`zip`, `cab`, `xlsx`, or `file`), `extract.match` (for `file` and `xlsx`), and `extract.sheets` (for `xlsx`). Workflows with no matching inputs are skipped without creating an empty run.
   - Runs each matching workflow sequentially via `WorkflowRunner.Run()`, stamping the shared `cycleId` and `backupDir` on every row.
4. Writes `<workDir>/cycles/<cycleId>/cycle.json` atomically.

## Verified Archive Backup

If the cycle was not cancelled, each input archive is backed up after all workflows complete:
- **Destination**:
  - Success across all workflows: `<backup.dir>/<yyyy-MM-dd>/<cycleId>/<filename>`
  - Failed in any workflow or file: `<backup.dir>/failed/<yyyy-MM-dd>/<cycleId>/<filename>`
  - Name collisions append ` (2)`, ` (3)`, etc.
- **Verification**: Copies the archive to `<destination>.partial`, computes its SHA-256, and verifies it matches the SHA-256 recorded during analysis. If the file changed after analysis, the `.partial` file is deleted and the original is left untouched with a backup failure.
- **Mode (`backup.mode`)**:
  - `copy` (default): Leaves the original file in place.
  - `move`: Deletes the original file only after the verified copy is atomically renamed into place.
- When `fromInputDir` is true, appends the file key and SHA-256 to `<workDir>/cycles/processed.tsv`.

## Retention and Storage Reporting (`BackupStore`)

- `BackupStore.Prune()`: After each cycle, if `backup.retentionDays >= 1`, deletes `yyyy-MM-dd` subdirectories older than `retentionDays` UTC days under `<backup.dir>` and `<backup.dir>/failed`. Never touches symlinks, non-date folders, today's folder, or `<backup.dir>/sources/` (plug originals). Emits `backup.pruned`.
- `BackupStore.Measure()`: Counts non-`.partial` files and total bytes in `backup.dir`. Reported periodically to `fbmcp-c` by `AgentService` (every 10 minutes by default).
