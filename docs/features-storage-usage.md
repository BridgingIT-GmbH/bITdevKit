# Storage usage snapshots

> Collect bounded inventory estimates and database allocation without querying item payloads.

[TOC]

## Overview

Storage usage snapshots show database-reported allocation and estimated inventory for Document Storage, Blob Storage, and EF File Storage. Collectors keep bounded local observations and export typed snapshots to the configured metrics provider. Dashboard queries read durable resource observations, including observations published by other nodes. The default in-memory provider loses its data when the process exits.

## Challenges

Traffic counters cannot reconstruct the number or size of stored items. Repeated exact counts and sums grow with the tables, even when they run in the background. Compression metadata must also be readable without decoding payload envelopes.

## Solution

SQL Server and PostgreSQL adapters read catalog estimates and feature-owned allocation. Numeric original/stored lengths accompany document and blob writes. File Storage uses its existing scalar file length. A native page sampler can estimate scoped inventory only after its engine profile passes the I/O and contention gates. Failed or unavailable sampling leaves catalog measurements available.

## Key features

- Configurable background intervals and deadlines, independent of Jobs and retention.
- Immutable observations with per-field timestamps and bounded provider queries.
- Feature totals that deduplicate physical stores and registered client aliases.
- Grouped data, chunk, Dimensions, name-table, directory, and index allocation.
- Dashboard Usage tabs and fixed-name gauges with registered client, provider, type, and location summaries.

## Architecture

Infrastructure adapters implement `IStorageUsageProvider`. `StorageUsageCollectionCoordinator` serializes collection per database and publishes through `StorageUsageSnapshotService`. The document, blob, and file workers inherit `BackgroundWorkerService` and keep independent schedules. Application owns the contracts, estimator, cache, and publisher; Infrastructure owns provider SQL. Presentation queries the metrics provider and creates detached `StorageUsageSnapshotService` projections without starting collection.

### Resource ownership

Resource identity hashes the resolved database, provider, feature, and physical table layout. Equivalent aliases can use `PhysicalStoreId`. Credentials and connection strings never appear in resource IDs. Document dimension/name tables and blob chunks remain included in their existing allocation groups. File metadata/content/index allocation stays separate from directories.

Initial table resolution uses system catalogs under the collection and lock deadlines. Contention returns unavailable identity and retries later; it does not authorize collection under a provisional alias.

Collectors require enabled local collection and metrics storage. Provider-backed leases renew in the existing capture worker. A successor can take over after expiry. Captured token, fence, and clear generation travel with each result; late work cannot adopt a successor's authority. Only the active collector exports shared Meter gauges, with resource tags. Meter callbacks read cached data and perform no I/O.

SQLite supports [whole-database page measurements](features-metrics.md#database-metrics) through `WithDatabaseMetrics`. The page counts cover the full file and cannot identify document, blob or file inventory.

Shared collector coordination requires a shared metrics EF database. With a memory or native LiteDB metrics store, leases cover only that local store. Usage measurement remains limited to SQL Server and PostgreSQL EF feature providers. SQLite, in-memory, and native LiteDB feature providers remain unsupported. No exact count, full feature-table scan, encryption-overhead accounting, or per-folder file dimension is added.

## Use cases

Use snapshots to inspect a feature's database footprint, follow estimated inventory over time, and expose available summary gauges to an external metrics backend. Counts can include expired records awaiting cleanup. Billing, reconciliation, and immediate visibility decisions require application-specific authoritative data.

## Basic usage

This example adds usage collection to an existing ASP.NET Core host with a fresh PostgreSQL storage schema. `ArchiveDbContext` implements `IDocumentStoreContext`, `IBlobStoreContext`, and the two-set `IMetricsDbContext` contract. The host already configures the context and authorization.

```csharp
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Application.Storage;

builder.Services.AddMetrics(metrics => metrics
	.WithStorage(builder.Configuration.GetSection("Metrics:Storage"))
	.WithEntityFramework<ArchiveDbContext>());

builder.Services.AddDocumentStorage(configuration: builder.Configuration)
	.WithEntityFrameworkClient<Invoice, ArchiveDbContext>(name: "invoices");

builder.Services.AddBlobStorage(configuration: builder.Configuration)
	.WithEntityFrameworkClient<ArchiveDbContext>("attachments");

var app = builder.Build();

app.MapGet("/operations/storage/usage", async Task<IResult> (
	IMetricsStorageQueryService metrics, TimeProvider clock,
	IServiceProvider services, CancellationToken token) =>
{
	var read = await metrics.ReadAsync(new(new(AllNodes: true), ["storage_usage"]), token);
	if (!read.IsSuccess)
		return Results.Problem("Usage storage is unavailable.", statusCode: 503);
	var snapshots = StorageUsageSnapshotService.Project(read.Value.Checkpoints, clock, services);
	return Results.Ok(new
	{
		Documents = snapshots.GetSnapshot(StorageUsageFeature.Documents),
		Blobs = snapshots.GetSnapshot(StorageUsageFeature.Blobs),
		Coverage = new { read.Value.Complete, read.Value.Stale, read.Value.MissingSources }
	});
}).RequireAuthorization();

app.Run();

public sealed class Invoice
{
	public string Number { get; set; }
}
```

The response initially reports missing observations. After collection and background flushing, it includes available catalog values and explicit unknown fields. Check `Coverage` before presenting totals as complete. Requests use bounded metrics-provider reads and never collect feature data. The built-in Usage tabs also show retained resource history.

## Configure collection

Collection is enabled by default, independently for each feature and independently of retention. The hosted workers wait until the application starts, then wait 30 seconds plus up to 10 seconds of jitter. Each cycle waits 30 seconds after the preceding cycle completes. Each physical store has a ten-second collection deadline. No Jobs registration is required.

Sampling budgets bound database reads. Collection and durable publication still consume CPU and database write capacity. Short intervals can increase foreground latency even without writer lock waits. Start with the 30-second default and measure both collection and publication under the application's workload before reducing it.

The opt-in usage performance fixtures use three counterbalanced pairs with 10-second warmup and 30-second measured windows by default. Set `BDK_STORAGE_USAGE_WINDOWS=extended` for 30-second warmup and 120-second measured windows when investigating an inconclusive result. Short windows give coarser tail-latency estimates. Both presets keep the same datasets, concurrency, collection cadence, I/O limits, minimum measured operation count, and publication gates. This test setting does not change application collection intervals.

To extend one inconclusive dataset, set `BDK_STORAGE_USAGE_EXTENDED_STAGES=10000:wide` instead of extending the whole profile. The comma-separated selection accepts the three dataset sizes with `normal` or `wide`. Artifacts mark mixed profiles explicitly and record actual durations for every dataset. A mixed profile does not claim uniform measurement durations.

```csharp
services.AddDocumentStorage(configuration: configuration)
	.WithUsageCollection(usage => usage
		.Enabled(true)
		.Interval(TimeSpan.FromSeconds(30))
		.StartupDelay(TimeSpan.FromSeconds(30))
		.CollectionTimeout(TimeSpan.FromSeconds(10)));

services.AddBlobStorage(configuration: configuration)
	.WithUsageCollection(usage => usage.Enabled(false));

services.AddFileStorage(configuration: configuration)
	.WithUsageCollection(usage => usage.Interval(TimeSpan.FromSeconds(30)));
```

Defaults apply first, followed by appsettings and then fluent overrides. Settings bind at registration; runtime reload is not supported.

```json
{
  "DocumentStorage": {
    "UsageCollection": {
      "Enabled": true,
      "Interval": "00:00:30",
      "StartupDelay": "00:00:30",
      "CollectionTimeout": "00:00:10",
      "HistoryRetention": "1.00:00:00",
      "MaxScopesPerFeature": 1000,
      "MaxSamplesPerScope": 512
    }
  },
  "FileStorage": {
    "UsageCollection": {
      "Enabled": true,
      "Interval": "00:00:30"
    }
  },
  "BlobStorage": {
    "UsageCollection": {
      "Enabled": true,
      "Interval": "00:00:30"
    }
  }
}
```

The sampling defaults are `TargetSamplePages = 32`, `MaxSampleRows = 4096`, `MaxSampleMetadataBytes = 2097152`, `MinimumScopeSampleCount = 8`, `MaxSamplePercent = 50`, and `LockTimeout = 100 ms`. `StartupJitter` defaults to ten seconds. These limits control the candidate sampler; changing them does not establish a performance guarantee. Invalid limits fail registration.

History has both a 24-hour age limit and a 512-point limit per scope. The 1,000-scope limit applies per feature and process, across physical stores. Least recently observed scopes are evicted first, with deterministic key ordering for ties. Client and file-provider aliases share the backing history. Feature totals remain independent of that eviction budget.

## Provider capabilities

SQL Server and PostgreSQL support catalog inventory and physical allocation. Document and blob EF adapters register with `WithEntityFrameworkClient`. File adapters register with `UseEntityFramework<TContext>` inside `AddFileStorage`. SQLite, in-memory, filesystem, Azure Blob, Azure Table, Cosmos, and LiteDB do not support aggregate collection. Unsupported providers continue to expose actual size metadata for individual items.

The shipped document and blob profiles enable scoped native page sampling for nonpartitioned SQL Server 2022 rowstore tables and PostgreSQL 16 tables without inheritance or partitioning. Both profiles passed the normal and wide-metadata scale checks through one million items per feature. Runtime version, relation layout, isolation, and permissions still determine whether a collection can sample. Other engine generations and unsupported layouts retain catalog measurements only. Container/type payload estimates remain unknown without an accepted sample; an unavailable sample never causes a full table scan.

File Storage has separate sampling qualification profiles. Its SQL Server 2022 and PostgreSQL 16 profiles passed the normal and wide-metadata checks through one million files and enable native sampling. Runtime version, relation layout, isolation, and permissions still apply. Location counts and payload sizes remain unknown without an accepted file or directory sample. The file adapter splits the combined page, row, and metadata budget between independent file and directory samples. A layout or budget that prevents one sample does not erase the other fields.

SQL Server reads base-index row estimates and used allocation pages from system metadata. It sends the mapped catalog statements in one batch and consumes each relation's result separately. Earlier fields remain available if a later relation fails. Read-policy checks and native samples keep separate failure boundaries, and the connection's original lock timeout is restored. PostgreSQL reads `pg_class` estimates and relation sizes, including leaf partitions. A never-analyzed PostgreSQL relation may have an unknown row estimate. Collection does not run `ANALYZE` or update statistics.

Catalog counts describe physically stored items. They may include expired items awaiting deletion and differ from visible-record count APIs. Statistics can be stale. Small or unseen scopes remain unknown rather than becoming measured zeros.

One eligible collector holds a renewable, fenced metrics-provider lease for each resolved physical feature resource. Other nodes skip measurement. Within that collector, the existing semaphore permits one active collection per database across all three features. Busy databases are skipped without queueing collection work. Collection suppresses ambient transactions and owns its diagnostics connection. SQL Server restores its lock timeout before returning a pooled connection. Candidate SQL Server sampling also requires an existing row-versioned read policy. Collection never enables database-wide settings or uses a full count, random ordering, or `NOLOCK` as a fallback.

Physical identities use provider, endpoint/database, and mapped table identities rather than registration names. Connection aliases can use the same explicit identity:

```csharp
services.AddBlobStorage()
	.WithEntityFrameworkClient<ArchiveDbContext>("archive",
		usageConfigure: usage => usage.PhysicalStoreId = "archive-database");
```

Use the same value only for aliases of the same database. Conflicting database names or feature table layouts are rejected. The adapter exposes opaque keys, not connection strings.

## Payload sizes and physical allocation

`DocumentInfo.ContentLength` contains original serialized bytes. `StoredContentLength` contains final transformed bytes. Providers persist both as scalar metadata outside the document envelope, including in relational numeric columns. The envelope still verifies integrity and redundant lengths. Metadata-only responses preserve both values.

`BlobInfo.OriginalLength` contains original stream bytes. `StoredLength` contains final persisted bytes. Existing `Length` behavior remains available through decorators. The first transforming decorator records original length as reserved transform metadata, so compression/encryption order does not change its meaning. Plain non-seekable uploads use bytes consumed by the ordinary write, with no second read.

Stored bytes approximate compressed size when encryption is also enabled; no separate encryption-overhead measurement is maintained. Compression ratio is stored/original bytes, with an unknown ratio for zero or unknown original bytes. Expansion can produce a ratio above one and negative bytes saved.

File Storage measures `FileStorageFileEntity.Length` as file payload bytes. This includes the bytes of a ZIP or other archive itself. It has no original-before-compression measurement or compression ratio. `ItemCount` means files only. `DirectoryCount` independently includes every persisted directory row, including roots and implicit parents. `PayloadBytes` is independent of the original/stored fields used by documents and blobs.

The File Storage scope is the mapped physical store plus persisted `LocationName`. Registered providers can alias that scope without duplicating totals or history. Overall inventory includes unregistered locations in the mapped tables. There are no folder or recursive-subtree summaries.

Physical allocation is separate from payload bytes:

- Blob data combines metadata, chunks, and their indexes.
- Document data includes the document relation and its indexes.
- Each feature's Dimensions allocation combines values, dimension names, and their indexes.
- File data combines file metadata, file contents, and their indexes. Directories combine directory rows and their indexes. File Monitoring event and history tables are excluded.
- Physical total adds data and Dimensions for documents and blobs, or data and directories for files, only when both groups are known. Available allocation remains a subtotal when a group is unavailable.

The collector resolves custom EF schema/table/column mappings. It counts allocation objects once. PostgreSQL relation sizes already include indexes and TOAST; these are not added again. Logs, backups, unrelated tables, and database-wide free space are excluded. A selected client's physical allocation is shared backing feature storage, not that client's exclusive footprint.

The document and blob length metadata requires current-format records and a current schema. File usage collection uses existing EF file and directory columns without adding a schema migration. No migration, backfill, or legacy envelope reader is supplied. Applications using existing databases must provide their own schema lifecycle before enabling the new implementation.

## Read cached snapshots

```csharp
var snapshot = snapshots.GetSnapshot(StorageUsageFeature.Documents);
var history = snapshots.GetHistory(new StorageUsageHistoryQuery
{
	Feature = StorageUsageFeature.Documents,
	Take = 128
});
```

`IMetricsControl` also applies to all three usage collectors. Pausing `MetricsActivity.Collection` skips scheduled and on-demand measurement work while retaining the last snapshot. Resume collection to allow the next background cycle. Pausing storage also suspends shared-resource collection and export because collector leases cannot be renewed. Node-local recordings can continue in bounded caches. The Metrics dashboard Tools menu controls the same state.

`IStorageUsageSnapshotService` exposes the collector cache and detached read projections. Dashboard refreshes use `IMetricsStorageQueryService` to read retained typed records; they never collect data or force a flush. `GetSnapshot` accepts an optional registered client ID and exact scope. Values carry quality, observation time, and stale state separately from the latest attempt. A durable read preserves the observation's quality; its original timestamp shows its age. Reading persisted data alone does not mark a successful observation stale. A failed refresh retains older successful fields with their original timestamps. Partial and unavailable measurements are explicit.

For an accepted sample with catalog count `N` and sample count `M`, scope count is `N × scopeSampleCount / M`. Scope byte estimates are `N × scopeSampleByteSum / M`. Overall payload estimates use the complete accepted sample, including scopes omitted from history. Samples that exceed row/metadata limits or have insufficient scope coverage do not produce estimates. This method has no fixed error guarantee and does not discover every container.

## Durable measurements

Usage collection and metrics export remain independent. Select a metrics storage provider with `AddMetrics(o => o.WithEntityFramework<LedgerDbContext>())` or `AddMetrics(o => o.WithLiteDb())` to retain typed usage measurements across restarts. The [Metrics storage setup](features-metrics.md#durable-storage) shows the required context sets and configuration.

The shared writer persists original captures rather than repeated gauge observations. It reuses encoded checkpoints for unchanged immutable scopes and exports only unacknowledged history. The encoding cache follows the collector's scope bounds; historical points keep their original timestamps and lease authority. Source identities, registered client bindings, scopes, quality, successful capture times, original and stored sizes, and physical allocation groups survive recovery. Durable reads preserve field timestamps and quality. Cached stale data is explicit when metrics storage is paused or unavailable. Every shared resource is included independently of the selected node and its local feature registrations.

The default persistence flush interval is 10 seconds, retention is seven days, and indexed cleanup runs every five minutes. These settings are separate from each feature's collection interval and cache limits. **Tools > Clear all application metrics** clears all three usage caches and their durable history. **Collect snapshot** writes coalesced pending markers to the provider. The active owner queues its existing background service and acknowledges the request through a fenced durable publication. This works from a non-owner node without Broadcasting. The response reports accepted and rejected resource markers and incomplete publication. Pending work expires within 60 seconds; acceptance does not mean measurement has completed.

Persistence does not add collection capabilities. SQLite and LiteDB remain unsupported for aggregate usage collection even when selected as the metrics history backend.

## Dashboard and metrics

If a usage figure stops updating, open [Metrics health](features-metrics.md#metrics-health) and expand its collector under **Collection**. Each physical store has a separate usage group for each feature. Compare the last successful measurement with the writer's pending work under **Storage**. A recent observation can still be waiting for the next flush.

All three storage dashboards provide Explorer, Usage, and Diagnostics tabs. Usage shows durable counts, original/stored payload estimates, ratio, allocation groups, collection state, and recent history. Select a registered client and an exact container or document type. Document type labels show only the class name. Full type identities remain in filter values and tooltips. File Storage shows files, directories, payload bytes, and allocation, with registered-provider and exact-location filters. Its provider-backed JSON endpoint is `/storage/files/usage/data` under the configured dashboard prefix. `provider` is accepted as an alias for `clientId`. A provider filter only accepts its registered location. All routes inherit the configured dashboard prefix and authorization. Refresh uses bounded provider queries and a short cache. The response exposes incomplete, stale, and unavailable states.

Choose **Tools > Collect snapshot** on any Usage page to queue a feature-wide measurement on its existing background service. The action returns after admission, without waiting for database queries. Use **Refresh cached usage** or a refresh interval to see the new observations after collection finishes. Client, type, container, and location filters affect the displayed view, not the collection scope.

Scheduled and on-demand captures share one execution slot and one waiting slot per feature. Collection remains subject to its enabled setting, provider capabilities, and per-store deadline. The action is unavailable when the worker is disabled, unsupported, starting, or its queue is full. An accepted request continues independently of the HTTP request and does not require Jobs.

The following documentation captures use fictional invoice and archive records. The histories show successive background observations as item counts and payload sizes grow.

### Document usage

The document view shows estimates by document type, original and stored payload sizes, and the shared database allocation. Type labels use the class name in both selectors and the scope table. The selector includes registered types, observed scopes, and the active selection. Types shown in the scope table remain selectable even when they have no registered client.

[![Document usage with InvoiceDocument selected, growing count and payload histories, and physical database allocation](assets/dashboard/storage/documents-usage.png)](assets/dashboard/storage/documents-usage.png)

### Blob usage

The blob view groups scope estimates by container. A small or unseen container can have unknown or stale values while feature totals remain available.

[![Blob usage with invoice and export container estimates, a stale preview scope, and growing count and payload histories](assets/dashboard/storage/blobs-usage.png)](assets/dashboard/storage/blobs-usage.png)

### File usage

The file view separates file and directory counts, reports file payload bytes, and groups database allocation into file and directory tables. Location rows are estimates and can differ from their exact inventories.

[![File usage with file and directory estimates, growing payload history, and database allocation across documents and attachments locations](assets/dashboard/storage/files-usage.png)](assets/dashboard/storage/files-usage.png)

### Exported metrics

Optional `IMetricsService` gauges use fixed names with `bdk_blobstorage_usage_` or `bdk_documentstorage_usage_` prefixes. Suffixes are `items`, `original_bytes`, `stored_bytes`, `bytes_saved`, `compression_ratio`, `physical_data_bytes`, `physical_dimensions_bytes`, `physical_total_bytes`, and `snapshot_age_seconds`. Units are `{item}`, `By`, dimensionless, and `s` as appropriate.

File gauges use `bdk_filestorage_usage_` with suffixes `items`, `directories`, `payload_bytes`, `physical_data_bytes`, `physical_directories_bytes`, `physical_total_bytes`, and `snapshot_age_seconds`. They export registered provider aliases and registered locations only. Unregistered locations, file paths, and folder paths never become metric tags.

Allowed dimensions identify the feature, registered client, registered document type, or registered file location plus quality/state. Container names never become metric tags or instrument-name components. Physical gauges export only feature summaries. Unknown values are absent. The general metrics overview admits only feature usage observations, preventing client/type summaries from overwriting or double-counting the feature value.

See [Document Storage](features-storage-documents.md), [Blob Storage](features-storage-blobs.md), [File Storage](features-storage-files.md), [Metrics](features-metrics.md), the [snapshot architecture decision](adr/0047-storage-usage-snapshots.md), and the [File Storage decision](adr/0048-file-storage-usage-snapshots.md).

## Inspect earlier storage usage

Choose the client or store and the document type, blob container or file location before opening **History**. A six-hour window is selected initially. The historical plots use the selected scope and interval. The current cards and scope table describe the latest snapshot. A manual snapshot records present usage and leaves a fixed historical interval in place.

A short document name is a display label. Selection uses the full type identity. A missing scope can mean the sample did not cover it. The chart leaves a gap instead of recording a zero. To compare usage with process activity, enter the same UTC bounds in [Metrics](features-metrics.md#investigate-a-spike). A shared inventory has no inherent application node.
