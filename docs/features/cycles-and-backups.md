# Cycles and backups

A cycle runs every workflow in `workflowsDir` on a set of archives, then moves or copies the archives to the backup folder.

## Starting a cycle

- `fbmcp cycle -a a.cab -a b.cab` takes the archives given.
- `fbmcp cycle` takes the ready archives in `cycle.inputDir`.
- `fbmcp serve` starts a cycle every `cycle.intervalSec` (at least 10) when `cycle.inputDir` is set, with or without fbmcp-c. Each cycle takes one run slot.

A file in `cycle.inputDir` is ready when its name matches `cycle.patterns` (default `*`, case ignored), its last write is older than `cycle.settleSec` seconds (default 30), it is not recorded as backed up, and it is not a program or a leftover:

- **Programs** are never read: files that start like an executable or a script, and the extensions `.exe`, `.dll`, `.so`, `.dylib`, `.msi`, `.bat`, `.cmd`, `.ps1`, `.sh`, `.app`, `.com`, `.scr`, `.vbs` and `.jar`.
- **Leftovers** are never read: Excel lock files (`~$book.xlsx`), hidden files, `Thumbs.db`, `desktop.ini`, and `.partial`, `.tmp`, `.part` and `.crdownload` files.

Neither is backed up or moved.

```jsonc
"backup": { "dir": "./backup", "mode": "move" },
"cycle":  { "inputDir": "/data/inbox", "patterns": ["*.cab"], "recursive": false, "settleSec": 30, "intervalSec": 600 }
```

## Steps

1. **Validate all workflows** with the native checks. One invalid workflow stops the cycle before anything is read or moved. Each workflow is recorded as a history revision.
2. **Give each workflow its inputs.** Each file is told apart by its first bytes, not its name: `MSCF` is a CAB, `PK` a ZIP (a workbook when named `.xlsx` or `.xlsm`), anything else a plain file. A file that cannot be opened is judged by its name.
   - `cab`, `cabWithZip` and `cabWithCab` workflows get the CABs; `zip` and `zipWithCab` the ZIPs.
   - `xlsx` workflows get the workbooks with a sheet their `extract.sheets` picks. A workbook that cannot be opened still goes to them, so their runs report the error.
   - `file` workflows get the plain files. For `file` and `xlsx`, `extract.match` narrows the input by `globs` and `extensions`.
   - A workflow with a source gets no run: it is read on its own schedule ([sources.md](sources.md)).
   - A workflow with no input gets no run: it would have nothing to read.
3. **Run each workflow** one after another, with its own run id, `run.json` and summary. All runs share one `cycle_id`, which is on every row.
4. **Back up each archive**, unless the cycle is cancelled.
   - The destination is `<backup>/<yyyy-MM-dd>/<cycleId>/`, or `<backup>/failed/<yyyy-MM-dd>/<cycleId>/` when the archive failed in any workflow. Dates are UTC.
   - The archive is copied to `<name>.partial`, and the copy's SHA-256 is compared with the hash recorded when the archive is analyzed. Only then is it renamed. With `mode: move` the original is deleted after that. If the hashes differ, the archive changed during the cycle and is left where it is.
   - An existing name gets a suffix: `a (2).cab`.
5. **Write the result** to `<workDir>/cycles/<cycleId>/cycle.json`.

In copy mode the archives stay in the input folder. `<workDir>/cycles/processed.tsv` remembers each backed-up archive so the next scan skips it.

## Retention

`backup.retentionDays` (1 to 36500) deletes old backups after each cycle's backups are made: day folders more than that many UTC days old are removed with everything in them. Only folders named like a date are touched, never today's, never anything else in the backup folder. Left out, nothing is deleted. Pruning runs at the end of a cycle that is not cancelled.

The original files of plugs, in `<backup.dir>/sources/`, are never deleted ([plugs.md](plugs.md)).

`fbmcp serve` tells fbmcp-c what the backup folder holds and the retention every 10 minutes, so the portal's Coverage page shows it.

## Status

| Status | When |
|---|---|
| succeeded | Every run succeeded and every backup worked. |
| partially succeeded | A run is not a full success, or a backup fails. |
| failed | Every run failed. |
| cancelled | No archive is backed up. |

Each workflow reads the archives again; there is no shared extraction between the workflows of a cycle. The archive's SHA-256 is computed only once.

Related: [cli.md](cli.md), [remote-agent.md](remote-agent.md).
