---
goal: 'Implement bounded background usage snapshots for Document Storage and Blob Storage'
version: '1.0'
date_created: '2026-12-10'
last_updated: '2026-12-10'
owner: 'bITdevKit maintainers'
status: 'Completed'
tags: [feature, storage, documents, blobs, metrics, dashboard, performance]
---

# Introduction

![Status: Completed](https://img.shields.io/badge/status-Completed-green)

Add interval-based storage usage collection for SQL Server and PostgreSQL. Capture estimated item counts, original and stored payload bytes, compression ratios, and database-reported physical sizes. Expose container, document-type, client, and feature views through cached snapshots and dedicated dashboard Usage tabs.

Collection must protect ordinary storage operations as item counts grow. Prefer database catalogs and bounded metadata samples. Publish partial or stale measurements instead of falling back to complete scans. Keep current values and history in each application process. Persistent metric history is deferred.

This plan records the agreed design and completed implementation. Completion dates reflect the executed checks. SQL Server 2022 and PostgreSQL 16 passed the normal and wide-metadata scale gates through one million items per feature; their scoped profiles are enabled with runtime fallback. Detailed execution evidence is under `artifacts/storage-usage/summary.json`.

## 1. Requirements & Constraints

### Agreed behavior

- **REQ-001**: Implement usage snapshots for Blob Storage and Document Storage. File Storage usage collection is outside this version.
- **REQ-002**: Report estimated item count, original payload bytes, stored payload bytes, compression ratio, and bytes saved per physical blob container and document type. Associate registered named clients with their corresponding physical scopes.
- **REQ-003**: Report client summaries and overall totals for each feature. Deduplicate overlapping client registrations before calculating totals. A client alias does not create another copy of the stored data.
- **REQ-004**: Maintain original and stored byte lengths as item metadata. Document lengths must be numeric persistence fields outside the encoded transform envelope. Supported relational collectors and metadata-only projections access both lengths without downloading or decoding payloads. Other providers propagate the fields through their existing metadata responses without an additional payload read to calculate sizes. Do not redesign unrelated provider I/O contracts in this version.
- **REQ-005**: Write size fields in the existing item mutation. Preserve them on properties-only, Dimensions-only, and expiration-only updates. Cover single writes, batches, overwrites, conditional mutations, and rollback paths. Do not maintain aggregate counters on the application write path.
- **REQ-006**: Use final stored payload length as the compressed-size measurement. Neglect encryption overhead. Do not add a separate pre-encryption size measurement or read payloads again to calculate sizes.
- **REQ-007**: Calculate physical feature footprint using provider system metadata. Include feature-owned tables and indexes. Keep physical database allocation separate from original and stored payload-byte measurements.
- **REQ-008**: Publish one blob-data physical-size metric containing blob metadata and chunks together. Publish one dimensions physical-size metric per feature containing dimension values and dimension-name tables together. Document-data physical size contains the document table. Feature physical total is data plus dimensions, with no object counted twice.
- **REQ-009**: Support aggregate usage collection initially on SQL Server and PostgreSQL. SQLite and in-memory providers advertise no aggregate count or size collection capability. Other providers remain unsupported until they implement and prove the same contract.
- **REQ-010**: Make collection enabled state, interval, startup delay, and per-store timeout configurable through appsettings and fluent builders, independently for documents and blobs.
- **REQ-011**: Enable collection by default. Default interval is five minutes. Default startup delay is 30 seconds. Default collection-attempt timeout is 10 seconds per physical store.
- **REQ-012**: Run collection in hosted background workers using `BackgroundWorkerService`. Do not depend on Jobs or legacy JobScheduling. Usage collection has its own enablement and schedule, independent of retention maintenance.
- **REQ-013**: Each application instance collects independently and keeps its own snapshots and history. Stagger schedules. Do not introduce distributed leadership, shared snapshot storage, or cross-node history aggregation in this version.
- **REQ-014**: Counts need not be real time. Snapshots may differ from current data. Catalog row estimates count physically stored records and can include logically expired items awaiting deletion. Do not present these as the visible-record semantics of `IDocumentStoreClient<T>.CountAsync`.
- **REQ-015**: Small or unobserved scopes may have unknown measurements. Never turn insufficient sampling, unsupported collection, or a failed attempt into a measured zero. Complete discovery of every container is not required.
- **REQ-016**: If scoped collection cannot meet the work or blocking policy, return available catalog totals. Preserve previously successful scoped values as explicitly stale, or report unavailable when none exist. Do not enable database-wide settings or start complete scans as a fallback.
- **REQ-017**: Retain 24 hours of usage history by default. Make retention configurable. Apply a hard sample-count limit per scope so short intervals cannot create unbounded memory use.
- **REQ-018**: Default maximum tracked scope histories is 1,000 per feature per application instance. Make this limit configurable. Evict least recently observed scope histories first. Mark capped breakdowns partial. Independently collected feature totals must remain available.
- **REQ-019**: Add a Usage tab beside Explorer and Diagnostics on both storage dashboards. Show scope estimates, original and stored sizes, compression ratios, history, grouped physical database sizes, last capture time, and collection status.
- **REQ-020**: Export feature, registered-client, and registered-document-type summaries through optional `IMetricsService`. Keep container detail in typed usage snapshots and dashboard views. Do not export container names as metric dimensions.
- **REQ-021**: Store snapshots and history in memory only. Existing `IMetricsService` publishes .NET measurements and is not a durable inventory store. The usage collector must work when metrics export is not registered.
- **REQ-022**: No backward compatibility, data migration, legacy-size fallback, or historical backfill is required for the new size metadata. Update fresh-schema definitions and current-format provider records. Do not add migration scripts.

### Resource, safety, and architecture constraints

- **CON-001**: Target at least 1,000,000 items per feature. Background execution alone does not satisfy this requirement. Prove bounded collection work and foreground impact with concurrent read and write traffic.
- **CON-002**: Do not run complete item-table or complete item-index aggregates for collection. Prohibit full `COUNT`, `SUM`, `GROUP BY`, or `DISTINCT` traversal of item data, even if an index could cover it. Reading catalogs and native page samples is allowed. A sample may incidentally contain every row of a tiny table, but the collector must not request a full traversal.
- **CON-003**: Sampling work must target a fixed number of pages, not an unchanged percentage of a growing table. A row limit and a command timeout alone do not prove bounded database work. Inspect actual plans and reads before advertising scoped collection capability.
- **CON-004**: Project only scope identity and scalar byte lengths. Do not select item keys, application Properties, Dimensions values, transform envelopes, payload columns, or chunk contents. Page sampling can read base pages containing inline content. Do not claim that a narrow projection guarantees an index-only physical access path.
- **CON-005**: Do not hold a transaction or snapshot across an entire refresh cycle, across waits, or across multiple stores. Permit short provider-local read transactions. Do not block normal mutations with shared data locks. Schema-lock contention and database maintenance remain possible, so enforce a short lock timeout and skip contested work.
- **CON-006**: Do not depend on `NOLOCK`, `READPAST`, or forced database configuration changes to claim safe collection. SQL Server scoped sampling requires an existing suitable row-versioned read policy and a passing provider proof. Without it, return catalog-only measurements. PostgreSQL uses short read-only MVCC statements.
- **CON-007**: Use a new scoped context and owned connection for diagnostics. Suppress ambient application transactions. Restore modified SQL Server session settings before returning a pooled connection. If restoration fails, discard that connection rather than leak collection settings into application operations.
- **CON-008**: Allow only one active collection per physical database per process, shared across the document and blob workers. If the gate is busy, skip that attempt without queueing database work. Do not retry failed collection commands in a tight loop or inherit item-operation retry behaviors.
- **CON-009**: Bind configuration at service registration. Apply defaults, then the feature's appsettings subsection, then fluent overrides. Fluent values win. Runtime configuration reload is outside this version. Invalid durations or limits fail configuration validation before collection starts.
- **CON-010**: Build and test commands run sequentially in the worktree. Preserve unrelated changes. No NuGet package additions or version updates are needed. Resolve framework and SDK settings from repository files; the current SDK is `10.0.404`, runtime target is .NET 10, and language version is `latest`.
- **SEC-001**: Usage routes inherit dashboard authorization and configured route prefixes. GET routes read cached snapshots only. No dashboard refresh, filter, or tab navigation may cause database collection.
- **SEC-002**: Never expose connection strings, credentials, raw backend exceptions, server endpoints, document payloads, or item keys through snapshots, metrics, logs, or diagnostics. Represent physical stores using opaque identifiers. Resolve selectors against registered clients.
- **SEC-003**: Derive SQL object identifiers from trusted EF model metadata and resolved catalog object IDs. Quote identifiers with provider rules. Parameterize values. Do not accept table, schema, column, sampling SQL, or database names from dashboard requests.
- **GUD-001**: Follow `AGENTS.md`, `.github/copilot-instructions.md`, and `.editorconfig`. Added or modified top-level classes are public. Audit declaring classes of edited members, exposed signature types, XML documentation, and examples. Replace edited internal class or property declarations as required by repository guidance.
- **GUD-002**: Use xUnit, Shouldly, NSubstitute, and existing clocks and fixtures. Follow Arrange-Act-Assert and name the system under test `sut`. Use fictional models such as `Invoice` and fictional containers such as `invoices` in documentation and captures.
- **PAT-001**: Put contracts, options, orchestration, estimates, and in-memory state in `Application.Storage`. Put database identification, catalog SQL, and sampling in `Infrastructure.EntityFramework`. Put routes, DTOs, and pages in `Presentation.Web.Storage`. Domain requires no changes.
- **PAT-002**: Reuse `Result<T>`, `TimeProvider`, `BackgroundWorkerService`, `AddBackgroundWorker`, storage descriptors and registrations, the shared dashboard refresher, route helpers, and the existing metrics meter. Do not reconstruct inventory from operation counters.

### Configuration contract

Add shared `StorageUsageCollectionOptions` and `StorageUsageCollectionOptionsBuilder`. Expose the feature-specific values through `DocumentStorageOptions.UsageCollection` and `BlobStorageOptions.UsageCollection`. Add `WithUsageCollection(Action<StorageUsageCollectionOptionsBuilder>)` to both existing storage builders.

The first six defaults below were agreed during the interview. The remaining values are explicit engineering defaults for autonomous implementation. They are conservative starting limits, not measured performance claims. Failed proof gates disable scoped collection for the affected provider path instead of silently loosening the limits.

| Identifier | Option | Default | Validation and meaning |
| --- | --- | --- | --- |
| CFG-001 | `Enabled` | `true` | Effective only when the storage feature is enabled and at least one registered adapter supports usage collection. |
| CFG-002 | `Interval` | `00:05:00` | Greater than zero. Wait this duration after a completed or skipped cycle. No overlapping cycles or catch-up queue. |
| CFG-003 | `StartupDelay` | `00:00:30` | Nonnegative. Begins after the host-started signal. |
| CFG-004 | `CollectionTimeout` | `00:00:10` | Greater than zero. One linked deadline covers context acquisition, catalog reads, and sampling for one unique physical feature store. |
| CFG-005 | `HistoryRetention` | `1.00:00:00` | Greater than zero. Upper age bound for retained samples. Shorter history is possible when a capacity limit is reached. |
| CFG-006 | `MaxScopesPerFeature` | `1000` | Positive. Shared across all stores for one feature in one process. Client aliases do not consume additional history slots. |
| CFG-007 | `MaxSamplesPerScope` | `512` | Positive. Apply to scope histories and feature-total histories. Evict oldest points first. At the default interval, 24 hours needs approximately 288 points. |
| CFG-008 | `TargetSamplePages` | `32` | Positive. A sampling target, not a guaranteed native-sampler page count. Derive a fresh sampling fraction from current base-relation allocation. |
| CFG-009 | `MaxSampleRows` | `4096` | Positive. Fetch at most this value plus one sentinel row. Discard a truncated sample instead of estimating from its biased prefix. |
| CFG-010 | `MaxSampleMetadataBytes` | `2097152` | Positive. Maximum retained sample metadata bytes per attempt. On overflow, discard scoped estimates and keep catalog results. |
| CFG-011 | `MinimumScopeSampleCount` | `8` | Between one and `MaxSampleRows`. Below this count, scope estimates are unknown. |
| CFG-012 | `LockTimeout` | `00:00:00.100` | Greater than zero and at most `CollectionTimeout`. Skip lock-contested statements. |
| CFG-013 | `StartupJitter` | `00:00:10` | Nonnegative. Add a random offset from zero through this value to the configured startup delay. Nominal startup delay remains 30 seconds. |
| CFG-014 | `MaxSamplePercent` | `50` | Greater than zero and less than 100. Caps the native sampling percentage so small relations do not cause an intentional full sample. |

Bind `DocumentStorage:UsageCollection` and `BlobStorage:UsageCollection`. Every option above must have a matching fluent builder method. Use the same names in appsettings and API documentation. The sample below describes the new configuration, not existing configuration behavior:

```json
{
  "DocumentStorage": {
    "UsageCollection": {
      "Enabled": true,
      "Interval": "00:05:00",
      "StartupDelay": "00:00:30",
      "CollectionTimeout": "00:00:10",
      "HistoryRetention": "1.00:00:00",
      "MaxScopesPerFeature": 1000,
      "MaxSamplesPerScope": 512
    }
  },
  "BlobStorage": {
    "UsageCollection": {
      "Enabled": true,
      "Interval": "00:05:00",
      "StartupDelay": "00:00:30",
      "CollectionTimeout": "00:00:10"
    }
  }
}
```

```csharp
services.AddDocumentStorage(configuration: configuration)
	.WithUsageCollection(options => options
		.Enabled(true)
		.Interval(TimeSpan.FromMinutes(5))
		.StartupDelay(TimeSpan.FromSeconds(30))
		.CollectionTimeout(TimeSpan.FromSeconds(10)));

services.AddBlobStorage(configuration: configuration)
	.WithUsageCollection(options => options.Enabled(false));
```

### Item metadata and physical-size contract

| Identifier | Existing model | Required change |
| --- | --- | --- |
| SIZ-001 | `DocumentInfo` | Keep `ContentLength` as original serialized bytes. Add `StoredContentLength`. Both are actual item metadata, including on list and metadata-only update results. Stop returning zero merely because an operation did not deserialize content. |
| SIZ-002 | `StoredDocument`, `StoredDocumentWrite`, `StorageDocument` | Add nonnegative `ContentLength` and `StoredContentLength` scalar values. EF maps them to numeric columns. Compute them before and after the transform pipeline. Validate stored content length and preserve current integrity checks. |
| SIZ-003 | `BlobInfo` | Add explicit `OriginalLength` and `StoredLength`. Preserve existing `Length` behavior through decorators. New fields keep the same meanings through upload, download, get-properties, list, copying, and cloning. |
| SIZ-004 | `StoredBlobUpload`, `StoredBlobInfo`, `StorageBlob` | Carry optional original length on the write boundary. Persist original length as a scalar. Existing stored `Length` remains the actual persisted payload length. For untransformed streams, derive original length from bytes consumed by the existing write, not from `Stream.Length`. |
| SIZ-005 | Blob transform metadata | Add reserved `bdk_original_length` state initialized by the first transforming decorator after it consumes the original stream. Inner decorators preserve it. `BlobStoredModelMapper.ToStored` carries that value to the provider. Do not infer the original length from intermediate compression or encryption lengths. |
| SIZ-006 | Document transform envelope | Scalar sizes are authoritative for collection. Retain the transform envelope for transform and integrity information. If its redundant lengths remain, cross-check them against the scalar fields. Do not add envelope decoding as a collector or legacy-record fallback. |

SQLite and in-memory remain ordinary storage providers. Their exclusion concerns aggregate usage collection, not removal of existing item APIs or per-item size metadata.

| Identifier | Feature | Physical-size output | Included objects |
| --- | --- | --- | --- |
| PHY-001 | Blobs | `DataBytes` | Mapped `StorageBlob` and `StorageBlobChunk` tables and their indexes. |
| PHY-002 | Blobs | `DimensionsBytes` | Mapped `StorageBlobDimension` and `StorageBlobDimensionName` tables and their indexes. |
| PHY-003 | Documents | `DataBytes` | Mapped `StorageDocument` table and its indexes. |
| PHY-004 | Documents | `DimensionsBytes` | Mapped `StorageDocumentDimension` and `StorageDocumentDimensionName` tables and their indexes. |
| PHY-005 | Both | `TotalBytes` | `DataBytes + DimensionsBytes` when both groups are available for the observation. Otherwise unknown, with an available subtotal and partial status. |

Resolve actual schemas, table names, indexes, and partition objects from EF mappings and catalogs. Do not hardcode the default `__Storage_*` table names in collection SQL. Exclude unrelated feature tables, database-wide transaction logs, backups, and unused space outside these objects. Physical space is provider-reported allocation, not the sum of payload sizes or an exact per-container allocation.

### Snapshot, sampling, and aggregation contract

- **SNP-001**: Add immutable `StorageUsageSnapshot`, `StorageUsageScopeSnapshot`, `StorageUsageObservation`, `StorageUsagePhysicalSize`, and `StorageUsageCapabilities` records. Add `StorageUsageFeature` with `Blobs` and `Documents` values. Expose nullable numeric measurements and explicit measurement quality. Use `double` for estimated counts and payload bytes and `long` for database-reported physical bytes. Require finite, nonnegative counts, original bytes, stored bytes, and physical bytes. Derived `BytesSaved` can be negative as specified in SNP-008.
- **SNP-002**: Represent value quality as `Unknown`, `Estimated`, or `DatabaseReported`. Represent lifecycle state separately as `Pending`, `Available`, `Partial`, `Stale`, `Disabled`, `Unsupported`, or `Failed`. Include attempted time, value capture time, collection start/end, last successful capture, sampled row count, scope sample count, and a safe reason code. A current catalog result must not make an older scoped value appear freshly captured.
- **SNP-003**: Distinguish `DatabaseKey`, `PhysicalStoreKey`, and `ScopeKey`. The database key controls process-local concurrency. The physical-store key identifies a feature's mapped item-table set in a database. Scope key adds the exact container or stable document type. Keep a separate registration-to-scope alias map.
- **SNP-004**: Derive opaque keys from provider identity, canonical endpoint/database identity, and resolved mapped object identities. Never use client name or `TContext` CLR type alone as a physical identity. Add optional `PhysicalStoreId` on shared `EntityFrameworkStorageUsageOptions` for deployments whose connection aliases obscure a common database. Expose it through a trailing optional `usageConfigure` callback on the EF client registration methods. Reject overrides that merge conflicting database identities or incompatible mapped table sets. Unknown identity makes the affected aggregate partial instead of knowingly counting duplicate storage.
- **SNP-005**: Read the full item count estimate from the primary item relation only. Never count blob chunks or Dimensions rows as items. SQL Server uses the heap or clustered index row estimate, excluding secondary-index row counts. PostgreSQL uses catalog row estimates. Treat an unknown catalog estimate as unknown, not zero. Do not force `ANALYZE` or `UPDATE STATISTICS` during application collection.
- **SNP-006**: Sample the primary item relation once per unique physical feature store, before scope filtering. Group the bounded sample in memory by exact container or document type. Known registered document types and previously observed containers can remain visible as unknown even when absent from the sample. Do not call existing full container enumeration or visible-document count APIs to fill sample gaps.
- **SNP-007**: Let `N` be the positive catalog item estimate, `M` the number of records in a complete accepted sample, and `n_s` the sample count for scope `s`. Estimate scope count as `N * n_s / M`. Estimate original and stored scope bytes as `N * sum(sample scope bytes) / M`. Estimate feature payload bytes with the same formula over all sampled records. Require `M >= MinimumScopeSampleCount`, `n_s >= MinimumScopeSampleCount` for scoped estimates, and a usable catalog estimate. Inconsistent, truncated, or too-small samples produce unknown estimates. These formulas are estimates without a fixed error guarantee.
- **SNP-008**: Compute `CompressionRatio = StoredBytes / OriginalBytes` and `BytesSaved = OriginalBytes - StoredBytes` from the same observation. Ratio is unknown for zero or unknown original bytes. Ratios above one and negative bytes saved are valid. Do not average per-item ratios, clamp expansion to zero, or use physical allocation as compressed payload bytes.
- **SNP-009**: Sum each physical source once for feature totals. Client aliases reference the same measurements and do not duplicate history. For a registered document type present in several distinct stores, sum those distinct stores once for its registered-type summary. Do not create type metric series from unregistered values observed in the database.
- **SNP-010**: Preserve independently collected catalog totals when scope histories are capped. Do not sum a capped or incompletely sampled scope list and label it the overall feature total. Overall payload estimates use the complete accepted sample, including scopes omitted from history. Expose available subtotal and partial status when an overall source is unknown. Unobserved containers cannot be enumerated or assigned a measured zero by this method.
- **SNP-011**: Publish a completed feature view atomically. Define `IStorageUsageSnapshotService.GetSnapshot(StorageUsageFeature feature, string clientId = null, string scope = null)` and `GetHistory(StorageUsageHistoryQuery query)` as cache-only reads. `StorageUsageSnapshotService.Publish(StorageUsageSnapshot snapshot)` is the coordinator's publication operation and is not part of the read interface. Read APIs return immutable detached views and never trigger collection. Preserve successful values with original timestamps through failures. Clear freshness when a measurement source is no longer available. There is no cross-node aggregation or claim that all measurements represent the same database instant.
- **SNP-012**: Histories use both age and point-count limits. Keep feature totals outside the scope-count eviction budget, but apply their point-count and age limits. Count a scope as observed only when present in an accepted sample. Evict scopes ordered by last observed time, then scope key for deterministic ties. Record cap/eviction status. Do not retain duplicate history for client aliases.

### Provider and metrics contracts

- **DBP-001**: Add `IStorageUsageProvider.DescribeAsync` and `CaptureAsync`, returning `Result<T>` contracts from Application Storage. Description exposes supported measurements, opaque identities, and registered scope bindings. Capture exposes catalog observations and a bounded raw metadata sample. Unsupported adapters must not perform database work. Do not add methods to existing item-count APIs to implement this service.
- **DBP-002**: Implement `EntityFrameworkStorageUsageProvider<TContext>` with provider-owned scoped contexts and engine-specific readers. Register one adapter per distinct context registration and merge the feature/client bindings. Select only SQL Server and PostgreSQL readers. Runtime capability state can be narrower than the provider's general storage capabilities.
- **DBP-003**: SQL Server catalog collection uses `sys.dm_db_partition_stats` with catalog object/index metadata. Use base-index row counts for items and all relevant used-page counts multiplied by 8,192 for physical bytes. Sum all partitions once. Do not add reserved-page counts to used-page counts. Missing catalog permissions return unavailable measurements, without privilege grants.
- **DBP-004**: PostgreSQL catalog collection uses `pg_class` row estimates and `pg_total_relation_size` for physical footprint. Include leaf partitions where applicable. Do not count indexes or TOAST twice when the size function already includes them. Missing or never-analyzed row estimates remain unknown. Object/file metadata queries may scale with partition count, which is separate from item count.
- **DBP-005**: Candidate scoped readers use native page-level `TABLESAMPLE SYSTEM` with a fraction derived from current base-relation allocation and `TargetSamplePages`, capped by `MaxSamplePercent`. Read at most `MaxSampleRows + 1` projected records and enforce the metadata-byte budget. Reject overflow samples instead of using a prefix. Reject unsupported relation layouts. Never substitute PostgreSQL `BERNOULLI`, `ORDER BY RANDOM()`, `ORDER BY NEWID()`, hash-filter full scans, unbounded offsets, or complete counts for sampling.
- **DBP-006**: The candidate sampler is not a constant-cost guarantee. TASK-013 and TASK-026 must prove actual I/O and blocking behavior. If native sampling, projection, relation layout, isolation, or permissions cannot meet the limits, advertise catalog-only capability for that path. Proof artifacts are acceptance evidence, not a production dependency. Runtime capabilities use the shipped verified engine profile and current database conditions, never files from `artifacts/`. Do not claim that adding numeric size columns makes exact aggregation constant time.
- **MET-001**: Add optional observable-gauge registration to `IMetricsService`; keep existing `SetGauge(string, long)` behavior intact. Register fixed instrument names once and return measurements read from the snapshot cache. Observers must not open scopes, query a provider, or block on collection.
- **MET-002**: Use `blobstorage_usage_*` and `document.usage.*` instrument families. Export item count, original bytes, stored bytes, compression ratio, physical data bytes, physical dimensions bytes, physical total bytes, and snapshot age. Count unit is `{item}`, byte unit is `By`, age unit is `s`, and ratio is dimensionless. Physical-size instruments use `scope_kind=feature` only. A selected client's dashboard may show its backing feature-store footprint labeled as shared physical storage, never as that client's exclusive allocation.
- **MET-003**: Allowed tags are `scope_kind` with values `feature`, `client`, or `document_type`; registered `client`; registered `document.type`; and bounded `quality` or `state` values. No container, item key, process-generated scope identifier, connection identity, or run identifier may become a tag or instrument-name component. Emit absent measurements as absent, not zero. Old values retain explicit age/state.
- **MET-004**: The current general metrics snapshot listener discards tags. Pass tags into its measurement handler and, for the new usage gauge families, admit only `scope_kind=feature` to its feature overview. Do not overwrite that overview with the last client/type gauge observation or add overlapping gauges together. Export all permitted observations to external meter listeners. Detailed storage views read typed snapshots directly.

Fixed metric suffixes are `items`, `original_bytes`, `stored_bytes`, `bytes_saved`, `compression_ratio`, `physical_data_bytes`, `physical_dimensions_bytes`, `physical_total_bytes`, and `snapshot_age_seconds`. Prefix each suffix with `blobstorage_usage_` for blobs or `document.usage.` for documents. Derive a summary's age from its oldest retained numeric observation, not its most recent failed collection attempt. Do not include registration or container names in instrument names.

## 2. Implementation Steps

Phase prerequisites apply to every task in that phase. A task may run independently only after its declared dependencies and only if its files do not overlap another active task. Shared-file mutations are sequential. All build and test commands are sequential in the worktree. Each implementation task adds or updates the unit/mapping tests for its own behavior. References to a broader TEST identifier require that task's covered behavior; Phase 8 closes the full cross-layer criteria. Dates remain blank until implementation and its named verification pass.

### Implementation Phase 1

- GOAL-001: Establish the baseline and define shared contracts, configuration, and estimator semantics. Dependencies: none. Completion: TASK-001 through TASK-004 complete; TEST-001 through TEST-004 pass; no provider advertises scoped usage collection yet.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-001 | Inspect `git status --porcelain`, `global.json`, `Directory.Build.props`, `.github/copilot-instructions.md`, and `.editorconfig`. Run the existing Storage-focused unit suites and metrics unit suite sequentially. Record commit, runtime versions, commands, results, and unrelated failures in `artifacts/storage-usage/baseline.json`. Do not repair unrelated failures. Verify TEST-001. | Yes | 2026-12-10 |
| TASK-002 | Depends: TASK-001. Add `src/Application.Storage/Usage/StorageUsageModels.cs`, `StorageUsageCapabilities.cs`, `IStorageUsageProvider.cs`, and `IStorageUsageSnapshotService.cs`. Define SNP-001 through SNP-005 and DBP-001, including field-level quality, timestamps, identity, registration aliases, physical-size groups, and nullable unavailable values. Use public immutable records and documented public interfaces. Add `tests/Application.UnitTests/Storage/Usage/StorageUsageContractTests.cs`. Verify TEST-002. | Yes | 2026-12-10 |
| TASK-003 | Depends: TASK-001. Add `src/Application.Storage/Usage/StorageUsageCollectionOptions.cs` and `StorageUsageCollectionOptionsBuilder.cs`. Add independent `UsageCollection` settings to `Documents/DocumentStorageOptions.cs` and `Blobs/BlobStorageOptions.cs`, and `WithUsageCollection` methods to `Documents/DocumentStorageBuilderContext.cs` and `Blobs/BlobStorageBuilderContext.cs`. In the two storage service-registration files, bind only the new feature subsection before fluent configuration and validate CFG-001 through CFG-014. Add `tests/Application.UnitTests/Storage/Usage/StorageUsageConfigurationTests.cs`. Do not change unrelated storage option binding. Verify TEST-003. | Yes | 2026-12-10 |
| TASK-004 | Depends: TASK-002 and TASK-003. Add `src/Application.Storage/Usage/StorageUsageEstimator.cs` implementing SNP-006 through SNP-010. Accept only complete bounded samples and produce null values for insufficient coverage. Add deterministic tests for uneven scope distribution, skewed payload sizes, zero denominators, compression expansion, sample overflow, stale catalog estimates, unknown scopes, and client alias deduplication in `tests/Application.UnitTests/Storage/Usage/StorageUsageEstimatorTests.cs`. Verify TEST-004. | Yes | 2026-12-10 |

### Implementation Phase 2

- GOAL-002: Persist and expose actual item lengths without payload reads or migration logic. Dependencies: Phase 1. Completion: TASK-005 through TASK-009 complete; TEST-005 through TEST-008 pass on the corresponding available provider fixtures; unsupported aggregate providers still advertise no usage capability.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-005 | Update `src/Application.Storage/Documents/Models/DocumentModels.cs`, `Documents/DocumentStoreClient.cs`, `Documents/InMemory/DocumentEntity.cs`, `InMemoryDocumentStoreContext.cs`, and `InMemoryDocumentStoreProvider.cs` for SIZ-001, SIZ-002, and SIZ-006. Compute `ContentLength` and `StoredContentLength` in `PrepareWriteAsync` at serialization/transform boundaries; propagate through single and bulk writes and `DeserializeAsync` mappings. In `src/Infrastructure.EntityFramework/Storage/Documents/Entities/StorageDocument.cs` add the numeric columns. Update `EntityFrameworkDocumentStoreProvider.cs`, its `.Filter.cs`, and `.Dimensions.cs` mappings, projections, batch writes, clones, and metadata-update results. Validate lengths against available bytes and preserve hashes, ETags, atomicity, and envelope integrity checks. Do not substitute zero for unknown old metadata or decode old envelopes to repair it. Verify TEST-005. | Yes | 2026-12-10 |
| TASK-006 | Update `src/Application.Storage/Blobs/Models/BlobInfo.cs`, `StoredBlobModels.cs`, `BlobStoredModelMapper.cs`, `Behaviors/BlobBehaviorTransform.cs`, `CompressionBlobStoreClientBehavior.cs`, and `EncryptionBlobStoreClientBehavior.cs` for SIZ-003 through SIZ-005. Add `OriginalLengthKey` for reserved `bdk_original_length`, preserve it through both transform orders, and map to provider writes. Update `Blobs/InMemory/InMemoryBlobEntry.cs`, `InMemoryBlobStoreProvider.cs`, and `InMemoryBlobStoreContext.cs`. Add `OriginalLength` to `src/Infrastructure.EntityFramework/Storage/Blobs/Entities/StorageBlob.cs` and update `EntityFrameworkBlobStoreProvider.cs` clones, writes, reads, batch projections, snapshots, rollback restoration, and metadata-only paths. Preserve existing stored `Length`. Never add a second read of a non-seekable input stream. Verify TEST-006. | Yes | 2026-12-10 |
| TASK-007 | Depends: TASK-005. Update document length persistence and `Map`/`ToInfo` conversions in `src/Infrastructure.Azure.Storage/Documents/AzureBlobDocumentStoreProvider.cs`, `AzureTableDocumentStoreProvider.cs`, `src/Infrastructure.Azure.Cosmos/Storage/Documents/CosmosStorageDocument.cs`, `CosmosDocumentStoreProvider.cs`, and `src/Infrastructure.LiteDB/Storage/Documents/LiteDbDocumentStoreProvider.cs`. Azure metadata uses reserved `bdk_original_length` and `bdk_stored_length` values outside the transform envelope; native record providers use numeric fields. Preserve lengths on every properties-only or expiration-only mutation. Keep aggregate collection unsupported on these providers. Verify TEST-007. | Yes | 2026-12-10 |
| TASK-008 | Depends: TASK-005 and TASK-006. Update `src/Infrastructure.Azure.Storage/Blobs/AzureBlobStoreProvider.cs`, `src/Infrastructure.FileSystem/Internal/FileSystemStore.cs`, `src/Infrastructure.FileSystem/Blobs/FileSystemBlobStoreProvider.cs`, and `src/Infrastructure.FileSystem/Documents/FileSystemDocumentStoreProvider.cs` to preserve the new lengths through current-format manifests, metadata updates, recovery records, and `ToInfo` mappings. Maintain provider-owned transform metadata separately from user Properties. Keep collection unsupported. No format backfill or legacy dual reader is required. Verify TEST-007. | Yes | 2026-12-10 |
| TASK-009 | Depends: TASK-005 through TASK-008. Add `tests/Shared/Storage/StorageSizeMetadataContractTests.cs` and integrate it with existing document/blob provider contract fixtures. Cover empty, plain, compressed, encrypted, combined-transform, non-seekable, batch, overwrite, conditional-failure, property-update, Dimensions-update, expiration-update, and delete/recreate cases. Assert metadata-only results retain correct lengths and execute without loading payload columns. Refresh fresh-schema tests for SQL Server, PostgreSQL, and SQLite. Update test fixtures and object initializers exposed by the new contracts. Verify TEST-005 through TEST-008. | Yes | 2026-12-10 |

### Implementation Phase 3

- GOAL-003: Implement provider catalog readers and prove bounded scoped sampling. Dependencies: Phase 2. Completion: TASK-010 through TASK-014 complete; TEST-009 through TEST-012 pass for advertised paths; proof artifacts record unavailable engines and failed paths explicitly.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-010 | Add `src/Infrastructure.EntityFramework/Storage/Usage/EntityFrameworkStorageUsageProvider.cs`, `StorageUsageTableMap.cs`, `StorageUsageStoreIdentity.cs`, and `EntityFrameworkStorageUsageOptions.cs`. Implement DBP-001 and DBP-002 with typed `DescribeAsync` and `CaptureAsync`, trusted EF object mappings, opaque database/store identities, alias bindings, and partial-result handling. The shared EF usage options expose optional `PhysicalStoreId` without changing item behavior options. Keep engine readers and capabilities explicit. Add mapping/identity tests in `tests/Infrastructure.UnitTests/EntityFramework/Storage/Usage/StorageUsageTableMapTests.cs`. Verify TEST-009. | Yes | 2026-12-10 |
| TASK-011 | Depends: TASK-010. Add `src/Infrastructure.EntityFramework/Storage/Usage/SqlServerStorageUsageReader.cs`. Implement DBP-003 and the SQL Server candidate in DBP-005. Use actual object IDs, base-index item row estimates, grouped used pages, all partition IDs, and a narrow native page sample. Check existing row-versioning policy without changing it. Apply a short lock timeout and the remaining per-store deadline, restoring session settings in `finally`. Return catalog-only captures for unsupported isolation, relation layout, permissions, lock contention, invalid samples, or cancellation. Add SQL-shape and fallback tests in `tests/Infrastructure.UnitTests/EntityFramework/Storage/Usage/SqlServerStorageUsageReaderTests.cs`. Verify TEST-010 and TEST-011. | Yes | 2026-12-10 |
| TASK-012 | Depends: TASK-010. Add `src/Infrastructure.EntityFramework/Storage/Usage/PostgresStorageUsageReader.cs`. Implement DBP-004 and the PostgreSQL candidate in DBP-005. Resolve relation OIDs and leaf partitions from trusted mappings, calculate grouped relation sizes once, handle unknown `reltuples`, and perform narrow `TABLESAMPLE SYSTEM` reads in short read-only transactions. Set local lock/statement timeouts from the remaining deadline. Do not read TOAST payloads or decode envelopes. Return catalog-only captures for unavailable estimates, unsupported layouts, timeouts, or invalid samples. Add `tests/Infrastructure.UnitTests/EntityFramework/Storage/Usage/PostgresStorageUsageReaderTests.cs`. Verify TEST-010 and TEST-011. | Yes | 2026-12-10 |
| TASK-013 | Depends: TASK-011 and TASK-012. Add `tests/Infrastructure.IntegrationTests/EntityFramework/Storage/Usage/StorageUsageProofScope.cs` and `StorageUsageProviderProofTests.cs`, reusing the Testcontainers packages and database patterns from `StorageFilterQueryProofTests.cs`. Prove fresh schema, custom schema/table mappings, catalog grouping, size-field projection, timeout cleanup, row-versioning policy, permission fallback, and actual read plans. Exercise readers directly before their collection capabilities are advertised. Record `artifacts/storage-usage/schema-proof.json` and `provider-proof.json`. Verify TEST-009 through TEST-012. | Yes | 2026-12-10 |
| TASK-014 | Depends: TASK-013. Update `src/Infrastructure.EntityFramework/Storage/Documents/ServiceCollectionExtensions.cs` and `Blobs/ServiceCollectionExtensions.cs` to register the optional adapter and feature/client bindings idempotently. Add trailing optional `Action<EntityFrameworkStorageUsageOptions> usageConfigure = null` to their `WithEntityFrameworkClient` overloads and bind the resulting store-identity option to the adapter registration. Add shipped engine profiles in new `src/Infrastructure.EntityFramework/Storage/Usage/StorageUsageProviderProfile.cs`. Initially publish proved catalog capabilities and leave `ScopedSamplingVerified` false until TASK-026 passes its scale gate. Add current capability reporting to storage descriptors and diagnostics without payload or connection details. SQLite, in-memory, and other providers report unsupported aggregate collection and execute no fallback queries. Verify TEST-012 and TEST-016. | Yes | 2026-12-10 |

### Implementation Phase 4

- GOAL-004: Run independent, bounded background collection and serve cached histories. Dependencies: Phase 3. Completion: TASK-015 through TASK-017 complete; TEST-013 through TEST-016 pass with fake clocks and instrumented providers.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-015 | Add `src/Application.Storage/Usage/StorageUsageSnapshotService.cs` implementing `IStorageUsageSnapshotService`. Implement SNP-011 and SNP-012 with atomic immutable publication, per-field capture times, age/point limits, 1,000-scope eviction, deterministic ties, partial markers, and feature-total preservation. Retain no duplicate client-alias histories and no raw sample payloads after estimation. Add `tests/Application.UnitTests/Storage/Usage/StorageUsageSnapshotServiceTests.cs`. Verify TEST-013. | Yes | 2026-12-10 |
| TASK-016 | Depends: TASK-015. Add `src/Application.Storage/Usage/StorageUsageCollectionCoordinator.cs`, `StorageUsageCollectionBackgroundService.cs`, `Documents/Usage/DocumentStorageUsageCollectionService.cs`, and `Blobs/Usage/BlobStorageUsageCollectionService.cs`. Reuse `BackgroundWorkerService`, `TimeProvider`, and process-local gates keyed by database identity. Wait for host startup, apply the 30-second delay plus bounded jitter, and run sequential non-overlapping cycles. Skip busy gates, apply the 10-second linked store deadline, retain catalog results on later-stage failure, and wait the configured interval before another cycle. Isolate provider failures from the host. Add scheduling/concurrency tests in `tests/Application.UnitTests/Storage/Usage/StorageUsageCollectionServiceTests.cs`. Verify TEST-014 and TEST-015. | Yes | 2026-12-10 |
| TASK-017 | Depends: TASK-016. Complete worker and snapshot-service registration in `src/Application.Storage/Documents/ServiceCollectionExtensions.cs` and `Blobs/BlobStorageServiceCollectionExtensions.cs`. Share the coordinator/cache through `TryAdd` registrations. Do not make registration depend on Presentation or metrics export. Build feature, client, and registered-type views from unique physical sources. Ensure storage disabled, usage disabled, unsupported-only registrations, repeated registration, and retention disabled all have the specified independent behavior. Add `tests/Application.UnitTests/Storage/Usage/StorageUsageRegistrationTests.cs`. Verify TEST-016. | Yes | 2026-12-10 |

### Implementation Phase 5

- GOAL-005: Export bounded summary gauges without treating metrics as the inventory source. Dependencies: Phase 4. Completion: TASK-018 through TASK-020 complete; TEST-017 and TEST-018 pass; existing metrics tests remain green.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-018 | In `src/Common.Utilities/Metrics/MetricsService.cs`, add `IMetricsService.RegisterObservableGauge(string name, Func<IEnumerable<MetricGaugeMeasurement>> observe, string unit = null)`. Add public `MetricGaugeMeasurement` in `src/Common.Utilities/Metrics/MetricGaugeMeasurement.cs`, containing a `double` value and copied `MetricTag` values. Return an `IDisposable` registration whose disposal disables the observer. Register fixed-name observable instruments safely, reject conflicting definitions using existing best-effort rules, and preserve the existing long-valued `SetGauge` implementation and precision. Observer failures must not break meter collection or application work. Add the corresponding tests to `tests/Common.UnitTests/Utilities/Metrics/MetricsServiceTests.cs`. Verify TEST-017. | Yes | 2026-12-10 |
| TASK-019 | Depends: TASK-018. Add `src/Application.Storage/Usage/StorageUsageMetricsPublisher.cs`. Register fixed usage gauge families once per feature and read the snapshot service only in observer callbacks. Implement MET-002 and MET-003, omit unknown values, and retain explicit age/state on old observations. In `src/Presentation.Web/Metrics/MetricsSnapshotService.cs`, pass tags to the recorder and implement MET-004 for the new families only. Add initial tests in `tests/Application.UnitTests/Storage/Usage/StorageUsageMetricsPublisherTests.cs` and `tests/Presentation.UnitTests/Web/Storage/StorageUsageMetricsExportTests.cs`. Existing counters, durations, gauges, and feature grouping must keep their current behavior. Verify TEST-018. | Yes | 2026-12-10 |
| TASK-020 | Depends: TASK-019. Extend `tests/Common.UnitTests/Utilities/Metrics/MetricsServiceTests.cs`, `tests/Application.UnitTests/Storage/Usage/StorageUsageMetricsPublisherTests.cs`, and `tests/Presentation.UnitTests/Web/Storage/StorageUsageMetricsExportTests.cs` with cross-feature observation and churn scenarios. Assert multiple registered summaries, correct gauge units, fractional ratios, absent unknown values, stale age, callback failure/disposal, zero database reads during observation, and no new instrument/tag series when containers churn. Verify TEST-017 and TEST-018. | Yes | 2026-12-10 |

### Implementation Phase 6

- GOAL-006: Add cached Usage routes and pages to both existing storage dashboards. Dependencies: Phase 5. Completion: TASK-021 through TASK-023 complete; TEST-019 through TEST-021 pass without changing Explorer or Diagnostics behavior.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-021 | Add `src/Presentation.Web.Storage/Models/StorageUsageSnapshotModel.cs` and `StorageUsageDashboardModel.cs`. Update `Blobs/Dashboard/BlobStorageDashboardRoutes.cs` with `BuildBlobsUsagePath` and `Documents/Dashboard/DocumentStorageDashboardRoutes.cs` with `Usage`. In each feature's `DashboardEndpoints.Map`, register `/storage/blobs/usage`, `/storage/documents/usage`, and the corresponding `/usage/data` cached GET endpoint beneath the configured dashboard group. Accept registered client and exact scope selectors, with bounded history output. Inherit dashboard authorization. Add route and cache-only tests in `tests/Presentation.UnitTests/Web/Storage/StorageUsageEndpointsTests.cs`. Verify TEST-019. | Yes | 2026-12-10 |
| TASK-022 | Depends: TASK-021. Add `src/Presentation.Web.Storage/Blobs/Dashboard/Pages/Usage.cshtml` and `Documents/Dashboard/Pages/Usage.cshtml`, plus shared `src/Presentation.Web.Storage/Pages/StorageUsageContent.cshtml` and `StorageUsageScript.cshtml`. Add Usage navigation to both existing Index and Diagnostics pages, preserving remembered views and route prefixes. Use the existing refresh toolbar, JSON refresher, semantic theme tokens, and chart helpers. Show client/container or type selectors, summary values, 24-hour history bounded by configuration, grouped data/dimensions/total physical sizes, capture age, and explicit unknown/partial/stale/disabled/unsupported states. Refresh reads cached data only. Do not add a collection-trigger button. Verify TEST-020 and TEST-021. | Yes | 2026-12-10 |
| TASK-023 | Depends: TASK-021. Update `src/Presentation.Web.Storage/Documents/Models/DocumentStorageDocumentInfoModel.cs`, `Blobs/Models/BlobStorageBlobInfoModel.cs`, `Documents/DocumentStorageReadEndpoints.cs`, and `MapInfo` in `Documents/DocumentStorageMaintenanceEndpoints.cs`, `Blobs/BlobStorageReadEndpoints.Dimensions.cs`, and `Blobs/BlobStorageMaintenanceEndpoints.cs`. Expose the actual original/stored item lengths through existing item metadata responses without fetching content. Preserve ETags, conditional behavior, permissions, and existing field semantics. Extend existing storage endpoint tests. Verify TEST-008 and TEST-019. | Yes | 2026-12-10 |

### Implementation Phase 7

- GOAL-007: Document the new feature and its limits using the existing feature-guide structure. Dependencies: Phase 6. Completion: TASK-024 complete; every documented API/configuration example matches implemented symbols and TEST-023 passes.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-024 | Update `docs/features-storage-documents.md`, `docs/features-storage-blobs.md`, `docs/features-metrics.md`, `docs/INDEX.md`, and `docs/storage-load-testing.md` to distinguish usage snapshots from traffic diagnostics. Document defaults, both configuration paths and precedence, startup jitter, timeout fallback, node-local history, supported providers, grouped physical-size semantics, sampled coverage, expiration semantics, and the intentional metadata schema/format break without migration support. Add `docs/adr/0047-storage-usage-snapshots.md` using the repository ADR format and link it from `docs/adr/README.md`. Use fictional Invoice models and containers. Keep all application execution evidence outside `docs/`. Verify TEST-023. | Yes | 2026-12-10 |

### Implementation Phase 8

- GOAL-008: Prove correctness, bounded resource use, and dashboard integration before handoff. Dependencies: Phase 7. Completion: TASK-025 through TASK-028 complete; every applicable test is passed or explicitly recorded unavailable; no unproved path advertises scoped collection capability.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-025 | Run the focused unit suites and `dotnet build bITdevKit.slnx --nologo` sequentially using the commands in Section 6. Fix failures caused by this change. Preserve unrelated failures with baseline evidence. Validate that Application Storage references neither Infrastructure nor Presentation and that no Jobs dependency was added. Verify TEST-001 through TEST-021 and TEST-024. | Yes | 2026-12-10 |
| TASK-026 | Add `tests/Infrastructure.IntegrationTests/EntityFramework/Storage/Usage/StorageUsagePerformanceTests.cs` with category `StorageUsageScale` and explicit `BDK_STORAGE_USAGE_PROOF=1` opt-in. Run candidate readers directly on SQL Server and PostgreSQL fixtures, sequentially at 10,000, 100,000, and 1,000,000 items per feature, with concurrent application reads and writes. Record actual plans, rows/pages read, returned metadata, sampler coverage, allocations, foreground latency, waits/blockers, and cleanup. Apply the quantitative gates in TEST-022. Set `ScopedSamplingVerified` in `StorageUsageProviderProfile.cs` true only for passing engine/layout profiles, then rerun their worker integration tests. Leave failed or unavailable profiles catalog-only and prove fallback. Do not increase limits merely to make the gate pass. | Yes | 2026-12-10 |
| TASK-027 | Add dashboard fixtures and rendering tests in `tests/Presentation.UnitTests/Web/Storage/StorageUsageDashboardTests.cs` for empty, populated, unsupported, stale, partial, long-name, and custom-prefix states. Run the existing dashboard refresher tests if shared JavaScript changes. For browser verification during implementation, use the session-required shared browser first and the repository browser skill only as an allowed fallback. Use fictional snapshot data in a disposable test host. Verify tab restoration, selectors, refresh cancellation, charts, accessibility, and desktop/mobile layout. Save execution evidence under `artifacts/storage-usage/`, and stop any verification host started by the task. Verify TEST-020 and TEST-021. | Yes | 2026-12-10 |
| TASK-028 | Audit every added/modified class, property, declaring class, and exposed signature against visibility and XML example requirements. Check formatting only in touched files, validate documentation links and this plan's task/test traceability, and inspect `git diff --check` plus `git status --porcelain`. Write `artifacts/storage-usage/summary.json` with commands, engine versions, capabilities proved, skipped/unavailable checks, performance results, and remaining limitations. Mark tasks complete only after their criteria pass. Verify TEST-023 and TEST-024. | Yes | 2026-12-10 |

## 3. Alternatives

- **ALT-001**: Reuse existing storage operation counters as inventory totals. Rejected because reads, overwrites, and deletes do not translate into current stored item counts or byte totals.
- **ALT-002**: Maintain transactional aggregate counters on every mutation. Deferred because the agreed first version collects from the database and avoids extra aggregate accounting on the write path. Numeric per-item metadata remains part of the existing mutation.
- **ALT-003**: Run periodic full counts and size sums. Rejected because complete table/index traversal grows with inventory and can consume application resources even under nonblocking isolation.
- **ALT-004**: Perform a paced complete metadata sweep. Not selected. It can spread load but still traverses every item, lengthens refresh cycles, and assembles results across different instants. It would require an explicit future relaxation of CON-002.
- **ALT-005**: Store durable snapshots in new database tables or an external backend now. Deferred by the user. Reconstruct current observations after restart and retain no old process history.
- **ALT-006**: Force collection support on SQLite or in-memory providers. Rejected. Unsupported is preferable to a fallback that violates the collection contract.
- **ALT-007**: Use `NOLOCK` or a row limit as the performance strategy. Rejected as a guarantee. Dirty/missing/duplicate reads and schema locks remain possible, and row limits do not establish database read cost.
- **ALT-008**: Sample a constant percentage, or obtain a statistically uniform sample through full random ordering or PostgreSQL `BERNOULLI`. Rejected because read work grows with item count or requires a complete traversal.
- **ALT-009**: Elect one distributed collector and share its snapshots across instances. Deferred. The accepted version keeps independent collectors and process-local histories.
- **ALT-010**: Export every container as a metric tag or dynamic instrument name. Rejected because meter/backend series outlive the snapshot history cap and can grow without a useful bound.
- **ALT-011**: Estimate compression savings by comparing physical table allocation with original bytes. Rejected because allocation includes indexes, internal free space, and database overhead.

## 4. Dependencies

- **DEP-001**: Existing `Application.Storage` clients, descriptors, registrations, provider boundaries, and Result contracts. No Domain changes.
- **DEP-002**: `Common.Utilities` hosting, `TimeProvider`, and optional metrics support. Reuse `BackgroundWorkerService` and `AddBackgroundWorker`; do not add Jobs references.
- **DEP-003**: Existing EF Core, SQL Server, and Npgsql packages from Central Package Management. Read provider versions from `Directory.Packages.props` at execution. Do not add packages to implement sampling.
- **DEP-004**: Provider-owned schemas created from the new model. Old schemas/records are outside the compatibility contract. Do not interpret that exclusion as permission to delete application databases.
- **DEP-005**: Catalog visibility and an existing acceptable read policy for scoped SQL Server collection. Missing permission or isolation support yields partial/unavailable observations, not automatic grants or configuration changes.
- **DEP-006**: Docker and the existing SQL Server/PostgreSQL Testcontainers dependencies for relational proof. Unavailable Docker means proof is unavailable; do not mark it passed or replace it with an in-memory provider result.
- **DEP-007**: Existing dashboard registration, route grouping, authorization, remembered views, JSON refresher, and chart assets in `Presentation.Web` and `Presentation.Web.Storage`.
- **DEP-008**: Existing Azure, Cosmos, LiteDB, and filesystem provider tests for per-item metadata propagation. Their usage collection capability remains unsupported in this version.

## 5. Files

Existing anchors are starting line references verified during planning. Resolve the named symbol if earlier tasks shift line numbers. Paths marked new are planned outputs rather than existing files.

| Identifier | Paths and symbols | Change |
| --- | --- | --- |
| FILE-001 | `src/Application.Storage/Documents/Models/DocumentModels.cs:51`, `:202`, `:255`; `DocumentInfo`, `StoredDocument`, `StoredDocumentWrite` | Add actual original/stored size metadata. |
| FILE-002 | `src/Application.Storage/Documents/DocumentStoreClient.cs:423`; `PrepareWriteAsync`, read and batch paths | Compute and propagate lengths without weakening integrity checks. |
| FILE-003 | `src/Application.Storage/Blobs/Models/BlobInfo.cs:21`, `StoredBlobModels.cs:114`, `BlobStoredModelMapper.cs:34` | Expose explicit original/stored sizes and preserve them in every conversion. |
| FILE-004 | `src/Application.Storage/Blobs/Behaviors/BlobBehaviorTransform.cs`, `CompressionBlobStoreClientBehavior.cs:102`, `EncryptionBlobStoreClientBehavior.cs` | Preserve original-length provenance through transform chains. |
| FILE-005 | `src/Infrastructure.EntityFramework/Storage/Documents/Entities/StorageDocument.cs:96`; `Blobs/Entities/StorageBlob.cs:155` | Persist numeric sizes. Retain correct blob chunk layout. |
| FILE-006 | `src/Infrastructure.EntityFramework/Storage/Documents/EntityFrameworkDocumentStoreProvider.cs`, `.Filter.cs`, `.Dimensions.cs`; `Blobs/EntityFrameworkBlobStoreProvider.cs`, `.Filter.cs`, `.Dimensions.cs` | Persist/map/project sizes in reads, mutations, batches, and recovery. |
| FILE-007 | `src/Application.Storage/Documents/InMemory/DocumentEntity.cs`, `InMemoryDocumentStoreContext.cs`, `InMemoryDocumentStoreProvider.cs`; `Blobs/InMemory/InMemoryBlobEntry.cs`, `InMemoryBlobStoreContext.cs`, `InMemoryBlobStoreProvider.cs` | Retain item metadata. Keep aggregate usage unsupported. |
| FILE-008 | `src/Infrastructure.Azure.Storage/Documents/AzureBlobDocumentStoreProvider.cs`, `AzureTableDocumentStoreProvider.cs`; `Blobs/AzureBlobStoreProvider.cs` | Persist scalar size metadata separately from transform state and user Properties. |
| FILE-009 | `src/Infrastructure.Azure.Cosmos/Storage/Documents/CosmosStorageDocument.cs`, `CosmosDocumentStoreProvider.cs`; `src/Infrastructure.LiteDB/Storage/Documents/LiteDbDocumentStoreProvider.cs` | Carry sizes in native records and result mappings. |
| FILE-010 | `src/Infrastructure.FileSystem/Internal/FileSystemStore.cs`; `Documents/FileSystemDocumentStoreProvider.cs`; `Blobs/FileSystemBlobStoreProvider.cs` | Extend current records and metadata mappings without legacy migration logic. |
| FILE-011 | New `src/Application.Storage/Usage/` files named in TASK-002 through TASK-004 and TASK-015 through TASK-019 | Shared usage contracts, options, estimator, cache, workers, and publisher. |
| FILE-012 | `src/Application.Storage/Documents/DocumentStorageOptions.cs`, `DocumentStorageBuilderContext.cs:47`, `ServiceCollectionExtensions.cs`; `Blobs/BlobStorageOptions.cs`, `BlobStorageBuilderContext.cs`, `BlobStorageServiceCollectionExtensions.cs` | Bind configuration and register independent feature workers. |
| FILE-013 | New `src/Infrastructure.EntityFramework/Storage/Usage/` files named in TASK-010 through TASK-012; existing EF document/blob service-registration files | Engine adapters, table maps, optional physical-store identity, and capability registration. |
| FILE-014 | `src/Common.Utilities/Metrics/MetricsService.cs:27`, `:373`; new `MetricGaugeMeasurement.cs`; `src/Presentation.Web/Metrics/MetricsSnapshotService.cs:151` | Register scoped observable summary gauges without changing existing gauge semantics. |
| FILE-015 | `src/Presentation.Web.Storage/Blobs/Dashboard/DashboardEndpoints.cs:51`, `BlobStorageDashboardRoutes.cs`; corresponding document files | Add cached Usage routes and route helpers. |
| FILE-016 | New Usage pages/shared fragments and view models from TASK-021 and TASK-022; existing Index and Diagnostics pages for both features | Add Usage navigation, cached summaries, quality states, and history charts. |
| FILE-017 | Existing document/blob item-info response models and owning read/maintenance endpoint mappings identified in TASK-023 | Surface actual per-item size fields. |
| FILE-018 | New unit/integration test files named in the task and testing sections; existing provider and dashboard contract fixtures | Verify size propagation, collection policy, resource limits, cached views, and metrics. |
| FILE-019 | `docs/features-storage-documents.md`, `features-storage-blobs.md`, `features-metrics.md`, `INDEX.md`, `storage-load-testing.md`; new `docs/adr/0047-storage-usage-snapshots.md`; existing `docs/adr/README.md` | Document behavior, configuration, exclusions, and rationale. |
| FILE-020 | New `artifacts/storage-usage/` evidence files | Keep machine-readable proof outside published feature documentation. |

## 6. Testing

- **TEST-001**: Record a Storage/metrics baseline and compare later failures with it. Evidence includes source commit, SDK/provider versions, command exit codes, and unavailable external services.
- **TEST-002**: Contract tests verify immutable snapshots, nullable unavailable values, safe reason codes, field-level timestamps, finite estimates, and absence of connection/payload/key information.
- **TEST-003**: Configuration tests cover every CFG default, appsettings binding for both features, fluent precedence, independent retention settings, disabled behavior, invalid values, and idempotent registration.
- **TEST-004**: Estimator tests verify the exact SNP-007 formulas and SNP-008 ratios with deterministic fixtures. Cover small/unobserved scopes, uneven sizes, skew, null/zero inputs, invalid catalog estimates, overflow samples, source deduplication, and partial totals. Do not assert a universal statistical error bound.
- **TEST-005**: Document size tests verify exact original serialized length and final transformed length through single/bulk reads and writes, key/info listings, metadata updates, concurrency failure, and provider mappings. Inspect commands to prove metadata results do not fetch payload or decode the envelope.
- **TEST-006**: Blob size tests verify non-seekable streams, empty/plain payloads, both compression/encryption orders, preserved explicit original/stored fields, copies, moves, info cloning, metadata updates, chunked writes, failed writes, and rollback restoration. Assert no second consumption of the input stream.
- **TEST-007**: Provider metadata contracts cover Azure Blob, Azure Table, Cosmos, LiteDB, filesystem, and in-memory records where their existing fixtures are available. Aggregate capabilities remain false outside the two initial relational engines.
- **TEST-008**: Public item metadata and HTTP result mappings retain correct sizes and existing ETags, Properties, Dimensions, expiration, and conditional mutation semantics. SQLite schema/metadata tests pass while SQLite usage collection stays unsupported.
- **TEST-009**: Mapping/identity tests use custom table names and schemas, several context CLR types sharing tables, multiple aliases, and distinct stores. Deduplicate shared physical objects, reject conflicting explicit IDs, and never rely on client name alone. Assert physical groups match PHY-001 through PHY-005.
- **TEST-010**: Catalog tests check base-item row estimates, all relevant physical indexes/partitions, no chunk-count inflation, no duplicate TOAST/index allocation, unknown estimates, missing objects, permission failures, and unavailable subtotals. Runtime collection must not update database statistics.
- **TEST-011**: Sampling tests inspect generated SQL and actual plans for native page sampling and narrow fields. Reject forbidden full-scan/random-order alternatives, oversized samples, unsafe read policies, and unsupported layouts. Verify SQL Server session settings are restored or the connection is discarded after failure.
- **TEST-012**: Provider contention tests include concurrent uploads/upserts/deletes, an exclusive schema-change lock, failed permission checks, command cancellation, and deadlines. No normal writer may wait on collector-owned shared data locks. Schema contention must terminate collection promptly and produce catalog-only or stale results.
- **TEST-013**: Fake-clock cache tests verify 24-hour expiry, the 512-point engineering default, configurable limits, 1,000-scope default, deterministic least-observed eviction, partial status, independent totals, alias sharing, stale timestamps, immutable reads, and atomic publication.
- **TEST-014**: Scheduling tests verify host-started gating, 30-second base delay, bounded startup jitter, five-minute waits, the ten-second per-store attempt deadline, no catch-up queue, no overlap, cancellation, and graceful shutdown. Simulated independent nodes keep separate caches and staggered schedules.
- **TEST-015**: Coordinator tests verify that blob and document collectors share one database gate within a process. A busy gate causes no provider query. One store failure does not stop another store or the host. Query retries do not exceed the per-attempt budget.
- **TEST-016**: Disabled collection, disabled storage, no providers, unsupported-only providers, and repeated registration cause no unexpected database work. Disabling retention does not disable usage. Omitting metrics or Presentation registration does not prevent snapshots.
- **TEST-017**: Metrics-service tests verify tagged double observable gauges, fixed-name reuse, preserved existing long gauge behavior, conflict handling, listener failures, disposal, and observer exceptions.
- **TEST-018**: Export tests prove permitted feature/client/registered-type tags, omitted unknown values, stale age/state, and stable instrument/series counts while many containers appear and disappear. Meter observation executes zero database commands. The general metrics overview admits only feature usage observations.
- **TEST-019**: Usage routes and item-info responses honor authorization and custom dashboard prefixes. Unknown selectors return a safe validation/not-found result. GET refresh/history requests execute zero database commands and never trigger collection. Bound requested history output by the stored capacity.
- **TEST-020**: Dashboard rendering tests verify three routed tabs, correct selected/remembered view, client/container/type selection, grouped physical size labels, unknown versus zero, expired-record count explanation, capture times, partial/stale/unsupported states, and retained Diagnostics load-test behavior.
- **TEST-021**: UI interaction tests cover refresh races, cancellation, hidden tabs, dark/light themes, keyboard-accessible selectors/statuses, long labels, and narrow layouts. Capture evidence with fictional data. Test shared refresher JavaScript if changed.
- **TEST-022**: Run the scale procedure below. Advertise scoped collection only for provider/layout/isolation combinations that meet every gate. A catalog-only fallback is an accepted outcome and must remain functional.
- **TEST-023**: Validate new and existing documentation links, exact option names/defaults, runnable API examples, capability exclusions, physical-size grouping, history limits, no-migration statement, ADR registration, and absence of repository example-application names in feature samples.
- **TEST-024**: Build the solution, check architectural dependency direction, public visibility and XML examples, and run `git diff --check`. Run required project checks sequentially. Record failures and unavailable checks honestly.

Run these commands from the repository root, sequentially. The scale command requires disposable Docker-backed databases and explicit opt-in:

```bash
dotnet test tests/Application.UnitTests/Application.UnitTests.csproj --nologo --filter 'FullyQualifiedName~Storage'
dotnet test tests/Infrastructure.UnitTests/Infrastructure.UnitTests.csproj --nologo --filter 'FullyQualifiedName~Storage'
dotnet test tests/Common.UnitTests/Common.UnitTests.csproj --nologo --filter 'FullyQualifiedName~Metrics'
dotnet test tests/Presentation.UnitTests/Presentation.UnitTests.csproj --nologo --filter 'FullyQualifiedName~Storage'
dotnet test tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj --nologo --filter 'FullyQualifiedName~StorageUsageProviderProofTests'
BDK_STORAGE_USAGE_PROOF=1 dotnet test tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj --nologo --filter 'Category=StorageUsageScale'
dotnet build bITdevKit.slnx --nologo
git diff --check
```

If the shared refresher changes, also run:

```bash
node --test tests/Presentation.UnitTests/Web/Dashboard/dashboard-refresher.test.cjs
```

The scale procedure and gates are engineering acceptance criteria. They operationalize the agreed low-overhead requirement and are not measurements already obtained:

1. Create isolated SQL Server and PostgreSQL fixtures with both storage schemas. Seed 10,000, 100,000, and 1,000,000 items per feature with random seed `20261210`. Use payload-body sizes of 128 bytes for 70% of items, 1,024 bytes for 20%, 8,192 bytes for 9%, and 65,536 bytes for 1%. Half use repeated compressible content and half seeded pseudorandom content. Use eight registered document types, 128 regular containers, 1,100 single-item rare containers, five Dimension values on 25% of items, and expiration in the past on 10% of items. Define a metadata-heavy variant with 1,024-byte uncompressed bodies, 256-character container names, and 16 scalar Properties containing 64 ASCII characters each. Measure actual serialized document lengths rather than assuming body size equals document size. Use indexed current metadata and fresh schemas.
2. Record seed, engine image/version, schema, item distribution, sizes, provider settings, hardware/CPU allocation, and warm/cold cache state. Refresh optimizer statistics during fixture setup only. Do not include seeding, statistics refresh, or cleanup in measured collection time.
3. Measure a foreground baseline without collection, then the same workload with collection. Use eight workers with fixed seeded key choices, 80% reads and 20% updates, a 30-second warmup, and a 120-second measured interval. Repeat three times per scale/engine and report all runs plus medians. Increase collection frequency only for the test to exercise at least ten attempts per measured run.
4. Record foreground p50/p95/p99 latency, throughput, errors, database waits/blockers, collection wall time, logical/buffer page reads, physical reads, metadata bytes, returned records, and allocations. Identify collector sessions separately from foreground sessions. Instrumentation queries used by the proof harness are not part of the production collector.
5. Require zero collector-induced normal-writer waits on shared data locks. Under an exclusive schema lock, require a skip/cancellation result within one second and no leaked connection/session state. DDL itself need not proceed without schema locks.
6. Require accepted samples to contain at most 4,096 records and 2,097,152 retained metadata bytes. Count actual sample-query buffer/logical reads, including hits. Default-profile sample reads must remain at or below 512 pages per attempt. Catalog queries are measured separately and must contain no item data traversal. At 1,000,000 items, median sample reads must be no greater than twice the 100,000-item value plus 64 pages. A low row count with a complete item scan fails.
7. Require median foreground p95 increase to be at most the greater of 5% or 2 ms, and median p99 increase at most the greater of 10% or 5 ms, relative to the matching baseline. Require no new collection-related foreground errors. Report variability. If the environment cannot support a meaningful comparison, record the gate unavailable rather than passed.
8. A single store's configured ten-second deadline must cancel outstanding collection work. Document observed driver cancellation latency rather than claiming command timeouts are hard server I/O budgets. Unresponsive cancellation, linear item traversal, failed I/O limits, or failed foreground limits disqualify that scoped path. Preserve supported catalog metrics.
9. Write `schema-proof.json`, `provider-proof.json`, `sqlserver-scale.json`, `postgres-scale.json`, `contention.json`, and `summary.json` under `artifacts/storage-usage/`. Each contains source commit, commands, exit codes, versions, configuration, raw measurements, gate results, unavailable reasons, and the final supported capability profile. Dispose test databases and stop test hosts.

## 7. Risks & Assumptions

- **RISK-001**: Native sampling is page-based and can vary with clustering, row width, allocation maps, partitions, and engine version. A fixed target does not prove fixed reads. Keep provider proof gates and catalog-only fallback.
- **RISK-002**: Sampling can miss rare scopes and large outlier payloads. Scope counts, bytes, and compression ratios can be inaccurate even when catalog physical sizes are available. No fixed statistical accuracy is promised.
- **RISK-003**: Catalog estimates may lag, be unknown, or include expired records. This is accepted. Do not quietly change semantics to application-visible counts or trigger statistics maintenance.
- **RISK-004**: SQL Server installations without a suitable existing row-versioned policy may expose only catalog totals. Stronger schema locks can still contend with reads. Preserve the explicit fallback instead of changing database settings.
- **RISK-005**: Every application instance adds its own collection workload and loses its own history on restart. Staggered schedules reduce synchronization but do not eliminate multiplied load. This is accepted for the first version.
- **RISK-006**: Connection aliases and custom EF mappings can obscure shared physical storage. Use canonical identities and the explicit ID escape hatch. Reject inconsistent overrides. Partial totals are safer than known double-counting.
- **RISK-007**: Numeric size fields increase row/index metadata and must survive every provider clone, batch, transform, and rollback path. Missing mappings can corrupt aggregate estimates without breaking payload reads. Shared size contracts are mandatory.
- **RISK-008**: The memory cap applies to histories, not external metric backend retention. Keep exported series bounded by static registrations and exclude containers even after history eviction is implemented.
- **RISK-009**: Metadata schema and persisted record formats change without compatibility support. Existing deployments need their own schema/data replacement strategy outside this plan. Do not add hidden zero defaults or envelope backfill to make old data appear valid.
- **RISK-010**: Combined physical groups may include internal free space, fragmentation, and auxiliary storage. They do not equal current payload bytes, database file length, or reclaimable bytes. Explain these labels in the Usage view and guide.
- **RISK-011**: A small collection timeout cannot independently guarantee low foreground latency. CPU, cache eviction, storage contention, and cancellation behavior require measured gates, not just asynchronous code.
- **ASSUMPTION-001**: Item metadata comes from trusted DevKit write paths or equivalent writers that maintain the same size fields. Out-of-band writes that omit or falsify size metadata are unsupported. Database-side deletion is reflected by later catalog/sample observations without application mutation counters.
- **ASSUMPTION-002**: Configuration is startup-bound, with fluent overrides. Dynamic reload, manual force-collection actions, configurable distributed leadership, and persistent history are outside this version.
- **ASSUMPTION-003**: Registered clients and document types provide a bounded export catalog. Unregistered types or newly sampled containers can affect feature estimates without creating metric series.
- **ASSUMPTION-004**: Physical footprint is needed per feature, not exact per-container/type attribution. Shared physical tables and indexes cannot provide exact scope allocation through this design.
- **ASSUMPTION-005**: The extra engineering defaults in CFG-007 through CFG-014 are explicit initial implementation choices. The default limits passed both engine scale gates. A failing proof narrows capability instead of changing agreed defaults or claiming success.

## 8. Related Specifications / Further Reading

- [Repository guidance](../AGENTS.md), [authoritative architecture instructions](../.github/copilot-instructions.md), and [documentation index](../docs/INDEX.md).
- [Clean Architecture ADR](../docs/adr/0001-clean-onion-architecture.md) and [modular monolith ADR](../docs/adr/0003-modular-monolith-architecture.md).
- [Document Storage](../docs/features-storage-documents.md), [Blob Storage](../docs/features-storage-blobs.md), and [Metrics](../docs/features-metrics.md).
- [Dashboard feature guide](../docs/features-presentation-dashboard.md), [dashboard page skill](../.agents/skills/dashboard-pages/SKILL.md), and [storage traffic/load diagnostics](../docs/storage-load-testing.md).
- [Storage maintenance implementation plan](pln-refactor-storage-maintenance-1.md) and [independent Dimensions implementation plan](pln-feature-storage-dimensions-1.md).
- [SQL Server partition statistics](https://learn.microsoft.com/en-us/sql/relational-databases/system-dynamic-management-objects/sys-dm-db-partition-stats-transact-sql?view=sql-server-ver17). Supports catalog item estimates and physical allocation queries.
- [SQL Server native sampling](https://learn.microsoft.com/en-us/sql/t-sql/queries/from-transact-sql?view=sql-server-ver17#tablesample-clause) and [locking/row-versioning guide](https://learn.microsoft.com/en-us/sql/relational-databases/sql-server-transaction-locking-and-row-versioning-guide?view=sql-server-ver17). Sampling and isolation require proof for the deployed engine and schema.
- [PostgreSQL catalog row estimates](https://www.postgresql.org/docs/18/catalog-pg-class.html), [relation-size functions](https://www.postgresql.org/docs/18/functions-admin.html#FUNCTIONS-ADMIN-DBSIZE), and [page sampling](https://www.postgresql.org/docs/18/sql-select.html). Row estimates, relation allocation, and sampled payload sizes are separate measurements.
- [PostgreSQL aggregate cost](https://www.postgresql.org/docs/18/functions-aggregate.html). Exact whole-table counts require traversal and are not the collection strategy.
