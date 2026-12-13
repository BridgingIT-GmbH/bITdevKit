# Metrics Storage Contract

Status: version 2. This contract covers app-owned metric persistence beneath existing collection and aggregation.

## Scope

Use one provider per application: indexed memory, EF Core SQL Server, EF Core PostgreSQL, EF Core SQLite, or native LiteDB. Independent runs can write concurrently. SQL Server and PostgreSQL coordinate shared application nodes. Memory and native Direct-mode LiteDB coordinate only their local store. Shared application tenancy is outside this contract.

Persist App counter and histogram aggregates, HTTP totals and routes, runtime and HTTP graph observations, Jobs, Messaging, Queueing, and Orchestrations diagnostic histories, document, blob, and file transfer histories, and typed storage usage sources and scope histories. Preserve the existing `bdk_<feature>_<measurement>` instrument names.

Persistence support does not enable collection capabilities. SQLite and LiteDB can persist observations while remaining unsupported for aggregate document, blob, or file usage collection.

## Layers and ownership

`IMetricsStorageProvider`, `IMetricsStorageSource`, envelopes, configuration, and coordination live in `Common.Utilities`. Infrastructure implements provider I/O. Application and Presentation own their typed payloads and local aggregation.

The built-in App and HTTP aggregate adapters live in `Presentation.Web`. A host without that integration supplies its own source adapter for general meter aggregation. Typed storage usage works without Presentation.

Register the actual aggregation singleton or endpoint-owned listener. Do not construct a second collector for persistence. Snapshot APIs and page refreshes read bounded provider queries through a short cache. Neither a request being measured nor its recording callback waits for provider I/O or persistence capacity. Refresh does not collect feature data or force a flush.

The default memory provider has independent record and accounted-byte limits. Eviction is reported. Seven-day retention is an upper lifetime bound, not a promise to retain seven days when the memory ceiling is lower.

## Registration

Configure the metrics feature through `AddMetrics(Action<MetricsBuilderContext>)`. Its callback and returned builder expose `Enabled`, `AddEndpoints`, and `WithStorage`. Select EF with `WithEntityFramework<TContext>()` or native LiteDB with `WithLiteDb()`. Both provider extensions return the same metrics builder.

`WithStorage` accepts the `Metrics:Storage` configuration section and optional fluent storage overrides. Configuration binds into the shared storage options; explicit fluent values take precedence. `AddMetricsStorage` remains the lower-level registration used by feature infrastructure and custom source owners.

## Runtime collection and storage state

Logical identity comes from feature-neutral `INodeIdentityProvider.GetCurrent()`. It supplies stable normalized `NodeId` and process-cached full GUID `RunId` independently of Metrics and Profiling registration order. No older identity/schema conversion is supported.

Each activity has configured startup enablement, nullable local/global overrides, and suspension count. Effective enablement is `no suspension && local is not false && global is not false && (global ?? local ?? startup)`. Code methods change local overrides; Broadcast handlers change transient global overrides. Joining processes use startup defaults. Global delivery remains independent of metrics storage and reports a fixed active target snapshot with per-process results. Acceptance is not a drain receipt.


`IMetricsControl` is a shared singleton, also exposed through `IMetricsService`. `MetricsOptions.Enabled` initializes collection; `MetricsStorageOptions.Enabled` initializes storage. Services and timers remain available when either starts disabled, allowing runtime enable without host reconstruction. Configuration reload and writing runtime state back to appsettings remain outside this version.

- `Enable` and `Disable` select collection, storage, or both for the current process.
- `Suspend` returns an idempotent disposable pause. Active scopes compose by reference count and cannot override each other or a manual disable.
- `SuspendAsync` first pauses new admissions, then waits for admitted background operations. Cancellation releases its own pause. Already admitted work is not cancelled.
- `TryBeginOperation` admits a single activity until its returned lease is disposed. Runtime status reads perform no provider work.
- Collection pause suppresses recordings, usage queries, runtime samples, and diagnostic history. Keep prior data readable and preserve gaps without fabricated zero samples. Skip cross-pause tracked and HTTP durations, keep up/down current-work counters live to balance paired updates, and reset derivative baselines on resume.
- Storage pause suppresses all provider operations, including clear, restore, flush, and sweep. Retain the queue and bounded local caches; resume normal recovery and persistence later. Locally retained observations may be persisted on resume.

All Metrics dashboard tabs expose these controls through the shared Tools menu. POST actions inherit dashboard authorization and require the same-origin action header. Effective state includes code suspension counts. Dashboard enable never lifts an active code scope. Clearing while storage is paused returns a conflict without provider access.

## Provider operations

| Operation | Contract |
| --- | --- |
| `OpenAsync` | Read the global clear generation and create/renew an independent RunWriter row. Validate its immutable NodeRun metadata and writer token. Opening another run never fences this writer. |
| `WriteBatchAsync` | Atomically validate run and generation, insert retry-stable histories, and replace only newer checkpoints. Return accepted, duplicate, expired, and rejected counts. |
| `ReadCheckpointsAsync` | Seek an exact source and optional ownership/node/run/resource selector in the active generation, ordered by stream and identity. |
| `ReadHistoryAsync` | Seek an exact stream, newest timestamp first with identity as tie-breaker. Support an optional observation range. |
| `ClearAsync` | Advance generation once for the supplied `ClearId`. Persist its confirmation without deleting the dataset synchronously. |
| `ReadStateAsync`, `CompareExchangeStateAsync` | Primary-key state reads and optimistic atomic replacement. |
| `ReadStatesAsync` | Query-bound, keyset-paged run/resource catalogs with bounded headers and payloads. |
| `GetUtcNowAsync` | Authoritative provider UTC for lease admission. |
| `SweepAsync` | Select and delete one bounded indexed batch of expired or retired rows. Recheck eligibility during deletion. |

Operations accept cancellation and return `Result` values for recoverable failures. Query continuations bind to the exact selector, range, and generation. No provider-native cursor or raw connection exception crosses the contract.

Each record and state row charges a conservative 4 KiB for headers and indexes, plus twice its UTF-8 payload length. A read first examines a bounded header page. It loads only payloads that fit the byte budget. Expired candidates remain invisible and still advance continuation. An empty visible page can have `HasMore = true`; restoration must continue until exhaustion, the point limit, or its deadline.

## EF schema and annotations

`IMetricsDbContext` has exactly two members:

```csharp
DbSet<MetricsRecordEntity> MetricsRecords { get; }

DbSet<MetricsStateEntity> MetricsState { get; }
```

The entities carry their own `Table`, `Key`, `Index`, `Required`, `MaxLength`, `Unicode`, `DatabaseGenerated`, and `ConcurrencyCheck` annotations. Do not add a metrics `OnModelCreating` call. Hosts add the sets and apply their normal schema-creation or migration workflow.

### `__Metrics_Records`

Schema version 2 adds scalar `OwnershipKind`, `OwnerKey`, `NodeId`, `NodeKey`, `RunId`, and `ResourceId`. `CollectedByNodeId` and `CollectedByRunId` retain provenance. `ResourceLeaseToken`, `ResourceLeaseFence`, `CollectionVersion`, and optional `CollectionRequestId` preserve admission and acknowledgement boundaries. Node ownership requires its run and node; shared ownership requires a resource and captured token/fence. Invalid combinations are rejected before mutation.

| Field | Representation | Purpose |
| --- | --- | --- |
| `Id` | ASCII hexadecimal string, 64 characters, primary key | Retry-stable identity. |
| `Generation` | Int64 | Clear boundary. |
| `Kind` | Int32 | Checkpoint = 1, History = 2. |
| `SourceKey` | ASCII string, maximum 128 | Registered aggregation owner. |
| `StreamKey` | ASCII hexadecimal string, 64 | Exact query identity. |
| `Feature` | ASCII string, maximum 64 | DevKit feature name. |
| `MetricName` | String, maximum 256 | Optional instrument or grouped-payload identity. |
| `PhysicalSourceKey`, `ClientKey`, `ScopeKey` | ASCII hexadecimal strings, maximum 64 | Optional opaque identities. |
| `ScopeKind` | Int32 | Feature, client, container, document type, location, or route. |
| `ObservedAt` | UTC Unix milliseconds, Int64 | Original observation time. |
| `ExpiresAt` | UTC Unix milliseconds, Int64 | Observation time plus configured retention. |
| `WriterRunId` | Guid | Capturing process run. |
| `CaptureSequence` | Int64 | Monotonic revision within a run. |
| `PayloadVersion` | Int32 | Initial version = 1. |
| `PayloadBytes` | Int32 | UTF-8 payload length. |
| `PayloadJson` | Required text | Versioned values and source metadata, never a query predicate. |

The record indexes are:

1. `Generation, Kind, StreamKey, ObservedAt DESC, Id DESC`.
2. `Generation, Kind, SourceKey, StreamKey, Id`.
3. `ExpiresAt, Id`.
4. `Generation, Id`.
5. Ownership/source, node/source, run/source, and resource/source checkpoint indexes, each followed by stream and ID.

History and checkpoint indexes also carry observation time, expiry, and payload length. The run checkpoint index carries `NodeKey` too. Header admission reads these covered fields before fetching bounded payloads by primary key.

### `__Metrics_State`

`Id` is a canonical SHA-256 string key. `Kind` selects Global, RunWriter, or ResourceLease. The schema version is 2. Exactly one Global row contains the active generation and clear receipts; it contains no writer ownership or pause policy.

| Row | Scalars | JSON |
| --- | --- | --- |
| Global | Generation, last clear ID/time, concurrency token | Bounded expiring clear-id receipts for idempotent retries. |
| RunWriter | Logical node, run, writer token, generation acknowledgement, lease expiry, last seen, process start, referenced expiry, keep-until | Original `NodeRun` fields and an optional `healthV1` report. |
| ResourceLease | Feature, resource ID, collector node/run, token, increasing fence, lease expiry, referenced expiry, pending/completed request IDs and times | Optional `healthV1` report for the current collector. |

`NodeKey`, `CatalogKey`, `MetadataBytes`, and `MetadataExpiresAt` support scalar indexed access and byte accounting. Metadata expires after active leases, retained references, and pending work. Global metadata does not expire. Catalog indexes cover kind/order, kind/node/order, and kind/feature/order. An expiry index bounds cleanup.

`MetricsStorageProtocol` implements bounded CAS transitions for opening a run, acquiring/renewing/releasing a resource, pending requests, and clear. Resource publication validates exact generation, token, fence, and collector run atomically. A stale resource observation is rejected without dropping unrelated node records in the same batch. Provider UTC governs lease decisions. Lock ordering is deterministic. EF uses fresh context scopes and suppresses ambient application transactions.

SQL Server stages accepted batches of at least eight distinct records in a transaction-local temporary table. It updates existing records through primary-key lookups and inserts admitted new records directly. The temporary table is dropped before commit; the persistent schema still has two tables. Validation, writer and resource fences, retry identities, and request acknowledgements use the same transaction. Smaller batches, other engines, and custom property conversions use EF's normal write path. Both paths obey the configured record and byte limits.

### Health reports

[ADR-0050](../adr/0050-node-specific-metrics.md) assigns process activity to a run and shared measurements to a physical resource. The same ownership rules apply to [Metrics health](../features-metrics.md#metrics-health). The owner attaches the latest report to an existing state update. Reports require no extra table, heartbeat, or write. They carry current diagnostics only. A renewal replaces the previous report.

| State row | Scope of `MetadataJson.healthV1` |
| --- | --- |
| `RunWriter` | Runtime and HTTP groups for the process, recording status by feature, and the local writer's queue, loss, and failure status. The root JSON remains readable as `NodeRun`. |
| `ResourceLease` | Scheduled groups for one resource and the current collector's node, run, and fence. Renewal preserves pending and completed request IDs, timestamps, and expiry. |
| `Global` | No health report. This row retains the clear receipts. |

`MetricsHealthMetadata` limits the report to 16 KiB of UTF-8 JSON. The whole row must also fit `MaximumRecordBytes`, charged as `MetricsStorageRecord.HeaderBytes + 2 × MetadataBytes`. A report that exceeds either limit is omitted. An older descriptor without `healthV1` remains valid. Missing or malformed reports give no current evidence. Reports use bounded public labels and known reason codes. They exclude lease tokens, arbitrary tags, connection details, SQL, and exception text.

The protocol checks the clear generation, node, run, and resource fence against the enclosing row. It admits the update with the existing concurrency version. Release and reacquisition discard previous resource reports. Clear advances the generation and invalidates earlier reports, queued records, and local receipts. Writers reset cumulative diagnostics on reconciliation. A duplicate notification for that generation leaves newer data intact. Clear preserves pause scopes.

### Health queries

`IMetricsHealthQueryService.ReadAsync` reads state only. It checks the global generation before and after the read and uses provider time to verify lease expiry. For one run it reads the primary key and verifies its node. Other selections page through the writer catalog. The query alternates writer and resource pages, starting with writers. Shared resources have no node filter. The query never fetches history or issues a lookup per resource.

The query shares `QueryMaxPages`, `ReadPageBytes`, and `CommandTimeout` across both catalogs. Defaults allow 64 pages, 4 MiB of accounted rows, and 10 seconds. `NodePageSize` defaults to 200 rows per page. Reaching a limit with rows still unread leaves coverage incomplete. Concurrent requests for the same selection share a read. Cache validity ends at the earlier of the query cache deadline and the first verified active lease expiry. A generation change during the read invalidates its result.

The dashboard uses the producer's report time for remote health. An active owner's status becomes unknown once report age exceeds `RenewalInterval + CaptureInterval + QueryCacheDuration`. Defaults allow 22 seconds for a writer and 12 seconds for a resource. During a storage pause, the serving process skips all provider reads. A dated cached report can remain visible during a pause or outage. A remote writer also stops renewing while storage is paused, so a missing renewal cannot distinguish pause from an outage.

SQL Server and PostgreSQL support shared coordination. SQLite keeps its normal file and writer constraints. Memory and Direct-mode LiteDB report only their own store. No provider polls monitored resources to answer a health query.

## LiteDB representation

Use the existing named database registry and its managed `metrics` feature namespace. Declare only `records` and `state` collections. Scalar headers remain top-level fields. Native compound-order keys implement history, source checkpoints, owner checkpoints, catalogs, expiry, and retired-generation cleanup. Native coordination is local to the managed Direct-mode database owner.

Use hexadecimal prefix successor bounds for range queries. Do not depend on punctuation sorting after hexadecimal text under a database collation. Reads use detached native inspection; writes use the owned native transaction. Never enumerate the metrics keyed collection or materialize all records for filtering.

## Source capture and durable queries

`IMetricsStorageSource` captures completed local observations without provider I/O. Capture retains owner, original observation time, collection epoch, and immutable resource authority. `CompleteCapture` advances per-owner/per-stream watermarks. Retry keeps IDs and values stable. `Reset` clears local cumulative state and history while preserving actual active work.

History sources apply acknowledgement watermarks before projecting or encoding retained points. The latest completed checkpoint is independent of history acknowledgement. Pending observations retain their original timestamps and collection epochs, and display history keeps its existing bounds. Unchanged immutable usage scopes reuse bounded encoded checkpoints without changing their captured lease authority.

New recording accumulators never import another run. Retained checkpoints contribute through `IMetricsStorageQueryService`, which queries the selected node/run plus every shared application resource. Additive totals sum latest run contributions once. Histograms combine count/sum/max; non-additive gauges stay separate. Never sum cumulative history points or average percentiles and compression ratios.

History streams have checkpoint descriptors so exact stream seeks can discover them without scanning history. Select the newest bounded observations, preserve actual timestamps, and insert display-only gaps across missing seconds, pause epochs, run boundaries, and clear. Reads report partial coverage rather than synthesizing zeros.

A query shares its command deadline, page limit, and byte budget across source/owner seeks. Catalogs and histories use query-bound continuations. The short cache bounds entries and bytes. Storage pause permits only previously cached selections marked stale/paused; uncached selections are unavailable. No provider operation, including lease renewal, catalog reads, sweeping, or clear, bypasses the storage gate.

Shared resources use renewable leases from the existing capture worker. Eligibility requires local feature configuration and effective collection/storage permission. Only the cached active owner exports shared Meter gauges. Callbacks perform no I/O. A pending collection marker has a finite lifetime and reaches an eligible worker without Broadcasting. A fenced durable observation acknowledges its request.

### Shared database measurements

The `database_metrics` source uses feature `database` and a stable stream per resource. Each monitored database and each enabled engine instance has its own `SharedResource` owner. The resource ID hashes the source, provider, scope and normalized target components. A database's parent component identifies its server or SQLite host. Schema, EF context type, module and node do not participate. The collector node and run remain provenance fields on the envelope.

`DatabaseMetricsSnapshot` version 1 includes the public descriptor, UTC attempt time, attempted rate and size flags, and typed fields. Each field carries a suffix, numeric value, original UTC observation time, state, reason and optional exact byte count. Checkpoints retain unattempted groups unchanged. A transient failure can retain the previous value marked stale. History includes only attempted groups and represents failed samples with missing values. Replaying a checkpoint never seeds a new collector's rate counters.

The worker captures the lease token, fence, generation, control versions and applicable collection request before opening a monitoring connection. It drops a late result if authority or controls changed. The provider also fences writes. A successful scheduled observation cannot acknowledge a manual request received after the read started. An accepted marker expires unless a matching fenced publication completes it. Lease renewal and provider writes run independently of native reads.

`IMetricsStorageQueryService.ReadResourcesAsync` pages shared checkpoints by source and feature and reports collector activity from the lease. A resource with retained observations can outlive its lease. Unknown activity during partial discovery remains distinct from confirmed inactivity. `MetricsStorageReadQuery.ResourceIds` restricts reads to the exact shared owners. An omitted filter preserves the node/run plus shared selection. An empty filter selects nothing. The cache and continuation bindings include the selection. The dashboard reads one history for an instance and up to two for a database with a related instance. Identity and stream seeks use indexed fields without JSON predicates.

These observations use the existing two tables or their provider equivalents. They follow the same flush, retention, sweep, pause and clear rules as other shared measurements. The monitored database can differ from the storage database. See [Database metrics](../features-metrics.md#database-metrics) for registration, permissions and examples.

## Defaults and limits

| Coordination/query option | Default |
| --- | --- |
| Writer lease / renewal | 60 seconds / 20 seconds |
| Resource lease / renewal | 30 seconds / 10 seconds |
| Query cache lifetime / entries / bytes | 1 second / 128 / 16 MiB |
| Query pages / history series | 64 / 64 |
| Node catalog page size | 200 |
| Usage collection / timeout | 30 seconds / 10 seconds |


Configure `Metrics:Storage` through appsettings, then apply explicit fluent values. Freeze configuration before persistence starts. Runtime reload is outside this version.

| Option | Default |
| --- | --- |
| `Enabled` | true |
| `FlushInterval` | 10 seconds |
| `Retention` | 7 days |
| `SweepInterval` | 5 minutes |
| `CaptureInterval` | 1 second, fixed resolution |
| `QueueCapacity`, `QueueBytes` | 8,192 records, 64 MiB accounted ownership |
| `BatchSize`, `BatchBytes` | 512 records, 4 MiB |
| `MaximumRecordBytes` | 1 MiB accounted envelope |
| `ReadPageSize`, `ReadPageBytes` | 256 candidates, 4 MiB |
| `HistoryPoints` | 900 per graph stream |
| `CommandTimeout`, `StartupRestoreTimeout`, `ShutdownTimeout` | 10 seconds each |
| `RetryInitialDelay`, `RetryMaximumDelay` | 1 second, 30 seconds |
| `SweepBatchSize`, `SweepMaxBatches` | 1,000 records, 10 batches |
| `SweepWorkBudget` | 1 second per cycle |
| `SweepContinuationDelay`, `SweepStartupDelay` | 1 second, 15 seconds |
| `MemoryMaximumRecords`, `MemoryMaximumBytes` | 1,000,000 records, 256 MiB accounted retention |

Usage caches retain their feature-specific point limits. A flush cycle drains bounded batches without another interval between them. Pending, selected, and retrying ownership all count against queue limits. Do not modify a batch already executing in a provider.

## Failure, shutdown, and clearing

A healthy-backend crash can lose the latest unflushed observations. During an outage, keep collecting locally, retry with bounded exponential backoff, and discard oldest pending observations when the buffer fills. Expose data loss and persistence health.

Graceful shutdown stops capture before the final writer drain and uses the configured deadline. Backend failure must not fail the application operation being measured.

The authorized **Clear all application metrics** action advances generation before resetting every source, recent cache, and queued write. Preserve actual active gauges. Reject earlier generations and stale admission tokens at commit. A failed or uncertain acknowledgement must not produce a memory-only success. Reconcile the durable generation and clear receipt before resuming persistence. Reset before acknowledging a changed generation. Broadcast reset is a latency improvement, not the clear safety boundary.

## Qualification

Every target must be tested with real retained records at 100,000, 1,000,000, and at least 5,000,000 observations, plus a separate 100,000-record wide-payload profile. Capture actual native access plans, bounded candidate and byte counts, clear and expiry behavior, allocations, and foreground impact. A smoke run does not qualify a target.

See the [architecture decision](../adr/0049-durable-metrics-storage.md).

## Bounded historical reads

The optional `MetricsStorageReadQuery.Window` selects a half-open interval of at most 604,800,000 milliseconds. Do not mix it with legacy inclusive provider bounds. `MetricsHistoryPlan.Create` uses raw records for intervals through 900 seconds, minute buckets through 21,600 seconds and quarter-hour buckets beyond that. Split nonaligned edges recursively. Send each provider the exact stream key and inclusive millisecond bounds `[from, to - 1]`.

`MetricsHistoryAccumulator` consumes settled history writes from registered projectors. Checkpoints, summary rows and ambiguous mixed write results cannot feed it. Keep raw work first in the queue. Close buckets behind the capture watermark. The summary source is `metrics_history_summary` with a separate stream per raw key and width. Summary identity includes the generation, bucket start and producer epoch. Retain the earliest source expiry. A restart loses unfinished buckets. There is no synthetic backfill.

Store the field's observed timestamp, value, cadence and applicable capacity or exact byte value. Deduplicate identical extrema and emit points in timestamp order. Separate discontinuous samples and process runs. Never convert an unavailable value to zero. The accumulator bounds open buckets at 2,048 and accounts for 16 MiB. It records omissions when a bound prevents representation.

Use the configured limits across the whole request. At the defaults, budget 64 streams, 64 pages, 256 candidate rows and 4 MiB per page, 16 MiB of accounted query bytes, 900 history records per stream and a ten-second deadline. Read streams in turns. Send the remaining allowance in `MetricsCheckpointQuery.RemainingBytes` and `MetricsHistoryQuery.RemainingBytes`. Each provider checks candidate header sizes before loading payloads. If the next visible row would exceed that allowance, the page sets `BudgetLimited` and leaves that row outside the continuation. Report partial coverage even when the response contains earlier records. Seek at most two missing spans per stream at finer resolution. A long raw-only series can exhaust the budget. Old raw payloads remain readable. Preserve partial coverage on invalid data, missing summaries or budget exhaustion. Never treat a summary as a raw checkpoint or include derived rows in current totals.

See [ADR-0051](../adr/0051-metrics-history-windows.md).
