# Documentation Index

Complete map of all documentation in `fbmcp-w`.

## Top-Level Documents

- [README.md](./README.md) — Overview of `fbmcp-w`, prerequisites, native and managed build/test commands, and release packaging.
- [AGENTS.md](./AGENTS.md) — Mandatory rules for agents modifying code or documentation in this repository, plus layout and build commands.

## Architecture

- [docs/architecture.md](./docs/architecture.md) — Internal architecture of `fbmcp-w`: project dependency graph, startup integrity and licensing lifecycle, pipeline data flow, remote agent loop, audit trail, and NativeAOT packaging.
- [docs/system-architecture.md](./docs/system-architecture.md) — How `fbmcp-w` integrates with `fbme`, `fbmp`, `fbma`, `fbmq`, `fbmdr`, `fbmcp-plugs`, `fbmcp-c`, `fbmcp-l`, `fbmcp-w-mcp`, and `fbmcp-docker`.

## Features

- [docs/features/cli.md](./docs/features/cli.md) — CLI commands, global options, exit codes, and shutdown behavior.
- [docs/features/configuration.md](./docs/features/configuration.md) — Instance (`fbmcp.json`) and workflow (`workflows/<id>.json`) models, layered overrides, `${env:}` references, canonical hashing, and revision history.
- [docs/features/extraction.md](./docs/features/extraction.md) — Archive, plain file, and Excel workbook (`xlsx`) extraction strategies, matching rules, and input guardrails.
- [docs/features/sources.md](./docs/features/sources.md) — External API (`fbma`), database (`fbmq`), and plug sources, cursor leases, `BatchRelay`, and `SourceScheduler`.
- [docs/features/plugs.md](./docs/features/plugs.md) — External plug executable registration, process isolation, protocol v1 JSON contract, original file archiving, and CSV parsing.
- [docs/features/terminals.md](./docs/features/terminals.md) — Terminal identity resolution from machine name, archive name, or archive/sibling files, with encoding detection and missing-value policies.
- [docs/features/derive-and-categories.md](./docs/features/derive-and-categories.md) — Row-level derivations (`derive[]`), safe arithmetic expressions, date differences, per-day category counting, and grouped summaries.
- [docs/features/rules.md](./docs/features/rules.md) — Step-based duration/sequence rules evaluated during runs and condition rules validated for `fbmcp-c`.
- [docs/features/datasets-and-measures.md](./docs/features/datasets-and-measures.md) — Dataset schema metadata, field roles, dashboard presets, and bounded-memory streaming measure aggregation with value sketches.
- [docs/features/segments.md](./docs/features/segments.md) — Binary columnar `FC2` segment encoding, `libzstd` compression, `FBS1` wire framing with CRC32C, retry/deduplication, and `/ingest/runs` reporting.
- [docs/features/cycles-and-backups.md](./docs/features/cycles-and-backups.md) — Scheduled and on-demand archive cycles, `processed.tsv` tracking, SHA-256 verified archive backup (`copy`/`move`), retention pruning, and storage reporting.
- [docs/features/remote-agent.md](./docs/features/remote-agent.md) — `fbmcp serve` remote agent lifecycle, work long-polling, lease renewal, `WorkLedger` idempotency, event streaming, and pull-only config sync.
- [docs/features/workflow-policy.md](./docs/features/workflow-policy.md) — Remote-mode allowlists restricting environment variables, plugins, output/input paths, reporter URLs, API/DB hosts, and secret handling.
- [docs/features/audit-trail.md](./docs/features/audit-trail.md) — Append-only, hash-chained, HMAC-SHA-256 signed NDJSON audit trail, `head.json` truncation guard, verification, export, and shipping.
- [docs/features/sandbox.md](./docs/features/sandbox.md) — Isolated `fbmcp sandbox` execution for `fbmcp-c` with automatic input sniffing, reporter rewriting, and per-line filter explanations.
- [docs/features/native-interop.md](./docs/features/native-interop.md) — Native library loading (`fbme`, `fbmp`, `fbmdr`, `fbma`, `fbmq`), version verification, native attestation, shared contexts, and `libzstd` bindings.
- [docs/features/licensing-and-integrity.md](./docs/features/licensing-and-integrity.md) — Offline `FBM1` Ed25519 licensing, Roslyn integrity generator and `FBMINT001`–`FBMINT003` analyzers, `RuntimeSeal`, and `FBMINT1` binary manifests.
