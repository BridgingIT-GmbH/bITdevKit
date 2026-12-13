# ADR-0048: File Storage usage snapshots

## Status

Accepted

## Context

File Storage needs the same background inventory and allocation views as documents and blobs. Relational files have separate metadata, contents, and directory relations. A recursive folder query or exact count would increase work with file count. Existing operation metrics cannot describe inventory after a restart.

File provider aliases can share a persisted location. File Monitoring also stores events in the same context, but those events belong to monitoring rather than file inventory. ZIP helper output does not retain pre-compression provenance.

## Decision

Extend the existing snapshot contracts, cache, database gate, history, dashboard, and gauge publisher with `StorageUsageFeature.Files`. Use a dedicated `BackgroundWorkerService` with independent `FileStorage:UsageCollection` and fluent settings. No Jobs dependency or durable snapshot storage is introduced.

Support catalog collection for EF SQL Server and PostgreSQL only. Count files and directories independently, including persisted roots and implicit directory parents. Use scalar file length for payload bytes. Original-before-compression bytes and compression ratio remain unavailable. Collect by physical store and persisted `LocationName`, without folder or subtree breakdowns. Feature totals include unregistered locations.

Group actual database allocation into file metadata, contents, and indexes, and directory rows and indexes. Exclude monitoring tables. Resolve mapped identities and deduplicate provider aliases before collection. Provider and location views retain the shared backing allocation.

Use native file and directory page samples only after separate File Storage scale, I/O, foreground-impact, and contention qualification through one million files. Split one fixed sampling budget between both samples. Unqualified paths retain catalog-only behavior. Do not fall back to table scans, payload reads, or write-maintained aggregate counters.

Preserve partial observations independently with their original times and stale state. Retain the existing bounded process-local history. Gauge tags contain registered providers and registered locations only, never paths.

## Alternatives considered

- Exact counts and sums in a background task increase reads with item count and can contend with foreground work.
- Filesystem traversal requires work proportional to the directory tree and falls outside the initial EF-only scope.
- Aggregate counters on writes add persistence and concurrency requirements to ordinary file operations.
- Reusing document/blob sampling qualification ignores different file metadata widths and independent directory sampling costs.
- Persisting snapshots adds a retention and schema lifecycle outside this change.

## Consequences

The dashboard and exported measurements can reuse existing snapshot behavior. File operations need no extra metrics queries or schema changes.

Catalog counts may be stale. Small or unseen locations remain unknown without sufficient sampling. Physical allocation is shared across locations. Unsupported providers expose no aggregate counts or sizes. Restarting a process clears its observations and history.

## Related decisions

- [Storage usage snapshots](0047-storage-usage-snapshots.md)
- [Shared filesystem infrastructure](0038-shared-filesystem-infrastructure-for-file-storage.md)
