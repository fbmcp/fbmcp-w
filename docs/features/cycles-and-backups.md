# Cycles and backups

A cycle runs every workflow in `workflowsDir` on a set of archives, then moves or copies the archives to the backup folder. The code is `src/Fbmcp.Pipeline/Cycle.cs`.

## Starting a cycle

- `fbmcp cycle -a a.cab -a b.cab` takes the archives given.
- `fbmcp cycle` takes the ready archives in `cycle.inputDir`.
- `fbmcp serve` starts a cycle every `cycle.intervalSec` (at least 10) when `cycle.inputDir` is set, with or without fbmcp-c. Each cycle takes one run slot.

An archive in `cycle.inputDir` is ready when its name matches `cycle.patterns` (default `*.cab`, `*.zip`, case ignored), it was not written in the last `cycle.settleSec` seconds (default 30), and it was not backed up before.

```jsonc
"backup": { "dir": "./backup", "mode": "move" },
"cycle":  { "inputDir": "/data/inbox", "patterns": ["*.cab"], "recursive": false, "settleSec": 30, "intervalSec": 600 }
```

## Steps

1. **Validate all workflows** with the native checks. One invalid workflow stops the cycle before anything is read or moved. Each workflow is recorded as a history revision.
2. **Give each workflow its inputs** (`CycleRunner.InputsFor`). A workflow of kind `xlsx` gets the workbooks (`.xlsx`) with a sheet its `extract.sheets` picks; every other kind gets the inputs that are not workbooks. A workflow with no input gets no run (`cycle.workflow.skipped`): an empty run of a snapshot workflow would replace its data with nothing. A workbook that cannot be opened goes to the `xlsx` workflows, so their runs report the error.
3. **Run each workflow** one after another, as its own run with its own run id, `run.json` and summary. All runs share one `cycle_id`, which is on every row.
4. **Back up each archive**, unless the cycle was cancelled:
   - The destination is `<backup>/<yyyy-MM-dd>/<cycleId>/`, or `<backup>/failed/<yyyy-MM-dd>/<cycleId>/` when the archive failed in any workflow (a file failed, it could not be read, or it had no terminal). Dates are UTC.
   - The archive is copied to `<name>.partial`, and the copy's SHA-256 is compared with the hash recorded when the archive was analyzed. Only then is it renamed. With `mode: move` the original is deleted after that. If the hashes differ, the archive changed during the cycle, so it is left where it is.
   - An existing name gets a suffix: `a (2).cab`.
5. **Write the result** to `<workDir>/cycles/<cycleId>/cycle.json`.

In copy mode the archives stay in the input folder. `<workDir>/cycles/processed.tsv` remembers each backed-up archive (path, size, time, hash) so the next scan skips it.

## Retention and storage

`backup.retentionDays` (optional, 1 to 36500) deletes old backups: after each cycle's backups are made, the day folders
`<backup>/<yyyy-MM-dd>` and `<backup>/failed/<yyyy-MM-dd>` that are more than that many UTC days old are removed with
everything in them (a `backup.pruned` event lists them). Only folders named like a date are touched, never today's, never
anything else in the backup folder. Left out, nothing is ever deleted. Pruning runs only at the end of a cycle that was not
cancelled.

`fbmcp serve` tells fbmcp-c what the backup folder holds (files and bytes, not counting unfinished `.partial` copies)
and the retention, every 10 minutes, as `native.storage` in the agent registration ([remote-agent.md](remote-agent.md)).
The portal's Coverage page shows it. A run of `fbmcp cycle` also prunes, but only a running agent reports.

## Status

| Status | When |
|---|---|
| succeeded | Every run succeeded and every backup worked. |
| partially succeeded | A run was not a full success, or a backup failed. |
| failed | Every run failed. |
| cancelled | Nothing was backed up. |

Audit entries: `cycle.started`, `cycle.workflow.skipped`, `archive.backed_up`, `archive.backup.failed`, `cycle.finished`, plus every run's own entries.

## Limits

- Each workflow reads the archives again. There is no shared extraction between the workflows of a cycle; the archive's SHA-256 is computed only once ([avoided-work.md](../performance/avoided-work.md)).
- Cycle results are in the audit trail, but they are not sent to fbmcp-c as run events. Remote work items start single-workflow runs only.

Related: [cli.md](cli.md), [remote-agent.md](remote-agent.md).
