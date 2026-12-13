# ADR-0049: Durable Metrics Storage

**Status:** Accepted, partially superseded by [ADR-0050](0050-node-specific-metrics.md)
**Date:** 2026-12-11
**Deciders:** bITdevKit maintainers

## Context

Metrics and storage usage dashboards originally retained their accumulated values and history only in the application process. Restarting a host discarded the graphs and totals even when the underlying documents, blobs, and files remained available.

Applications need optional persistence for those measurements without adding database work to request or recording paths. Existing pages must restore retained data automatically. Retention and clearing must stay bounded as the number of stored observations grows.

## Decision

ADR-0050 replaces the single-writer restriction, cache-only dashboard reads, and restart hydration into live accumulators. The two-store schema, annotated entities, bounded asynchronous recording, retention, and generation fence remain accepted. The original decision below records the earlier behavior.

Place provider-independent contracts and background coordination in `Common.Utilities`. Keep the indexed in-memory provider as the default. Add an EF Core provider for SQL Server, PostgreSQL, and SQLite, and a separate native LiteDB provider. Each application owns its store and has one active writer process.

Persist two kinds of records: cumulative checkpoints and original-resolution history. Share exactly two EF tables, `__Metrics_Records` and `__Metrics_State`, across all metric and usage sources. LiteDB uses the managed `metrics` namespace with `records` and `state` collections. Query identities, ordering, generation, and expiration remain scalar fields. Source-owned, versioned JSON holds values and metadata.

Configure EF entities with annotations on the types and properties. `IMetricsDbContext` requires `MetricsRecords` and `MetricsState` sets. Adding those sets discovers the annotated entities. No metrics `OnModelCreating` call or type-configuration class is required. Hosts own schema creation and migrations.

Existing aggregation owners export completed observations through `IMetricsStorageSource`. They keep their bounded recent caches and synchronous read APIs. Recording and page refreshes perform no metrics database I/O. Background capture, persistence, restore, and maintenance use the shared worker infrastructure without a Jobs dependency.

The default flush interval is 10 seconds. Preserve one-second graph samples and the original cadence of typed usage snapshots. A bounded queue includes pending, selected, and retrying writes. On overflow, discard the oldest pending measurements and expose loss. Retrying an uncertain write reuses the same observation identities.

The default retention is seven days from the original observation time. Hide expired records immediately. A worker sweeps indexed candidates in bounded batches every five minutes and uses short continuations while a backlog remains.

On restart, restore checkpoints into normal accumulated totals and merge startup measurements once. Restore the latest retained graph points up to each cache's limit, even after downtime longer than the old display window. Preserve timestamps and show gaps. CPU, memory, process uptime, active HTTP requests, and active work keep their current-process meaning.

The dashboard clear action applies to every registered source and the selected provider. Advance a persistent `Generation`, then reset local state and pending ownership. Reads select the active generation, and writes validate their captured generation and process run atomically. Retired rows can be deleted later. A delayed pre-clear batch cannot recreate cleared data.

## Alternatives considered

- **Synchronous event persistence:** makes request latency and success depend on the metrics backend. Background persistence avoids that dependency.
- **A separate historical dashboard:** leaves the existing graphs and live totals empty after restart. Automatic restoration meets the operational goal.
- **A table for each feature or dimension:** increases schema and migration work. Shared records with indexed headers cover the existing selectors.
- **JSON-only storage:** requires payload inspection to filter and sweep. Scalar headers keep those operations indexed.
- **A timestamp-only clear boundary:** makes delayed writes depend on clock ordering. Generation and run fences identify obsolete writes directly.
- **Coarser durable rollups:** change graph resolution. Batching writes preserves the original observations.
- **Distributed writer coordination:** adds leases and cross-instance aggregation outside the single-application-store scope.

## Consequences

Restarts can retain the existing dashboard experience, and applications can select a provider without changing producers. The schema stays small and portable. Collection and maintenance remain independent of Jobs.

A healthy-backend crash can lose the latest unflushed data. Longer outages can exhaust the bounded queue and discard older pending observations. Retaining millions of full-resolution samples consumes disk or memory proportional to retained data. Qualification must cover each target with real records, native access plans, and operational resource bounds.

Retention expires checkpoint observations. It does not subtract older contributions from a newer cumulative checkpoint. Native process statistics remain current even when accumulated application measurements span restarts.

## References

- [Metrics](../features-metrics.md)
- [Metrics storage contract](../specs/spec-common-metrics-storage.md)
- [Storage usage snapshots](../features-storage-usage.md)
- [Storage usage architecture](0047-storage-usage-snapshots.md)
