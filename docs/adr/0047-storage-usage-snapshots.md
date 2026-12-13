# ADR-0047: Collect bounded storage usage snapshots

## Status

Accepted, 2026-12-10.

## Context

Storage operation counters describe traffic but cannot reconstruct inventory, compression savings, or physical database allocation. Repeated exact counts and sums traverse item data as stores grow. Running those queries in a background service does not remove their I/O or locking cost. Persistent metric history is deferred.

## Decision

Add optional usage adapters for SQL Server and PostgreSQL. Read item estimates and feature-owned allocation from database catalogs. Retain original and stored lengths as item metadata, including numeric document fields outside transform envelopes. Write those fields with the existing mutation; do not maintain aggregate counters on the application write path.

Scoped estimation uses a bounded native page sample of scope and numeric lengths. Derive the fraction from relation allocation and a page target, reject truncated/oversized samples, and require minimum coverage. A candidate sampler must pass actual I/O, scale, and contention proofs before its shipped profile advertises scoped support. Catalog-only collection is the fallback. No full item/index aggregate, random sort, payload decoding, or unsupported-provider scan is permitted.

Run independent hosted workers using `BackgroundWorkerService`, without Jobs. Enable by default with a five-minute interval, 30-second startup delay plus jitter, and ten-second per-store timeout. Share one process-local gate per database across both features; skip a busy gate. Suppress ambient transactions and own diagnostics connections. SQL Server scoped reads require an existing suitable row-versioning policy and restored session settings.

Keep immutable observations and bounded history in memory per application process. Preserve old successful fields as stale with their original timestamps. Deduplicate physical stores and client aliases. Retain feature totals independently of scope eviction. Expose cache-only read contracts, dashboard Usage tabs, and optional fixed-name gauges. Export registered summaries; keep container detail out of metrics dimensions.

Blob allocation combines metadata and chunks. Each feature's Dimensions allocation combines value and name tables. Include their indexes once, without double-counting PostgreSQL TOAST. Keep physical allocation distinct from original and stored payload bytes.

SQLite, in-memory, and other providers report unsupported aggregate collection. They retain ordinary storage behavior and per-item lengths. New current-format schemas and records are required; migration and backward compatibility are outside this change.

## Alternatives

Exact recurring counts/sums and complete index scans were rejected because work grows with item count. Aggregate write counters were rejected because they add foreground contention and reconciliation across processes and external writes. Envelope decoding and payload reads were rejected because they make collection expensive. Distributed leadership, shared histories, and durable snapshot storage remain deferred. Unbounded container metric dimensions were rejected because exported series can outlive the local history cap.

## Consequences

Catalog inventory can include expired rows awaiting deletion and stale statistics. Small or unseen scopes can remain unknown. Native page samples have no fixed estimation-error guarantee, and a narrow projection does not prove bounded physical I/O. Failed scale or contention checks keep that scoped path disabled while catalog collection remains usable. Each node has independent history that clears on restart.

See [storage usage reference](../features-storage-usage.md) and the [implementation plan](../../plan/pln-feature-storage-usage-snapshots-1.md).
