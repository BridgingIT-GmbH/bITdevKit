---
goal: 'Extract metrics storage contracts and add durable EF Core and LiteDB providers with restart recovery'
version: '1.0'
date_created: '2026-12-11'
last_updated: '2026-12-11'
owner: 'bITdevKit maintainers'
status: 'Completed'
tags: ['feature', 'metrics', 'storage', 'persistence', 'entity-framework', 'litedb', 'architecture']
---

# Introduction

![Status: Completed](https://img.shields.io/badge/status-Completed-green)

Introduce provider-independent storage below metrics collection and aggregation. Retain the in-memory default and add EF Core persistence for SQL Server, PostgreSQL, and SQLite plus a separate LiteDB provider. Existing dashboards must restore their accumulated measurements and populated graphs after restart. Persist typed document, blob, and file usage snapshots and all existing metrics diagnostic histories through the same storage infrastructure.

This plan records the completed design interview and the two-table layout discussed afterward. It is self-contained. Implementation and functional regression checks are complete. All five targets pass their shared contract. All five targets passed full qualification with at least five million retained records and the wide-payload profile. Final evidence is recorded in `artifacts/metrics-storage/verification-summary.json`. The source baseline inspected for this plan is commit `acc8c78c6`; preserve later changes and the existing metric naming, charts, clear action, and storage collection behavior.

Provider registration uses the shared metrics feature builder: `AddMetrics(o => o.WithStorage(...).WithEntityFramework<TContext>())`, or `WithLiteDb()` for native storage. `MetricsBuilderContext` is both the callback argument and return value. The lower-level storage registration remains available to feature infrastructure.

## 1. Requirements & Constraints

### Accepted requirements

- **REQ-001**: Place storage contracts and provider-independent orchestration in `src/Common.Utilities/Metrics/Storage/`, using namespace `BridgingIT.DevKit.Common`. Infrastructure implements those contracts. Application and Presentation register sources and map their own payloads without introducing outward project dependencies.
- **REQ-002**: Provide five qualified storage targets: in-memory, EF SQL Server, EF PostgreSQL, EF SQLite, and LiteDB. Select one provider per app. In-memory remains the implicit default.
- **REQ-003**: The EF provider uses a host-supplied `DbContext` and exactly two feature tables: `__Metrics_Records` and `__Metrics_State`. The LiteDB provider declares exactly two collections, `records` and `state`, through the existing managed `metrics` feature namespace.
- **REQ-004**: Keep each app's metrics in its own database. Shared multi-instance collection, distributed aggregation, writer leases, and shared-database app tenancy are outside this version. Retain internal process-run identity for restart and retry correctness.
- **REQ-005**: Cover App counters and histogram aggregates, HTTP totals and route statistics, System and Metrics runtime/HTTP charts, Jobs/Messaging/Queueing/Orchestrations diagnostic histories, all three storage transfer diagnostic histories, and document/blob/file usage snapshots and histories.
- **REQ-006**: Application request, storage operation, and metric-recording paths perform no metrics database I/O and do not wait for persistence capacity.
- **REQ-007**: Persist aggregated measurements in background batches. Default flush interval is 10 seconds, configurable in appsettings and the fluent builder.
- **REQ-008**: Preserve collection resolution: one-second chart buckets stay one-second buckets; usage snapshots retain their actual collection cadence and timestamps. Flushing does not downsample. Do not introduce historical rollups.
- **REQ-009**: With a healthy backend, a crash may lose measurements since the most recent successful background flush. Graceful shutdown closes capture, captures final checkpoints, and drains accepted writes within the configured shutdown deadline.
- **REQ-010**: Buffering is bounded by records and accounted bytes, including in-flight and retrying writes. During backend outages, retry with backoff and discard the oldest pending measurements when capacity is exhausted. Preserve recent data and report loss.
- **REQ-011**: Default measurement retention is seven days. Every checkpoint and history record has `ExpiresAt` calculated from its original `ObservedAtUtc`, not flush or retry time.
- **REQ-012**: Exclude expired measurements from reads immediately. Physically remove expired and cleared records through a background worker with a default five-minute interval and bounded indexed delete batches.
- **REQ-013**: On restart, incorporate persisted checkpoints into normal live accumulated totals and restore graph history automatically. Requiring a separate historical page does not satisfy this requirement.
- **REQ-014**: After downtime exceeding the old 15-minute window, restore the latest available retained points up to each existing chart limit. Preserve actual timestamps, represent downtime as a gap, and append fresh points without duplicate replay.
- **REQ-015**: Actual current-state values remain correct: active work and active HTTP requests come from the current process. Restoring a historical active-work value must not create phantom work or a later negative count. Runtime process identity, uptime, CPU, memory, and CLR process statistics retain their native meaning; their historical observations restore chart data.
- **REQ-016**: App counter/histogram aggregates and HTTP totals, status counts, route statistics, latency sums/counts, and observed concurrency maxima continue across restarts. Hydration merges restored state with measurements recorded during startup exactly once.
- **REQ-017**: Preserve typed usage fields, source identity, dimensions, estimates, quality, availability, partial coverage, original successful capture timestamps, compression metadata, and physical allocation groups. Restored current usage is marked stale until fresh collection; original historical points retain their recorded quality.
- **REQ-018**: Preserve current selectors. Keep query identities, timestamps, generation, and expiration in scalar indexed fields. Use JSON for remaining tags, values, units, histogram details, labels, and source/quality metadata. Do not add generic JSON tag queries or dimension tables.
- **REQ-019**: `Tools > Clear metrics` becomes app-wide across every registered metrics/usage source, recent memory caches, queued writes, and the selected provider. Advance a durable generation so pre-clear batches and retired records cannot reappear.
- **REQ-020**: Retention cleanup and clearing perform no full-table or full-collection scan. Large physical deletion happens in bounded continuations; foreground clear completes after its control-state change and local resets, not after deleting millions of records.
- **REQ-021**: Expose provider name, restoration state, queue/in-flight counts and bytes, dropped/expired/rejected record counts, last successful flush, and safe persistence failures. Storage failure must not fail the application operation being measured.
- **REQ-022**: Qualify every target in REQ-002 with at least 5,000,000 retained records. This is a qualification target, not a capacity limit. Validate indexed access and bounded operational allocations in addition to timings. The user reduced this target to five million on 2026-12-11; larger completed runs remain valid evidence.
- **REQ-023**: Retain the existing `bdk_<feature>_<measurement>` names, including `bdk_blobstorage_`, `bdk_documentstorage_`, `bdk_filestorage_`, and `bdk_storagepermalinks_`. Do not rename meters, dimensions, or existing routes as part of this work.
- **REQ-024**: SQLite persistence is supported independently of storage measurement capability. Do not enable unsupported SQLite/native usage collection just because SQLite can store captured records.
- **REQ-025**: Retain cached synchronous read facades for current dashboards and metric APIs. Hydration and historical provider reads are asynchronous background work; a page refresh does not collect usage or flush storage.

### Constraints and existing patterns

- **CON-001**: No Jobs or JobScheduling dependency for capture, flushing, restore, clearing, or cleanup. Reuse `BackgroundWorkerService`, `AddBackgroundWorker`, `TimeProvider`, cancellation/deadline helpers, and result types.
- **CON-002**: Reuse existing packages and centrally pinned versions. Baseline: .NET SDK 10.0.404, runtime target net10.0, LangVersion latest, EF Core 10.0.15, Npgsql EF 10.0.4, and LiteDB 6.0.0-prerelease.355. Do not update versions or change LiteDB packaging policy.
- **CON-003**: Do not introduce dependencies from Common.Utilities to Application.Storage, Infrastructure, or Presentation. Common storage envelopes contain opaque versioned JSON; source-owned codecs interpret their own typed payloads.
- **CON-004**: Preserve the native .NET Meter export path. The default cache instrumentation mirrors into the shared `bdk` meter as well as its dedicated cache meter; subscribe to the shared stream once and do not double-count both copies.
- **CON-005**: Preserve item-count collection restrictions: catalog inventory and bounded provider sampling remain unchanged. No metrics provider reads document/blob/file item tables to reconstruct usage.
- **CON-006**: Startup restoration, source registration, and provider creation are independent of browser visits. Register the existing singleton instances or existing endpoint-owned history instances; never create a second listener or timer solely to persist a source.
- **CON-007**: Constructors register metadata only. Database/file opening, model checks, and reads happen in bounded startup/provider operations. EF uses a fresh DI scope and context per command and suppresses ambient application transactions. LiteDB uses the registered database owner and native command executor.
- **CON-008**: Application owners manage EF migrations. Discover the two annotated entities through the required `MetricsRecords` and `MetricsState` sets on `IMetricsDbContext`; do not call production `EnsureDeleted`, auto-drop tables, or modify business schemas. No migration from a previous durable metrics schema is required because none exists.
- **CON-009**: Preserve the target files' nullability, line endings, formatting, public visibility, meaningful XML documentation, and examples. Audit declaring classes of edited members and newly exposed signature types.
- **CON-010**: Build and test commands run sequentially in the worktree. Preserve unrelated modifications and keep new evidence under ignored `artifacts/metrics-storage/`.
- **SEC-001**: The clear POST remains under dashboard authorization and the configured Metrics root. Require the existing same-origin action header; reject invalid origins before any mutation.
- **SEC-002**: Do not persist or expose credentials, connection strings, raw item identifiers, file paths, document/blob payloads, or unbounded personal tags. Use opaque physical-source keys and existing bounded registered scope identities.
- **SEC-003**: Validate envelope lengths, byte budgets, enum values, UTC timestamps, finite numeric values in built-in payloads, format version, canonical identities, and opaque cursor contents. Bind cursors to generation and the exact query.
- **PAT-001**: Follow the provider selection behavior in `ProfilingServiceCollectionExtensions.WithProvider`: one default provider, one explicit choice, repeated identical registration is harmless, conflicting explicit choices fail setup.
- **PAT-002**: Require two explicit host context sets and entity annotations. Do not copy EF Profiling's explicit OnModelCreating registration. Follow LiteDB's feature registration, database lifetime, transactions, and indexes, but do not copy any whole-collection materialization used by existing profiling graph helpers.
- **PAT-003**: Follow storage-maintenance startup/shutdown, batch, and continuation patterns. Keep expired records invisible regardless of whether physical cleanup has caught up.
- **PAT-004**: Follow the existing shared chart/refresher lifecycle and keep chart DOM outside refreshed tables. Preserve current refresh preferences, UTC timestamps, units, unavailable states, and missing-data gaps.

### Architecture and decision records

The implementation instruction additionally requires all EF type configuration through annotations on the entities, no metrics OnModelCreating call, and exactly two sets on IMetricsDbContext. Both application hosts select SQL-backed metrics storage. The design decisions above were reviewed in the user interview. TASK-001 writes ADR-0049 with Status Accepted and sections Context, Decision, Consequences, Alternatives Considered, and References. Its decisions are: provider contracts below collection; two records/state stores; asynchronous capture/flush; full dashboard restoration; generation-based clear; scalar query headers with opaque JSON; and identical provider contract/scale gates.

~~~mermaid
flowchart LR
    A["Existing metric and usage producers"] --> B["Existing aggregation + source adapters"]
    B --> C["Bounded capture queue"]
    C --> D["Background writer"]
    D --> P["IMetricsStorageProvider"]
    P --> M["In-memory"]
    P --> E["EF: SQL Server / PostgreSQL / SQLite"]
    P --> L["LiteDB"]
    P --> R["Paged startup restore"]
    R --> B
    R --> H["Bounded recent history cache"]
    B --> H
    H --> U["Existing dashboards and read APIs"]
    X["Authorized Clear metrics"] --> G["Advance generation + reset sources and queue"]
    G --> P
    G --> H
    S["Background expiration/retired-generation sweeper"] --> P
~~~

### Configuration contract

`AddMetricsStorage(IConfiguration section = null, Action<MetricsStorageOptionsBuilder> configure = null)` returns `MetricsStorageBuilderContext`. It configures storage independently of `IMetricsService` so usage persistence works when optional general metric export is absent. Existing `AddMetrics` and `AddStorageUsageSnapshots` ensure the default core is registered without replacing an explicit provider or overwriting options.

Bind `Metrics:Storage`. Apply defaults, then the supplied section, then explicit fluent assignments. Freeze and validate options before workers start. Repeated ensure-default registration never reapplies defaults over explicit values. Runtime configuration reload is outside this version. Every listed option has a same-name fluent method.

CFG-001 through CFG-003 are user-agreed defaults. Other values below are explicit implementation defaults selected by this plan; they are configurable limits, not measured performance claims.

| Identifier | Option | Default | Validation / behavior |
| --- | --- | --- | --- |
| CFG-001 | FlushInterval | 00:00:10 | Positive, finite. Delay between flush cycles. A cycle drains bounded batches without another interval between batches; yield control after each command so clear and cancellation can proceed. |
| CFG-002 | Retention | 7.00:00:00 | Positive, finite. Measurement ExpiresAt = ObservedAtUtc + Retention. |
| CFG-003 | SweepInterval | 00:05:00 | Positive, finite. Periodic expiration and retired-generation cleanup. |
| CFG-004 | CaptureInterval | 00:00:01 | Exactly one second in this version. Not a new usage collection interval. |
| CFG-005 | QueueCapacity | 8192 records | Positive; includes selected/in-flight/retrying records. |
| CFG-006 | QueueBytes | 67108864 bytes | Positive; accounts for immutable envelopes and payload ownership. |
| CFG-007 | BatchSize | 512 records | Positive and no greater than QueueCapacity or read/native materialization bounds. |
| CFG-008 | BatchBytes | 4194304 bytes | Positive, at most QueueBytes, at least MaximumRecordBytes. |
| CFG-009 | MaximumRecordBytes | 1048576 bytes | Positive and no greater than BatchBytes. Validate before queue admission. |
| CFG-010 | ReadPageSize | 256 records | Positive; default and maximum public query page size are 256. |
| CFG-011 | ReadPageBytes | 4194304 bytes | Positive and at least MaximumRecordBytes. Return a continuation when bytes end a page. |
| CFG-012 | HistoryPoints | 900 per graph stream | Positive. Storage usage retains its existing MaxSamplesPerScope, default 512. |
| CFG-013 | CommandTimeout | 00:00:10 | Positive, finite; includes context/file admission and native command. |
| CFG-014 | StartupRestoreTimeout | 00:00:10 | Positive, finite; bounds an initial restore attempt, not application recording. |
| CFG-015 | ShutdownTimeout | 00:00:10 | Positive, finite; bound accepted-write drain. |
| CFG-016 | RetryInitialDelay | 00:00:01 | Positive. Exponential delays 1, 2, 4, 8, 16, 30 seconds; capped by RetryMaximumDelay. |
| CFG-017 | RetryMaximumDelay | 00:00:30 | At least RetryInitialDelay. Backend failure does not create unbounded retry objects. |
| CFG-018 | SweepBatchSize | 1000 rows | Positive. No payload materialization during candidate selection. |
| CFG-019 | SweepMaxBatches | 10 | Positive. Upper bound per worker invocation. |
| CFG-020 | SweepWorkBudget | 00:00:01 | Positive, finite; stop beginning batches when exceeded. |
| CFG-021 | SweepContinuationDelay | 00:00:01 | Positive. If eligible rows remain, schedule one bounded continuation instead of waiting five minutes. |
| CFG-022 | SweepStartupDelay | 00:00:15 | Nonnegative. Capturing and restore do not wait for cleanup. |
| CFG-023 | MemoryMaximumRecords | 1000000 | Positive; retention ceiling for the default memory provider, independently configurable for scale tests. |
| CFG-024 | MemoryMaximumBytes | 268435456 bytes | Positive accounted storage ceiling, including record/index overhead. Evict oldest history first. |
| CFG-025 | Enabled | true | Storage infrastructure is active only when enabled and at least one source is registered/enabled. |

At memory capacity, eviction is an explicit reported retention limit, not a promise to retain seven days regardless of RAM. Keep the latest checkpoint for a stream ahead of older history; if checkpoints alone exceed configured capacity, report rejected retention rather than exceed the limit. The 5-million-record memory qualification overrides CFG-023 and CFG-024 as defined in TEST-018.

Public selection methods are `WithInMemoryProvider()`, `WithProvider<TProvider>(Func<IServiceProvider,TProvider> factory = null)`, `WithEntityFrameworkProvider<TContext>()`, and `WithLiteDbProvider(Action<LiteDbFeatureOptions> configure = null)` on `MetricsStorageBuilderContext`. The latter two live in their Infrastructure projects.

~~~csharp
services.AddMetrics(options => options.Enabled(true));

services.AddMetricsStorage(
		configuration.GetSection("Metrics:Storage"),
		options => options.FlushInterval(TimeSpan.FromSeconds(10)))
	.WithEntityFrameworkProvider<LedgerDbContext>();
~~~

For LiteDB, register the named database with existing `AddLiteDbDatabase` APIs before selecting `WithLiteDbProvider`. Source collection and usage builder configuration remain separate.

### Common contract and identities

Create the following public types in the files listed under Section 5. All async operations return existing `Result` / `Result<T>` types and accept a cancellation token.

| Identifier | Contract / method | Exact responsibility |
| --- | --- | --- |
| API-001 | IMetricsStorageProvider.OpenAsync(MetricsStorageOpenRequest, token) | Create/read the single control row, fence an obsolete previous process-run token, and return generation/run state. It never advances the clear generation on restart. |
| API-002 | IMetricsStorageProvider.WriteBatchAsync(MetricsStorageBatch, token) | Atomically validate generation/run, insert idempotent history, and update monotonic checkpoints. Return accepted, duplicate, stale-generation/run, and expired counts. |
| API-003 | IMetricsStorageProvider.ReadCheckpointsAsync(MetricsCheckpointQuery, token) | Read one byte/record-bounded page for an exact registered SourceKey in the active generation, ordered by StreamKey and Id. |
| API-004 | IMetricsStorageProvider.ReadHistoryAsync(MetricsHistoryQuery, token) | Require an exact StreamKey, active generation, optional UTC range, and bounded page limits. Read newest first with timestamp/Id keyset continuation; return actual points and no synthetic observations. |
| API-005 | IMetricsStorageProvider.ClearAsync(MetricsStorageClearRequest, token) | Idempotently advance generation for one ClearId and return confirmed state. Persist LastClearId for retry/reconciliation. Does not bulk-delete history. |
| API-006 | IMetricsStorageProvider.SweepAsync(MetricsStorageSweepRequest, token) | Delete one bounded indexed batch of expired or retired-generation records, rechecking eligibility during deletion. Return deleted count and continuation/HasMore. |
| API-007 | IMetricsStorageSource | SourceKey; Capture(context); Restore(context); Reset(context); CompleteCapture(context). These operate on local aggregated state and versioned payloads, with no provider I/O. |
| API-008 | MetricsStorageSourceRegistry.Register(source) | Register the actual singleton/history owner once by SourceKey, return a disposable registration, and trigger bounded restore for a source registered after startup. |
| API-009 | MetricsStorageCoordinator.ClearAsync(clearId, token) | Serialize store control operations, persist the new generation, reset every source/cache and pending queue, then resume capture. |
| API-010 | MetricsStorageCoordinator.GetStatus() | Read a cached detached MetricsStorageStatus without opening a context or file. |

Provider signatures use `Task<Result<MetricsStorageState>>` for OpenAsync/ClearAsync, `Task<Result<MetricsStorageWriteResult>>` for WriteBatchAsync, `Task<Result<MetricsStoragePage>>` for both read methods, and `Task<Result<MetricsStorageSweepResult>>` for SweepAsync. Every method takes its named request/query and `CancellationToken cancellationToken`. OpenAsync is idempotent for the same WriterRunId; reconciliation reopens with that same identity and checks LastClearId without creating a new run.

`MetricsStorageRecord` is immutable and contains the record fields in SCH-001. `MetricsStorageBatch` owns a RunId, Generation, immutable records, record/byte totals, and a stable batch identity. `MetricsStorageState` contains SCH-002. Query/result DTOs include cursor, HasMore, observed cutoff, and safe reason codes; never return a provider-native cursor or raw exception.

Each read command first seeks a bounded header page, then fetches only payloads whose headers fit its byte budget. Apply expiry eligibility within that bounded candidate page; advance the cursor past examined candidates even if they are expired. An empty visible page can therefore have HasMore=true. Do not apply a residual expiry predicate ahead of an unlimited search for a full visible page. Restore iterates bounded pages under its cancellation/time budget, including across empty visible pages. Page results report examined candidate count separately from returned record count.

`MetricsStorageIdentity` uses invariant canonical values, ordinal comparison, normalized DevKit feature/metric names, explicit null markers and length-prefix encoding, and SHA-256 lowercase hexadecimal keys. SourceKey is stable across process restarts and contains no PID, filename, connection string, or application version. Physical backend identity is represented by an opaque stable hash.

StreamKey identifies an existing queryable stream: source, feature, named metric where applicable, physical source, client, scope kind, and scope key. Ordinary JSON tags do not become database predicates. Source codecs can keep multiple plotted values or tag subseries in one stream payload when the existing page reads them together. Existing selectors resolve to known stream keys in the hydrated source cache before history reads. Do not add a generic provider-side search over arbitrary JSON fields.

Checkpoint Id is SHA-256 over generation, Checkpoint kind, and StreamKey. A history Id is assigned once when its logical observation is first captured and reused by every retry; include run/capture identity in its canonical input. Restored history is never admitted as a new observation. Header fields are immutable for an Id except that a Checkpoint row can advance its observation/revision/payload within the same stream and generation.

### Provider schema

**SCH-001: __Metrics_Records**

| Field | Physical representation | Rules |
| --- | --- | --- |
| Id | ASCII lowercase hex, length 64, primary key | Retry-stable identity. |
| Generation | signed 64-bit integer | Starts at 1; never reused after a clear. |
| Kind | integer enum | 1 = Checkpoint; 2 = History. |
| SourceKey | bounded ASCII string, maximum 128 | Known source inventory, not runtime identity. |
| StreamKey | ASCII lowercase hex, length 64 | Exact indexed stream identity. |
| Feature | bounded ASCII string, maximum 64 | Existing feature key; runtime/http use dotnet/aspnet. |
| MetricName | bounded string, maximum 256; empty for a grouped stream | Canonical name or explicit grouped-stream identity. |
| PhysicalSourceKey | opaque lowercase hex, maximum 64 | Empty for non-storage sources. |
| ClientKey | lowercase hex, maximum 64 | Empty for feature-wide streams. |
| ScopeKind | integer enum | Feature, Client, Container, DocumentType, Location, Route. No per-folder scope. |
| ScopeKey | lowercase hex, maximum 64 | Exact stable scope identity; labels/full values stay in payload. |
| ObservedAt | signed 64-bit UTC Unix milliseconds | Logical API name ObservedAtUtc. Never use provider-local timestamps. |
| ExpiresAt | signed 64-bit UTC Unix milliseconds | Required on every measurement row; checked overflow from observation + retention. |
| WriterRunId | Guid or canonical equivalent | Internal restart/retry identity, not a separate table. |
| CaptureSequence | signed 64-bit integer | Monotonic within a writer run; rejects older checkpoint replacement. |
| PayloadVersion | integer | Initial format version is 1. |
| PayloadBytes | integer | Original UTF-8 byte count; used to enforce materialization budgets. |
| PayloadJson | unqueried JSON text | Required, valid, versioned, at most MaximumRecordBytes including envelope budget. |

EF maps PayloadJson as ordinary unbounded text appropriate to the provider, with validated JSON supplied by source codecs. No provider JSON query feature is required. Public DTOs use UTC DateTimeOffset values; provider mappings consistently use numeric timestamps for portable ordering, comparisons, and expiry.

**SCH-002: __Metrics_State**

| Field | Representation | Rules |
| --- | --- | --- |
| Id | integer primary key | Constant 1. Exactly one row per selected store. |
| Generation | signed 64-bit integer | Active clear boundary, initially 1. |
| WriterRunId | Guid or canonical equivalent | Current process-run fence; replaced on successful startup Open. |
| LastClearId | nullable Guid | Idempotent clear request identity. |
| ClearedAt | nullable UTC Unix milliseconds | Original successful clear time. |
| ConcurrencyVersion | Guid or equivalent token | Portable optimistic concurrency; no SQL Server-only rowversion dependency. |

The control row is metadata and does not expire. Its generation must survive cleanup and restarts.

Define exactly these EF record indexes in addition to the primary key:

| Identifier | Fields | Read/delete path |
| --- | --- | --- |
| IDX-001 | Generation, Kind, StreamKey, ObservedAt DESC, Id DESC | Exact checkpoint/history reads and latest points. |
| IDX-002 | Generation, Kind, SourceKey, StreamKey, Id | Paged checkpoint restore and source metadata. |
| IDX-003 | ExpiresAt, Id | Bounded expiration candidates. |
| IDX-004 | Generation, Id | Bounded retired-generation cleanup. |

These access paths use exact stream resolution for existing feature/client/scope filters. Do not add unbounded metadata search. Resolve SQL identifiers from the configured EF model and parameterize values.

LiteDB keeps the same scalar headers at the top level, not hidden inside PayloadJson. Use native indexed compound-order keys where its API cannot express the EF compound indexes. Encode each complete query prefix and ordered suffix into ordinal ASCII keys with unambiguous fixed-width components; descending timestamps use an order-preserving reversed numeric encoding. Maintain four logical indexes corresponding to IDX-001 through IDX-004. Unit-test encoding, prefix range bounds, negative/positive timestamps, and equal-time Id ordering. Use `LiteDbFeatureDatabase.ExecuteNativeAsync` for bounded writes and `InspectAsync` for detached indexed reads. Do not use `LiteDbKeyedCollection.GetEnumerator`, `Keys`, `Values`, `FindAll`, or LINQ-to-Objects filtering on the metrics collection.

### Lifecycle and correctness protocols

- **LIF-001: bootstrap**: Construct the run identity and bounded queue once. Start source listeners independently of page visits. Before provider state is known, retain current-run observations in a bounded bootstrap buffer and do not overwrite or pretend that persisted totals are zero.
- **LIF-002: restore**: Open the provider, read its active generation, claim the new run fence, and page checkpoints for each registered source. Merge persisted cumulative state with early current-run deltas exactly once under a short source-local synchronization boundary. Load each stream's latest unexpired history pages until its existing point limit is filled. A database outage leaves current-run collection active and restoration pending/degraded; retry without silently finalizing an empty restore.
- **LIF-003: restored graphs**: Retain bounded actual observations, not a regenerated array of elapsed wall-clock seconds. A long downtime must not cause restored points to be immediately trimmed. Insert display-only null gap markers between process runs or unobserved intervals; do not persist fake zero activity or interpolate. Labels must say Recent measurements rather than promise a contiguous last-15-minute window across downtime.
- **LIF-004: capture**: Once generation is known, pin it when a source observation is captured. Persist only completed chart buckets and newly published usage observations. Advancing a local export cursor and admitting its immutable records is one acknowledged operation: success, intentional reported eviction/rejection, or retry. Browser reads do not advance capture cursors. Restoring does not publish an old usage snapshot as a fresh observation.
- **LIF-005: flush**: Select one immutable bounded batch, keep its capacity charged until settlement, and permit one provider command at a time. Coalesce only superseded Checkpoint records for the same stream/generation; do not coalesce History samples. A failed or ambiguously acknowledged batch keeps the same Ids, sequence, and generation for retry. State fencing and record/checkpoint mutations commit atomically.
- **LIF-006: clear**: Pause capture publication/flush selection, let a bounded active command settle, and call provider Clear with one stable ClearId. On confirmed generation advance, atomically discard old pending/retrying records, reset all source aggregates/history and recent caches, then resume with the new generation. Preserve actual active gauges. Reject an old run or generation at provider commit; all reads filter the active generation even if old rows have not been deleted.
- **LIF-007: uncertain clear**: Re-read state using the same ClearId after an uncertain commit. Never report success after clearing only memory when persistent clear failed. If the result cannot be confirmed within the deadline, expose a recoverable unavailable/uncertain result, pause affected persistence, and reconcile before further writes or a second clear. Do not restore or restamp old batches into a new generation.
- **LIF-008: maintenance**: Select only eligible headers/Ids with expiry or retired-generation indexes and a fixed UTC cutoff. Delete at most SweepBatchSize and recheck expiry/generation so a refreshed checkpoint cannot be deleted from stale candidate data. Alternate expiry and retired work to avoid starvation. Stop at work/batch budget; enqueue at most one delayed continuation if HasMore. Never sleep while holding a database transaction.
- **LIF-009: shutdown**: Register writer before capture so reverse-order stop closes capture before final writer drain. Stop maintenance, close capture enrollment, export final checkpoints and completed buckets, then drain accepted envelopes up to ShutdownTimeout. Use bounded cancellation and report remaining loss. Dispose source listeners only after drain; no endless re-flush caused by instrumentation of the final flush.
- **LIF-010: checkpoint authority**: Restore cumulative values from latest checkpoints, not by scanning/summing all historical points. An expired checkpoint is not restored. Retention removes old observations; it does not subtract contributions from a newer unexpired cumulative checkpoint.
- **LIF-011: physical source changes**: Preserve opaque physical identities and registered bindings. Restore usage as stale and let fresh source resolution replace/coalesce active bindings. Changing a client's backing database must not sum the previous database into new current totals. Keep allocation deduplication and partial/unknown semantics.
- **LIF-012: memory accounting**: Latest live source state and retained data naturally consume memory proportional to retained streams/data. Bound queue, retry ownership, pages, recent graph caches, and extra working allocations separately. Memory qualification must not claim total constant memory for five million retained records.

### Source inventory and integration contract

| Identifier | Existing owner and registration | SourceKey | Capture / restore rule |
| --- | --- | --- | --- |
| SRC-001 | MetricsSnapshotService through common reflective web registration | app_metrics | Checkpoint counter/histogram state, kind/unit metadata, and bounded tag subseries; restore cumulative state once. Keep current up/down counters live. Preserve current API projection by metric name. |
| SRC-002 | AspNetMetricsTracker through AspNetMetricsSnapshotService | http_metrics | Checkpoint feature totals and each method/route scope. Merge counts/sums and maximum concurrency; active requests are current-run only. Continue request-rate denominator from the restored measurement period, excluding downtime. |
| SRC-003 | Singleton DashboardSystemHistory | system_metrics | Capture existing runtime and HTTP sampled values once per second; restore the actual points and cached status; reset derivative/CPU-smoothing baselines for new live samples. |
| SRC-004 | DashboardMetricsHistory created in Jobs, Messaging, Queueing, Orchestrations endpoints | diagnostics_jobs, diagnostics_messaging, diagnostics_queueing, diagnostics_orchestrations | Export exact configured instrument buckets; restore completed rates/means without treating rate values as new counts or durations. |
| SRC-005 | StorageDashboardMetrics created in documents/blobs/files endpoints | transfers_documentstorage, transfers_blobstorage, transfers_filestorage | Preserve read/write items, bytes, rates, latency, partial-interval duration, and existing load-test boundaries. |
| SRC-006 | StorageUsageSnapshotService and collection coordinator | storage_usage | Checkpoint every physical feature source and typed registered scope, retain original usage observations, restore stale current snapshots, preserve canonical source aliases and quality. |

The source registry must register these actual instances and remove registrations with their owners. Add source service-type/factory registrations to the existing common reflection bridge without constructing a duplicate MetricsSnapshotService. Constructors used directly in tests remain valid with no persistence registration.

General App persistence uses the canonical `bdk` stream. Cache instruments already mirrored through IMetricsService are captured once. Preserve all accepted instrument names/kinds/units even when a particular dashboard feature projection omits a series. Do not persist repeated derived `bdk_*storage_usage_*` gauge observations as new usage history every second: SRC-006 owns their persistence at the original usage cadence, and restores the cache used by the gauge publisher.

## 2. Implementation Steps

Implementation consolidates payload serialization into source adapters, recent history into its existing owners, and provider mapping, writes, and maintenance into their provider files. Configuration, queue, clear, and shutdown tests share the contract and recovery test classes. Source restart tests cover the four workload and three transfer histories. The relational qualification host uses bounded native fixture inserts; production reads, writes, retries, and maintenance remain the operations under test.


Execution rule: task dependencies below are authoritative. Tasks with no additional dependency can run independently after their phase dependencies are met. Do not edit the same file concurrently. A phase is complete only when its completion criteria pass. Mark implementation tasks only after their functional checks pass. Full qualification and final publication evidence remain separate gates.

### Implementation Phase 1

- **GOAL-001**: Establish architecture, contracts, options, identity rules, and registration.
- Phase dependencies: none.
- Completion criteria: common contracts compile without outward references; explicit custom-provider registration and configuration precedence tests pass; ADR and normative spec contain all REQ/CFG/API/SCH/LIF contracts. The concrete memory default is wired in TASK-008; Phase 1 must not reference its not-yet-created implementation.

| Task | Description | Completed | Date |
|---|---|---|---|
| TASK-001 | Dependencies: none. Add `docs/adr/0049-durable-metrics-storage.md` with the accepted decisions and alternatives above, and `docs/specs/spec-common-metrics-storage.md` with the complete version-1 contract. Record inspected owner/method anchors in Section 8. Preserve existing source changes. | true | 2026-12-11 |
| TASK-002 | Dependencies: TASK-001. Add `src/Common.Utilities/Metrics/Storage/MetricsStorageModels.cs` containing immutable record/batch/state/open/clear/sweep/query/page/status DTOs, Kind/ScopeKind/restore-state enums, safe result codes, and all SCH fields. Implement validation for key lengths, UTC, payload size/version, checked expiration, query binding, and fixed limits. | true | 2026-12-11 |
| TASK-003 | Dependencies: TASK-002. Add `src/Common.Utilities/Metrics/Storage/IMetricsStorageProvider.cs` and `src/Common.Utilities/Metrics/Storage/IMetricsStorageSource.cs` in the common storage folder. Declare API-001 through API-007 and source capture/restore/reset/completion contexts. Source methods perform local work only; provider methods are async/cancellable. Define stale-generation/run and duplicate outcomes as recoverable results. | true | 2026-12-11 |
| TASK-004 | Dependencies: TASK-002. Add `src/Common.Utilities/Metrics/Storage/MetricsStorageOptions.cs` and `src/Common.Utilities/Metrics/Storage/MetricsStorageOptionsBuilder.cs` with CFG-001 through CFG-025, finite validation, explicit-assignment tracking, frozen copies, and defaults -> configuration -> fluent precedence using existing Common.Options patterns. Add same-name fluent setters. | true | 2026-12-11 |
| TASK-005 | Dependencies: TASK-002. Add `src/Common.Utilities/Metrics/Storage/MetricsStorageIdentity.cs` and `src/Common.Utilities/Metrics/Storage/IMetricsStorageSource.cs`. Implement canonical stream/checkpoint/history IDs, scoped cursor encoding/validation, format version 1, invariant UTF-8 accounting, immutable payload ownership, and source codec dispatch without runtime type-name loading. | true | 2026-12-11 |
| TASK-006 | Dependencies: TASK-003, TASK-004, TASK-005. Add `src/Common.Utilities/Metrics/Storage/MetricsStorageBuilderContext.cs` and `src/Common.Utilities/Metrics/Storage/MetricsStorageServiceCollectionExtensions.cs` with options/context registration, explicit WithProvider, and source-factory descriptors. Test selection using a fake provider. Reject conflicting explicit providers and preserve options across repeated calls. TASK-008 adds AddMetricsStorage, ensure-default, and WithInMemoryProvider after the memory implementation exists; TASK-015 connects worker activation. | true | 2026-12-11 |
| TASK-007 | Dependencies: TASK-006. Add `tests/Common.UnitTests/Utilities/Metrics/Storage/MetricsStorageContractTests.cs` for DTO/cursor validation, exact option precedence, explicit custom-provider selection, duplicate registration, and reflection/assembly dependency checks. Add default-provider cases in TASK-011 and worker activation cases in TASK-018. | true | 2026-12-11 |

### Implementation Phase 2

- **GOAL-002**: Implement the default indexed memory provider and one reusable provider test contract.
- Phase dependencies: Phase 1.
- Completion criteria: all logical store operations pass the shared provider contract; bounded queries never enumerate the entire retained dataset; retained-capacity eviction is reported.

| Task | Description | Completed | Date |
|---|---|---|---|
| TASK-008 | Dependencies: TASK-007. Add `src/Common.Utilities/Metrics/Storage/InMemoryMetricsStorageProvider.cs` under the common storage folder. Implement API-001 through API-006 with primary-key lookup, per-stream ordered history, checkpoint-source pagination, global expiry ordering, and generation ordering. Maintain indexes atomically on insert, checkpoint replacement, eviction, and delete. Complete AddMetricsStorage, ensure-default registration, and WithInMemoryProvider in MetricsStorageServiceCollectionExtensions. Never implement filtered reads with a full dictionary enumeration. | true | 2026-12-11 |
| TASK-009 | Dependencies: TASK-008. Implement memory retention accounting for CFG-023 and CFG-024 in `src/Common.Utilities/Metrics/Storage/InMemoryMetricsStorageProvider.cs`. Evict retired records and oldest history before current checkpoints, remove every associated index entry, and return exact loss/eviction counters. Keep reads detached and mutation-safe. | true | 2026-12-11 |
| TASK-010 | Dependencies: TASK-005. Add `tests/Shared/Metrics/MetricsStorageProviderContractTestsBase.cs`, `tests/Shared/Metrics/MetricsTestTimeProvider.cs`. Specify append/retry identity, monotonic checkpoints, cursors, expiry, partial pages, generation clear, stale run, transactional failure, restored points, and payload round-trip cases. Add shared compile links to Common.UnitTests and Infrastructure.IntegrationTests. Infrastructure.UnitTests already references Common.UnitTests and must not compile the same public fixture types twice. | true | 2026-12-11 |
| TASK-011 | Dependencies: TASK-009, TASK-010. Add `tests/Common.UnitTests/Utilities/Metrics/Storage/MetricsStorageContractTests.cs` to run the shared cases plus record/byte accounting, index integrity, failed/admitted batches, and 100,000-record bounded-query checks. Extend MetricsStorageContractTests with implicit memory selection and ensure-default/explicit-provider ordering cases. | true | 2026-12-11 |

### Implementation Phase 3

- **GOAL-003**: Implement source coordination, restoration, background persistence, maintenance, and clear.
- Phase dependencies: Phases 1 and 2.
- Completion criteria: deterministic fake-clock tests prove hydration with early deltas, bounded outage behavior, shutdown drain, clear races, and budgeted maintenance without a real database.

| Task | Description | Completed | Date |
|---|---|---|---|
| TASK-012 | Dependencies: TASK-011. Add `src/Common.Utilities/Metrics/Storage/MetricsStorageSourceRegistry.cs` and `src/Presentation.Web/Dashboard/MetricsStorageHistory.cs`. Register actual source instances/factories once, maintain detached bounded recent histories and known-stream descriptors, support late registration/restore, and preserve original timestamps. Keep current read facades synchronous and cache-only. | true | 2026-12-11 |
| TASK-013 | Dependencies: TASK-011. Add `src/Common.Utilities/Metrics/Storage/MetricsStorageQueue.cs`. Admit immutable generation-stamped records without awaiting capacity, retain charges through in-flight/retry settlement, coalesce only superseded checkpoints, and evict oldest pending records on overflow to keep recent observations. Never mutate an active provider batch; reject/report admission if its charged ownership alone prevents admission. Count oversized/expired/rejected records. Cursor acknowledgement cannot silently lose a non-admitted observation. | true | 2026-12-11 |
| TASK-014 | Dependencies: TASK-012, TASK-013. Add `src/Common.Utilities/Metrics/Storage/MetricsStorageCoordinator.cs` implementing bounded initialization, API-009 and API-010, bootstrap buffering, run/generation fences, paged checkpoint restore, and merge-once source hydration. Retain current-run deltas while backend restore is unavailable and expose pending/degraded restoration. | true | 2026-12-11 |
| TASK-015 | Dependencies: TASK-014. Add `src/Common.Utilities/Metrics/Storage/MetricsStorageCaptureService.cs` and `src/Common.Utilities/Metrics/Storage/MetricsStorageWriterService.cs` using BackgroundWorkerService. Capture at existing one-second cadence, flush at CFG-001 with immutable retry IDs/backoff, serialize provider commands, and implement LIF-004, LIF-005, and LIF-009. Connect worker activation in MetricsStorageServiceCollectionExtensions. Register writer before capture for reverse-order shutdown. | true | 2026-12-11 |
| TASK-016 | Dependencies: TASK-014. Add `src/Common.Utilities/Metrics/Storage/MetricsStorageMaintenanceService.cs` implementing five-minute scheduling, startup delay, per-batch/total budgets, separate expired/retired paths, and one queued continuation. Never hold a transaction during delays and never depend on a job scheduler. | true | 2026-12-11 |
| TASK-017 | Dependencies: TASK-014, TASK-015, TASK-016. Add `src/Common.Utilities/Metrics/Storage/MetricsStorageDiagnostics.cs` for cached status, safe structured logging, and bounded `bdk_metrics_storage_*` counters/gauges. Use no per-record identifiers as tags. Provider instrumentation must not recursively enqueue writes or prevent final shutdown drain. | true | 2026-12-11 |
| TASK-018 | Dependencies: TASK-017. Add `tests/Common.UnitTests/Utilities/Metrics/Storage/MetricsStorageRecoveryTests.cs` and `tests/Common.UnitTests/Utilities/Metrics/Storage/MetricsStorageContractTests.cs` for TEST-003 through TEST-009. Use a controllable fake provider/time provider, including commit-before-ack failure and clear reconciliation. | true | 2026-12-11 |

### Implementation Phase 4

- **GOAL-004**: Make App, HTTP, and runtime history sources restore through the shared store.
- Phase dependencies: Phase 3.
- Completion criteria: fresh DI containers restore persisted totals and graph points while concurrent startup measurements appear once; current-state gauges and requests remain accurate.

| Task | Description | Completed | Date |
|---|---|---|---|
| TASK-019 | Dependencies: TASK-018. Update `src/Presentation.Web/Metrics/MetricsSnapshotService.cs` to implement IMetricsStorageSource for SRC-001. Export raw accumulator kind/unit data and bounded tag subseries before lossy UI projection. Restore counters, histogram count/sum/max, and metadata into live state once, preserving early deltas. Keep up/down work current-run only; derived usage gauges remain owned by SRC-006. Preserve Clear as the local primitive. | true | 2026-12-11 |
| TASK-020 | Dependencies: TASK-018. Update `src/Presentation.Web/Metrics/PlatformMetricsSnapshotServices.cs` for SRC-002: export/import HTTP and route checkpoints with existing reset synchronization. Merge total/status/latency counts and sums, historical maximum concurrency, and last request; retain actual active requests and process metadata. Define the combined measurement-duration denominator independently of wall-clock downtime. | true | 2026-12-11 |
| TASK-021 | Dependencies: TASK-019, TASK-020. Update `src/Common.Utilities/Metrics/MetricsServiceCollectionExtensions.cs` to ensure default storage and register factories for the existing web snapshot instances through its current type-resolution bridge. Do not instantiate duplicate listeners. Keep unsupported custom read services opt-in through IMetricsStorageSource and report incomplete persistence coverage. | true | 2026-12-11 |
| TASK-022 | Dependencies: TASK-020. Update `src/Presentation.Web/Dashboard/DashboardSystemHistory.cs` and its registration in `src/Presentation.Web/Dashboard/ServiceCollectionExtensions.cs` for SRC-003. Ensure storage core registration from AddDashboard, independently of optional AddMetrics setup. Export one-second actual values, hydrate bounded retained points, continue new sampling without duplicate timers, and clear old derivative/smoothing baselines at a process boundary. Replace wall-clock trimming that would immediately remove restored points after a long stop. | true | 2026-12-11 |
| TASK-023 | Dependencies: TASK-021, TASK-022. Update `src/Presentation.Web/Metrics/Dashboard/Pages/Content.cshtml`, `src/Presentation.Web/Metrics/Dashboard/Pages/DashboardMetricsViewModel.cs`, and platform source payload mapping to expose cached restoring/degraded status while keeping units, real process uptime, nullable measurements, and accumulated App/HTTP data accurate. Do not put database work in CreateModel. | true | 2026-12-11 |
| TASK-024 | Dependencies: TASK-023. Extend `tests/Presentation.UnitTests/Web/Metrics/MetricsSnapshotServiceTests.cs`, `tests/Presentation.UnitTests/Web/Metrics/AspNetMetricsTrackerResetTests.cs`, `tests/Presentation.UnitTests/Web/Metrics/DashboardMetricChartsTests.cs`, and `tests/Presentation.UnitTests/Web/Dashboard/DashboardSystemHistoryTests.cs`. Add `tests/Presentation.UnitTests/Web/Metrics/MetricsStorageRestartTests.cs` proving new-container hydration, early emissions, histogram weighting/units, exact totals, actual active work, and graphs after multi-hour downtime. | true | 2026-12-11 |

### Implementation Phase 5

- **GOAL-005**: Register and restore every feature diagnostic and typed usage source.
- Phase dependencies: Phase 3. TASK-029 also depends on TASK-021.
- Completion criteria: each SRC-004 through SRC-006 source survives restart, retains its limits/quality, and participates in the same clear without browser-triggered capture or DB item scans.

| Task | Description | Completed | Date |
|---|---|---|---|
| TASK-025 | Dependencies: TASK-018. Update `src/Presentation.Web/Dashboard/DashboardMetricsHistory.cs` with Capture/Restore/Reset source-port support and bounded actual-point projection. Preserve current constructor/test usage, exact instrument matching, completed intervals, and weighted duration behavior; do not re-ingest persisted rates as counts. | true | 2026-12-11 |
| TASK-026 | Dependencies: TASK-025. Update `src/Presentation.Web.Jobs/Dashboard/DashboardEndpoints.cs`, `src/Presentation.Web.Messaging/Dashboard/DashboardEndpoints.cs`, `src/Presentation.Web.Queueing/Dashboard/DashboardEndpoints.cs`, and `src/Presentation.Web.Orchestrations/Dashboard/DashboardEndpoints.cs` to register their actual metricHistory instances under SRC-004 keys. Dispose registrations with owners, preserve realtime routes, and keep retained Jobs/business history providers separate. | true | 2026-12-11 |
| TASK-027 | Dependencies: TASK-018. Update `src/Presentation.Web.Storage/StorageDashboardMetrics.cs` and `src/Presentation.Web.Storage/Documents/Dashboard/DashboardEndpoints.cs`, `src/Presentation.Web.Storage/Blobs/Dashboard/DashboardEndpoints.cs`, and `src/Presentation.Web.Storage/Files/Dashboard/DashboardEndpoints.cs` registration sites for SRC-005. Preserve read/write rates, counts, speed/latency means, source distinction for diagnostic load traffic, point limits, and cleanup/lifetime behavior. | true | 2026-12-11 |
| TASK-028 | Dependencies: TASK-018. Add `src/Application.Storage/Usage/IStorageUsageSnapshotWriter.cs` with Publish and ResolvePhysicalStoreIdentity. Make the collection coordinator depend on this writer contract instead of the concrete snapshot service. Register read/writer/source roles against the same StorageUsageSnapshotService singleton; do not duplicate collection or state. | true | 2026-12-11 |
| TASK-029 | Dependencies: TASK-021, TASK-028. Update `src/Application.Storage/Usage/StorageUsageSnapshotService.cs`, `src/Application.Storage/Usage/StorageUsageServiceCollectionExtensions.cs`, and `src/Application.Storage/Usage/StorageUsageMetricsPublisher.cs` for SRC-006 Capture/Restore/Reset. Persist typed source/scope snapshots only on original publication, not each gauge observation; restore stale current state and actual history, retain canonical physical aliases/bindings, and clear all retained usage state through the coordinator. Keep registrations/capabilities and collection configuration. | true | 2026-12-11 |
| TASK-030 | Dependencies: TASK-026, TASK-027, TASK-029. Extend `tests/Presentation.UnitTests/Web/Dashboard/DashboardMetricsHistoryTests.cs`, `tests/Presentation.UnitTests/Web/Storage/StorageDashboardMetricsTests.cs`, and `tests/Application.UnitTests/Storage/Usage/`. Add `tests/Application.UnitTests/Storage/Usage/StorageUsagePersistenceTests.cs` and `tests/Presentation.UnitTests/Web/Metrics/MetricsStorageRestartTests.cs` for all source keys, repeated restore, client/type/container/location filters, shared-store aliases, backing-store changes, stale quality, scope caps, and no new provider capture from UI reads. | true | 2026-12-11 |

### Implementation Phase 6

- **GOAL-006**: Implement and qualify the EF provider contract on all three engines.
- Phase dependencies: Phases 1 and 2; can proceed independently of Phases 3 through 5 after TASK-011.
- Completion criteria: exactly two configured tables and required indexes; all shared provider cases pass on SQL Server, PostgreSQL, and SQLite; no business transaction or whole-table materialization.

| Task | Description | Completed | Date |
|---|---|---|---|
| TASK-031 | Dependencies: TASK-011. Add `src/Infrastructure.EntityFramework/Metrics/IMetricsDbContext.cs` with exactly MetricsRecords and MetricsState sets. Add `src/Infrastructure.EntityFramework/Metrics/Entities/MetricsRecordEntity.cs` and `src/Infrastructure.EntityFramework/Metrics/Entities/MetricsStateEntity.cs`. Configure tables, keys, lengths, Unicode, indexes, identity generation, and concurrency through annotations on those types and properties. Map SCH-001 and SCH-002 without OnModelCreating or a model-builder extension. | true | 2026-12-11 |
| TASK-032 | Dependencies: TASK-031. Add `src/Infrastructure.EntityFramework/Metrics/EntityFrameworkMetricsStorageProvider.cs` and `src/Infrastructure.EntityFramework/Metrics/Entities/MetricsRecordEntity.cs`. Implement scoped Open/ReadCheckpoints/ReadHistory with AsNoTracking, exact generation/source/stream predicates, keyset cursors, and payload-byte bounds. Do not execute Count or enumerate the records table to discover streams. | true | 2026-12-11 |
| TASK-033 | Dependencies: TASK-032. Add `src/Infrastructure.EntityFramework/Metrics/EntityFrameworkMetricsStorageProvider.cs` implementing atomic state-fenced WriteBatch and Clear. Perform portable state optimistic-concurrency updates in the same transaction as inserts/checkpoint upserts. Resolve duplicate Ids without double accumulation; reject stale runs/generations and older checkpoint revisions. Retrying unknown commits reuses original records/ClearId. | true | 2026-12-11 |
| TASK-034 | Dependencies: TASK-033. Add `src/Infrastructure.EntityFramework/Metrics/EntityFrameworkMetricsStorageProvider.cs` implementing two indexed candidate paths and bounded deletion with eligibility rechecks. Operate on headers/Ids, not payloads. Add `src/Infrastructure.EntityFramework/Metrics/ServiceCollectionExtensions.cs` for WithEntityFrameworkProvider<TContext>, resolving the host context through new scopes and preserving single-provider registration rules. | true | 2026-12-11 |
| TASK-035 | Dependencies: TASK-034, TASK-010. Add `tests/Infrastructure.IntegrationTests/EntityFramework/Metrics/EntityFrameworkMetricsStorageContractTestsBase.cs` plus `tests/Infrastructure.IntegrationTests/EntityFramework/Metrics/SqlServerMetricsStorageContractTests.cs`, `tests/Infrastructure.IntegrationTests/EntityFramework/Metrics/PostgresMetricsStorageContractTests.cs`, `tests/Infrastructure.IntegrationTests/EntityFramework/Metrics/SqliteMetricsStorageContractTests.cs`, and `tests/Infrastructure.IntegrationTests/EntityFramework/Metrics/MetricsDbContext.cs`. Reuse disposable engine fixtures and real SQLite files. Test annotation discovery and host migrations, all provider cases, independent context scopes, rollback/unknown commit, and restart/reopen. | true | 2026-12-11 |

### Implementation Phase 7

- **GOAL-007**: Implement the independent LiteDB provider with native indexed access.
- Phase dependencies: Phases 1 and 2; can proceed independently of Phases 3 through 6 after TASK-011.
- Completion criteria: two managed feature collections, shared contract parity, no metrics collection enumeration, native index proof, and restart after file reopen.

| Task | Description | Completed | Date |
|---|---|---|---|
| TASK-036 | Dependencies: TASK-011. Add `src/Infrastructure.LiteDB/Metrics/LiteDbMetricsBuilderExtensions.cs` and `src/Infrastructure.LiteDB/Metrics/LiteDbMetricsStorageProvider.cs`. Register the metrics feature with records/state through the existing registry; preserve database ownership and IsPackable=false. Implement Open and control-row fencing inside owned native transactions, with no constructor file I/O. | true | 2026-12-11 |
| TASK-037 | Dependencies: TASK-036. Add `src/Infrastructure.LiteDB/Metrics/LiteDbMetricsStorageProvider.cs` for detached header/payload mapping and four native ordered index keys. Use stable canonical Ids directly, not opaque keyed-collection enumeration. Implement bounded prefix/range reads with source/history cursors and record/byte limits. | true | 2026-12-11 |
| TASK-038 | Dependencies: TASK-037. Add `src/Infrastructure.LiteDB/Metrics/LiteDbMetricsStorageProvider.cs` for idempotent transactional writes, monotonic checkpoints, idempotent generation clear, and indexed bounded expiration/retired cleanup. No external awaits or asynchronous continuation occurs inside the synchronous native command. | true | 2026-12-11 |
| TASK-039 | Dependencies: TASK-038, TASK-010. Add `tests/Infrastructure.IntegrationTests/LiteDB/Metrics/LiteDbMetricsStorageContractTests.cs` with named database fixtures, disposal/reopen, prefix isolation, rollback, index-key ordering, unknown commit, and clear/expiry races. Run the common provider contract without runtime dependencies on EF. | true | 2026-12-11 |

### Implementation Phase 8

- **GOAL-008**: Connect app-wide clear, restored charts, provider status, and documentation.
- Phase dependencies: Phases 4, 5, 6, and 7.
- Completion criteria: existing pages/routes and commands show restored data; clear coordinates all sources/provider state; documented fictional setup works for both durable providers.

| Task | Description | Completed | Date |
|---|---|---|---|
| TASK-040 | Dependencies: TASK-024, TASK-030, TASK-035, TASK-039. Update `src/Presentation.Web/Metrics/Dashboard/DashboardEndpoints.cs` clear handler to await MetricsStorageCoordinator.ClearAsync with one server-generated ClearId and cancellation. Preserve configured route roots, authorization, action-header/origin checks, 204 on confirmed success, and safe 409/503 responses when busy or uncertain. Do not report memory-only success for a failed durable clear. | true | 2026-12-11 |
| TASK-041 | Dependencies: TASK-040. Update `src/Presentation.Web/Metrics/Dashboard/Pages/Index.cshtml`, `src/Presentation.Web/Dashboard/Pages/WorkloadCharts.cshtml`, and `src/Presentation.Web.Storage/Pages/StorageUsageScript.cshtml` to cancel stale refreshes around clear, retain current views/preferences, render restored timestamps/null gaps, and expose cached restore/persistence status concisely. Replace misleading local-process/contiguous-window copy. No new historical page or tag-query UI. | true | 2026-12-11 |
| TASK-042 | Dependencies: TASK-041. Extend `tests/Presentation.UnitTests/Web/Metrics/DashboardMetricClearTests.cs`, `tests/Presentation.UnitTests/Web/Metrics/DashboardMetricChartsTests.cs`, and `tests/Presentation.UnitTests/Web/Dashboard/metrics-charts.test.cjs`; add `tests/Presentation.UnitTests/Web/Metrics/MetricsStorageRestartTests.cs`. Prove memory+durable+feature usage/transfer clears, an old batch rejected after clear, a second DI container seeing populated graphs, custom route roots, disabled/custom sources, access failures with no mutation, and one refresh cadence. | true | 2026-12-11 |
| TASK-043 | Dependencies: TASK-042. Update `docs/features-metrics.md`, `docs/common-utilities.md`, `docs/features-storage-usage.md`, `docs/specs/spec-application-metrics-api.md`, `docs/features-infrastructure-litedb.md`, and `docs/INDEX.md`. Document exact setup/options, two-store layout, retention, loss guarantees, restore semantics, native live values, all-source clear, and qualification limitations. Use LedgerDbContext, Invoice, and fictional registered aliases. Recapture or explicitly flag Metrics screenshots that predate the storage status and app-wide clear behavior. Use fictional data for new captures. | true | 2026-12-11 |

### Implementation Phase 9

- **GOAL-009**: Qualify all five targets, complete regression checks, and produce reviewable evidence.
- Phase dependencies: Phase 8.
- Completion criteria: every target passes 5-million-record proof and all applicable contracts; build/unit/integration evidence is present; no provider is labelled qualified from smoke or skipped tests.

| Task | Description | Completed | Date |
|---|---|---|---|
| TASK-044 | Dependencies: TASK-043. Add `tests/Shared/Metrics/MetricsStorageScaleFixture.cs` with deterministic streaming seeding, exact profiles, bounded operation probes, index/access instrumentation, and JSON evidence schema from TEST-018 through TEST-021. Seed with bounded batches; never build a five-million-object fixture list. | true | 2026-12-11 |
| TASK-045 | Dependencies: TASK-044. Add `tests/Common.UnitTests/Utilities/Metrics/Storage/MetricsStorageMemoryScaleTests.cs` plus `tests/Infrastructure.IntegrationTests/EntityFramework/Metrics/EntityFrameworkMetricsStorageScaleTests.cs` and `tests/Infrastructure.IntegrationTests/LiteDB/Metrics/LiteDbMetricsStorageScaleTests.cs`. Execute every target at 100,000, 1,000,000, and 5,000,000 retained records, plus the 100,000-record wide-payload profile. Run targets sequentially and release files/catalogs between them. | true | 2026-12-11 |
| TASK-046 | Dependencies: TASK-045. Execute `tests/Shared/Metrics/MetricsStorageScaleFixture.cs` through each target fixture and validate TEST-019 through TEST-023 evidence: exact-seek/missing-stream queries, byte-bounded pages, empty expiration seeks, due/retired deletion batches, writes, reopen/restore, and clear under backlog. Write results under `artifacts/metrics-storage/qualification/`. Fix any full scan, whole collection enumeration, unexpected allocation growth, lost count, or stale-generation resurrection before qualifying a target. | true | 2026-12-11 |
| TASK-047 | Dependencies: TASK-046. Run the sequential final build/test matrix in Section 6, including `tests/Common.UnitTests/Common.UnitTests.csproj`, `tests/Application.UnitTests/Application.UnitTests.csproj`, `tests/Presentation.UnitTests/Presentation.UnitTests.csproj`, `tests/Infrastructure.UnitTests/Infrastructure.UnitTests.csproj`, and `tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj`. Audit touched types for visibility/XML examples and schema counts, and run existing JavaScript dashboard checks. Resolve introduced regressions; report unrelated baseline failures separately with exact commands. Mark tasks/phase dates only after their criteria pass. | true | 2026-12-11 |
| TASK-048 | Dependencies: TASK-047. Retain each target's actual evidence/result and remaining limits under `artifacts/metrics-storage/qualification/`, update the ADR/spec/plan status, and write `artifacts/metrics-storage/verification-summary.json` containing source commit, commands, counts, target results, schema counts, and artifacts. Do not claim completion with a missing full-scale provider gate. | true | 2026-12-11 |

## 3. Alternatives

- **ALT-001**: Write every raw metric event synchronously to a database. Rejected because request-path latency, cardinality, and database availability would affect measured application operations.
- **ALT-002**: Persist only storage usage or only the Metrics page. Rejected because the accepted scope includes every listed diagnostic history and app-wide clear.
- **ALT-003**: Offer a separate historical screen while current graphs reset on restart. Rejected explicitly; the existing graphs and accumulated data must restore automatically.
- **ALT-004**: Coarsen durable history to the ten-second flush interval or introduce rollups. Rejected; preserve current one-second samples and usage cadence.
- **ALT-005**: Create tables for each feature, metric, dimension, or process run. Rejected in favor of the two shared record/state stores and JSON payloads.
- **ALT-006**: Put filter/expiry fields inside JSON and scan/deserialise payloads. Rejected because it violates bounded indexed query/cleanup requirements.
- **ALT-007**: Stop recording indefinitely or grow buffering while a database is down. Rejected; retry with bounded resources and drop the oldest pending measurements.
- **ALT-008**: Clear only memory or synchronously delete the entire durable dataset. Rejected; memory-only clear resurrects data on restart and large synchronous deletes violate the bounded-work requirement.
- **ALT-009**: Replace Generation with a wall-clock clear timestamp. Not selected because generation cleanly fences already queued writes and does not depend on clock ordering.
- **ALT-010**: Add distributed writer coordination or cross-app tenancy. Rejected for initial scope; each app owns its database. A restart fence is not a distributed lease system.
- **ALT-011**: Use only an external telemetry backend. Existing OpenTelemetry export remains supported, but it does not implement the requested app-owned EF/LiteDB storage and automatic native-dashboard restoration.

## 4. Dependencies

- **DEP-001**: Existing Common.Utilities metrics, `Result` types, Common.Options configuration overlay/assignment tracking, Common.Serialization, TimeProvider, BackgroundWorkerService, ResourceBudget, and cancellation/deadline helpers.
- **DEP-002**: Existing `Application.Storage` descriptors, provider registrations, source aliases, collection coordinator, usage snapshot DTOs, and maintenance patterns. Do not change their native measurement qualification.
- **DEP-003**: Existing EF projects and their centrally pinned SQL Server/PostgreSQL/SQLite packages. Provider context selection and migrations stay with the host.
- **DEP-004**: Existing Infrastructure.LiteDB database registry, managed feature namespace, LiteDbDatabaseSession/Executor, LiteDbFeatureDatabase native commands, and v6 test fixtures. No new direct file lifetime or packaging policy.
- **DEP-005**: Existing Presentation.Web chart layouts/refresher, Metrics/Storage dashboards, source lifetimes, authenticated route groups, and source-specific codecs.
- **DEP-006**: Existing xUnit, Shouldly, NSubstitute, test clocks, WebApplicationFactory/TestServer, Testcontainers, and native provider access-plan tools in disposable qualification databases.
- **DEP-007**: Docker/external-service availability for SQL Server/PostgreSQL integration and full-scale tests. SQLite, LiteDB, and memory use disposable local resources. Missing resources mean unqualified/deferred tests, not a successful provider gate.

## 5. Files

All paths are repository-relative. New files are intentional creation targets; existing files must be inspected at execution time before editing.

| Identifier | Files | Purpose |
| --- | --- | --- |
| FILE-001 | `src/Common.Utilities/Metrics/Storage/MetricsStorageModels.cs`, `src/Common.Utilities/Metrics/Storage/IMetricsStorageProvider.cs`, `src/Common.Utilities/Metrics/Storage/IMetricsStorageSource.cs` | Shared inward-facing contracts and versioned envelopes. |
| FILE-002 | `src/Common.Utilities/Metrics/Storage/MetricsStorageOptions.cs`, `src/Common.Utilities/Metrics/Storage/MetricsStorageOptionsBuilder.cs`, `src/Common.Utilities/Metrics/Storage/MetricsStorageBuilderContext.cs`, `src/Common.Utilities/Metrics/Storage/MetricsStorageServiceCollectionExtensions.cs` | Configuration and provider/source registration. |
| FILE-003 | `src/Common.Utilities/Metrics/Storage/MetricsStorageIdentity.cs`, `src/Common.Utilities/Metrics/Storage/IMetricsStorageSource.cs` | Identity, cursor, payload, and byte validation. |
| FILE-004 | `src/Common.Utilities/Metrics/Storage/InMemoryMetricsStorageProvider.cs` | Default indexed provider. |
| FILE-005 | `src/Common.Utilities/Metrics/Storage/MetricsStorageSourceRegistry.cs`, `src/Presentation.Web/Dashboard/MetricsStorageHistory.cs`, `src/Common.Utilities/Metrics/Storage/MetricsStorageQueue.cs`, `src/Common.Utilities/Metrics/Storage/MetricsStorageCoordinator.cs` | Ownership, bounded publication, hydration, and global clear. |
| FILE-006 | `src/Common.Utilities/Metrics/Storage/MetricsStorageCaptureService.cs`, `src/Common.Utilities/Metrics/Storage/MetricsStorageWriterService.cs`, `src/Common.Utilities/Metrics/Storage/MetricsStorageMaintenanceService.cs`, `src/Common.Utilities/Metrics/Storage/MetricsStorageDiagnostics.cs` | Background lifecycle and status. |
| FILE-007 | `src/Common.Utilities/Metrics/MetricsServiceCollectionExtensions.cs` | Default storage and factory bridge to actual web sources. |
| FILE-008 | `src/Presentation.Web/Metrics/MetricsSnapshotService.cs`, `src/Presentation.Web/Metrics/PlatformMetricsSnapshotServices.cs` | Native app/HTTP aggregate source ports and restart merge. |
| FILE-009 | `src/Presentation.Web/Dashboard/DashboardSystemHistory.cs`, `src/Presentation.Web/Dashboard/DashboardMetricsHistory.cs`, `src/Presentation.Web/Dashboard/ServiceCollectionExtensions.cs`, `src/Presentation.Web/Dashboard/DashboardEndpoints.cs` | Shared source history, singleton registration, and cached endpoints. |
| FILE-010 | `src/Presentation.Web/Metrics/Dashboard/DashboardEndpoints.cs`, `src/Presentation.Web/Metrics/Dashboard/Pages/Index.cshtml`, `src/Presentation.Web/Metrics/Dashboard/Pages/Content.cshtml`, `src/Presentation.Web/Metrics/Dashboard/Pages/DashboardMetricsViewModel.cs`, `src/Presentation.Web/Dashboard/Pages/WorkloadCharts.cshtml` | Global clear, status, and restored graph rendering. |
| FILE-011 | `src/Presentation.Web.Jobs/Dashboard/DashboardEndpoints.cs`, `src/Presentation.Web.Messaging/Dashboard/DashboardEndpoints.cs`, `src/Presentation.Web.Queueing/Dashboard/DashboardEndpoints.cs`, `src/Presentation.Web.Orchestrations/Dashboard/DashboardEndpoints.cs` | Existing diagnostic history owner registration. |
| FILE-012 | `src/Presentation.Web.Storage/StorageDashboardMetrics.cs`, `src/Presentation.Web.Storage/Documents/Dashboard/DashboardEndpoints.cs`, `src/Presentation.Web.Storage/Blobs/Dashboard/DashboardEndpoints.cs`, `src/Presentation.Web.Storage/Files/Dashboard/DashboardEndpoints.cs`, `src/Presentation.Web.Storage/Pages/StorageUsageScript.cshtml` | Transfer history and usage refresh integration. |
| FILE-013 | `src/Application.Storage/Usage/IStorageUsageSnapshotWriter.cs`, `src/Application.Storage/Usage/StorageUsageCollectionCoordinator.cs`, `src/Application.Storage/Usage/StorageUsageSnapshotService.cs`, `src/Application.Storage/Usage/StorageUsageServiceCollectionExtensions.cs`, `src/Application.Storage/Usage/StorageUsageMetricsPublisher.cs` | Writer abstraction and typed persistence adapter. |
| FILE-014 | `src/Infrastructure.EntityFramework/Metrics/IMetricsDbContext.cs`, `src/Infrastructure.EntityFramework/Metrics/Entities/MetricsRecordEntity.cs`, `src/Infrastructure.EntityFramework/Metrics/Entities/MetricsStateEntity.cs` | Two-table host context model. |
| FILE-015 | `src/Infrastructure.EntityFramework/Metrics/EntityFrameworkMetricsStorageProvider.cs`, `src/Infrastructure.EntityFramework/Metrics/Entities/MetricsRecordEntity.cs`, `src/Infrastructure.EntityFramework/Metrics/EntityFrameworkMetricsStorageProvider.cs`, `src/Infrastructure.EntityFramework/Metrics/EntityFrameworkMetricsStorageProvider.cs`, `src/Infrastructure.EntityFramework/Metrics/ServiceCollectionExtensions.cs` | EF provider and registration. |
| FILE-016 | `src/Infrastructure.LiteDB/Metrics/LiteDbMetricsBuilderExtensions.cs`, `src/Infrastructure.LiteDB/Metrics/LiteDbMetricsStorageProvider.cs`, `src/Infrastructure.LiteDB/Metrics/LiteDbMetricsStorageProvider.cs`, `src/Infrastructure.LiteDB/Metrics/LiteDbMetricsStorageProvider.cs`, `src/Infrastructure.LiteDB/Metrics/LiteDbMetricsStorageProvider.cs`, `src/Infrastructure.LiteDB/Metrics/LiteDbMetricsStorageProvider.cs` | Separate native provider and indexes. |
| FILE-017 | `tests/Shared/Metrics/MetricsStorageProviderContractTestsBase.cs`, `tests/Shared/Metrics/MetricsTestTimeProvider.cs`, `tests/Shared/Metrics/MetricsTestTimeProvider.cs`, `tests/Shared/Metrics/MetricsStorageScaleFixture.cs`, `tests/Shared/Metrics/MetricsStorageScaleFixture.cs` | Shared provider and qualification behavior. |
| FILE-018 | `tests/Common.UnitTests/Utilities/Metrics/Storage/` | Contract/configuration, memory, queue/coordinator, worker, clear, and memory scale tests. |
| FILE-019 | `tests/Presentation.UnitTests/Web/Metrics/`, `tests/Presentation.UnitTests/Web/Dashboard/DashboardSystemHistoryTests.cs`, `tests/Presentation.UnitTests/Web/Dashboard/DashboardMetricsHistoryTests.cs`, `tests/Presentation.UnitTests/Web/Dashboard/metrics-charts.test.cjs` | Native restore and UI regression tests. |
| FILE-020 | `tests/Presentation.UnitTests/Web/Storage/StorageDashboardMetricsTests.cs`, `tests/Presentation.UnitTests/Web/Metrics/MetricsStorageRestartTests.cs`, `tests/Application.UnitTests/Storage/Usage/StorageUsagePersistenceTests.cs` | All feature/usage persistence. |
| FILE-021 | `tests/Infrastructure.IntegrationTests/EntityFramework/Metrics/`, `tests/Infrastructure.IntegrationTests/LiteDB/Metrics/` | Engine-specific common contract, reopen, race, and scale tests. |
| FILE-022 | `tests/Common.UnitTests/Common.UnitTests.csproj`, `tests/Infrastructure.UnitTests/Infrastructure.UnitTests.csproj`, `tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj` | Link shared metrics fixtures, following existing Shared/Profiling patterns. |
| FILE-023 | `docs/adr/0049-durable-metrics-storage.md`, `docs/specs/spec-common-metrics-storage.md` | Architecture and normative storage contract. |
| FILE-024 | `docs/features-metrics.md`, `docs/common-utilities.md`, `docs/features-storage-usage.md`, `docs/specs/spec-application-metrics-api.md`, `docs/features-infrastructure-litedb.md`, `docs/INDEX.md` | User-facing provider setup, semantics, and links. |
| FILE-025 | `docs/assets/dashboard/04-metrics-metrics.png`, `docs/assets/dashboard/metrics/routes.png`, `docs/assets/dashboard/metrics/` | Fictional current dashboard captures. |
| FILE-026 | `plan/pln-feature-durable-metrics-storage-1.md` | This plan and actual execution status. |

Paths in task and file tables are explicit repository-relative creation or edit targets. Directory targets contain the individual test files named in their tasks.

## 6. Testing

### Required behavior and provider contracts

- **TEST-001**: Common configuration/identity contracts: exact defaults and precedence, all fluent setters, invalid/overflow durations, key/cursor normalization, payload bytes, one explicit provider, and no outward Common references.
- **TEST-002**: The same provider cases run on all five targets: point/checkpoint round-trip, idempotent retries, older checkpoint rejection, exact scoped reads, monotonic keyset pages, empty/missing streams, equal-time ties, byte/record limits, expired reads, and stale generation/run rejection.
- **TEST-003**: Buffer ownership: enforce combined queued/in-flight/retrying charges, preserve immutable IDs, oldest-pending eviction, oversized single-record rejection, replacement of only superseded checkpoints, and accurate drop counters.
- **TEST-004**: Startup merge: preseed a provider, create a new source container, emit new metrics before restore completes, and verify persisted + early + subsequent measurements exactly once, including histogram sum/count/max and seconds/ms normalization.
- **TEST-005**: Actual live state: restart after a captured active request/work item, begin/complete new work, and assert actual nonnegative live counts, real process uptime, and correct continued HTTP App totals.
- **TEST-006**: Graph restore: save 900 one-second points, advance the clock by three hours, reopen, and verify all latest unexpired points appear with original timestamps and a gap. Append new points, keep the point limit, and verify no fake zero downtime, re-ingestion of rates, extra timers, or browser-driven capture.
- **TEST-007**: Usage round-trip: all fields of documents/blobs/files and each supported scope survive, including nullable unknown values, directories, original/stored bytes, compression ratio, physical sizes, partial/stale state, source aliases, and quality. Initial restored current usage is stale; historical recorded state is preserved.
- **TEST-008**: Clear races: capture before clear, block provider write, clear, release the old write, and reopen. Old data remains absent from every source and provider. Test a retry whose transaction committed before its acknowledgement failed and a second retry with the same ClearId.
- **TEST-009**: Graceful stop/outage: close capture before drain, flush final accepted checkpoints/history, cancel within ShutdownTimeout, keep recorder/request behavior successful during provider failures, and bound backend recovery attempts.
- **TEST-010**: Retention: observation + seven-day expiry is unchanged by delayed flush/retry. Reads omit expired records before cleanup. Sweep deletes only eligible candidates, respects batch/time budgets, handles a refreshed checkpoint, continues a backlog promptly, and leaves control state intact.
- **TEST-011**: EF model checks: only two metrics entities/tables, correct indexes and text/numeric mappings on all three engines, context scope validation, no ambient transaction participation, no automatic schema deletion, and no metrics model-builder registration.
- **TEST-012**: LiteDB checks: two feature collections, no constructor file opening, registry-owned lifetime, prefix isolation, native scalar index selection, no full enumeration/materialization, bounded native synchronous commands, and actual file reopen.
- **TEST-013**: Existing pages and tools: all four Metrics tabs, System diagnostics, four workload diagnostic pages, three transfer pages, and three usage pages retain current paths/views/preferences and show restored data. Clear protects origin/auth and resets all registered stores.
- **TEST-014**: Source registration: services added in different orders, AddMetrics absent/disabled with usage enabled, duplicate AddDashboard and AddMetrics ensure calls, source disposal, late registration, and custom read services. Exactly one source/listener/timer per existing owner.
- **TEST-015**: Original collection protections remain: no full item table scans, supported providers/capability flags unchanged, no SQLite aggregate collection enabled, cached dashboard refresh, and original sampling/size metadata tests continue passing.
- **TEST-016**: Schema independence: no generic tag index table, no JSON predicates/ordering/grouping, no business record persistence, and source-owned versioned payloads preserve all data needed by current projections.
- **TEST-017**: JavaScript: old responses ignored after clear, graph objects retained across refresh, one refresh schedule, failure/cancel recovery, restored gaps/units/themes, and proper disposal. Run the existing refresher/state suites as well as changed metrics tests.

### Scale profiles and measurable gates

- **TEST-018**: Shared full-scale profile uses deterministic seed 417029, 1,000 stream descriptors, valid version-1 payloads of exactly 256 UTF-8 bytes with distinct observation values, and at least 5,000,000 History rows plus current checkpoints. Include unexpired, expired, and retired-generation partitions and separately verify each operation with no eligible row. Run at 100,000, 1,000,000, and 5,000,000 records. A separate 100,000-record profile uses 16,384-byte payloads. Stream seeding in batches of at most 512 records/4 MiB; verify exact counts through test-only indexed/native metadata, not a production full count.
- **TEST-019**: Full proof is opt-in with `BDK_METRICS_STORAGE_PROOF=1`. `BDK_METRICS_STORAGE_TARGET` is exactly one of `memory`, `sqlserver`, `postgres`, `sqlite`, `litedb`. `BDK_METRICS_STORAGE_SMOKE=1` selects 100,000 only and never qualifies a target. Memory full-scale overrides capacity to at least 5,100,000 records and accounted storage budget to 17,179,869,184 bytes; report actual peak/RSS/owned data. Allocate retained records normally rather than using a fake storage provider.
- **TEST-020**: At each scale, probe exact latest/missing reads; latest-900 history through byte-bounded pages; checkpoint source pages; append/upsert/retry of a 512-record batch; empty and due expiry batches; retired generation cleanup; reopen/restore; clear with pending old data. Per provider command materialize at most the configured page/batch limit plus one lookahead, and enforce byte budgets. No history/source checkpoint operation enumerates all retained History rows.
- **TEST-021**: Capture SQL Server actual query plans/logical reads, PostgreSQL EXPLAIN ANALYZE BUFFERS, SQLite EXPLAIN QUERY PLAN, and LiteDB native plan/index diagnostics for the exact bounded operations. Reject a metrics base-table/collection scan or unbounded sort; SQL index seeks/scans must be bounded by exact prefixes and row limits. Memory provider test instrumentation counts index candidate visits. For the standard profile, history candidate visits are at most requested rows plus one, and checkpoint/expiry visits are at most their configured batch/page size plus one. B-tree descent is recorded separately from candidate visits.
- **TEST-022**: Measure idle, writing, expiry-backlog, and clear-recovery foreground impact for three repeats after warmup. Compare stable median p95/p99 of representative recording/read operations against the same scale without maintenance. p95 increase must be at most max(2 ms, 5% baseline) and p99 at most max(5 ms, 10% baseline); no application errors or metrics table locks blocking measured foreground operations. Extra retained working heap after 100 repeated fixed-size operations is at most 64 MiB after collection, excluding deliberately retained data and active source state; queues/pages remain within configured accounting. Record hardware, sample counts, latencies, allocations, DB pages, payload bytes, and dropped records. These are execution gates, not current claims.
- **TEST-023**: Store JSON evidence under `artifacts/metrics-storage/qualification/<target>/` with source SHA, runtime/package/engine versions, seed/profile/record count, configured limits, index plans, candidate counts, query rows/bytes, timings/allocations, clear/restore results, and qualified boolean. A target qualifies only after the 5-million run, common contract, and every bounded-operation gate passes. Failures require fixes and rerun; no silent cap reduction or provider omission.

### Sequential execution commands

Run these from the repository root after implementation. Run one command at a time; unit/integration builds must not overlap. For later commands after the initial build, `--no-build` is allowed only if no relevant source has changed.

~~~bash
dotnet restore bITdevKit.slnx
dotnet build bITdevKit.slnx --no-restore -p:OpenApiGenerateDocuments=false --nologo
dotnet test tests/Common.UnitTests/Common.UnitTests.csproj --no-build --filter 'FullyQualifiedName~Metrics' --nologo
dotnet test tests/Application.UnitTests/Application.UnitTests.csproj --no-build --filter 'FullyQualifiedName~Storage.Usage' --nologo
dotnet test tests/Presentation.UnitTests/Presentation.UnitTests.csproj --no-build --filter 'FullyQualifiedName~Web.Metrics|FullyQualifiedName~Web.Dashboard|FullyQualifiedName~Web.Storage' --nologo
node --test tests/Presentation.UnitTests/Web/Dashboard/*.test.cjs
dotnet test tests/Infrastructure.UnitTests/Infrastructure.UnitTests.csproj --no-build --filter 'FullyQualifiedName~Metrics' --nologo
dotnet test tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj --no-build --filter 'FullyQualifiedName~MetricsStorage&Category!=MetricsStorageScale' --nologo
BDK_METRICS_STORAGE_PROOF=1 BDK_METRICS_STORAGE_TARGET=memory dotnet test tests/Common.UnitTests/Common.UnitTests.csproj --no-build --filter 'Category=MetricsStorageScale' --nologo
BDK_METRICS_STORAGE_PROOF=1 BDK_METRICS_STORAGE_TARGET=sqlserver dotnet test tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj --no-build --filter 'Category=MetricsStorageScale' --nologo
BDK_METRICS_STORAGE_PROOF=1 BDK_METRICS_STORAGE_TARGET=postgres dotnet test tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj --no-build --filter 'Category=MetricsStorageScale' --nologo
BDK_METRICS_STORAGE_PROOF=1 BDK_METRICS_STORAGE_TARGET=sqlite dotnet test tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj --no-build --filter 'Category=MetricsStorageScale' --nologo
BDK_METRICS_STORAGE_PROOF=1 BDK_METRICS_STORAGE_TARGET=litedb dotnet test tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj --no-build --filter 'Category=MetricsStorageScale' --nologo
git diff --check
~~~

Use current repository fixture opt-ins required by each provider and save their values in evidence. Do not claim skipped tests passed. Runtime sample verification, when requested, must inspect startup behavior and preserve existing seeded catalogs; documentation captures use a fictional host and fictional data.

## 7. Risks & Assumptions

- **RISK-001**: The main correctness risk is replaying restored or pre-clear observations as new data. Immutable IDs, source watermarks, generation/run fencing, checkpoint authority, and explicit restore-origin handling are mandatory.
- **RISK-002**: A provider can accidentally restore correct-looking cumulative values while losing metrics recorded during startup. TEST-004 blocks this by recording before, during, and after hydration.
- **RISK-003**: Existing histories are owned inside Presentation and several are constructed manually during endpoint mapping. Register their actual instances and remove duplicated independent retention ownership; otherwise global clear and restore will remain partial.
- **RISK-004**: LiteDbKeyedCollection enumeration materializes a collection and some existing profiling graph helpers process complete graphs. Reuse their ownership/transaction patterns, not their data access shape.
- **RISK-005**: JSON reduces table count but large envelopes increase copying and storage. Enforce payload/page byte limits, preserve scalar query headers, and stream restore. Do not discard fields silently to fit a payload.
- **RISK-006**: A crash or backend outage can lose accepted-but-unflushed history; oldest-pending eviction is an accepted policy, not guaranteed durable delivery. Counters and persisted checkpoint recovery must report the actual boundary.
- **RISK-007**: Retaining five million records can require substantial disk/RAM. Full qualification is separate from routine tests, runs sequentially, and reports actual resource use. Smoke success does not establish full-scale support.
- **RISK-008**: Expiry and clear candidate selection can race a refreshed checkpoint. Eligibility must be rechecked in the delete command; a cursor cannot be a substitute for that check.
- **RISK-009**: Ambiguous clear acknowledgements can lead to false success or stale writes. Preserve ClearId and reconcile the control row before resuming the affected generation.
- **RISK-010**: Runtime clocks can move and processes can restart in the same bucket. Ordered identities, capture sequence, run fences, actual timestamps, and gap rendering must not depend solely on wall-clock comparison.
- **RISK-011**: LiteDB is currently prerelease and non-packable in this repository. Implement and qualify the provider under the existing policy; do not promise a new package release.
- **ASSUMPTION-001**: Each configured metrics database is owned by one application, with one active process writer for this version. Restart fencing protects old requests but is not distributed multi-instance coordination.
- **ASSUMPTION-002**: Native process statistics remain current-process statistics; durable App and HTTP aggregates and graph observations provide cross-restart continuity. This does not restore obsolete active work.
- **ASSUMPTION-003**: Application owners add the two new EF tables to migrations. Existing in-memory state requires no data migration. Payload version 1 is introduced now; unsupported future versions surface a safe partial-restore status instead of arbitrary type loading.
- **ASSUMPTION-004**: Defaults not prescribed in the interview are the explicit CFG limits in this plan. Keep them configurable and document measured qualification results rather than retroactively presenting them as user-specified limits.

## 8. Related Specifications / Further Reading

All references below exist at plan creation. Source line anchors identify the inspected baseline and can move during execution.

- [Repository guidance](../AGENTS.md), [authoritative coding/architecture guidance](../.github/copilot-instructions.md), [documentation index](../docs/INDEX.md), and [README workflows](../README.md).
- [Clean Architecture ADR](../docs/adr/0001-clean-onion-architecture.md) and [modular monolith ADR](../docs/adr/0003-modular-monolith-architecture.md).
- [Existing Metrics feature](../docs/features-metrics.md), [current metrics API specification](../docs/specs/spec-application-metrics-api.md), and [Common Utilities](../docs/common-utilities.md).
- [Storage usage snapshots](../docs/features-storage-usage.md), [storage usage ADR](../docs/adr/0047-storage-usage-snapshots.md), and [file usage ADR](../docs/adr/0048-file-storage-usage-snapshots.md).
- [Shared metrics registration](../src/Common.Utilities/Metrics/MetricsServiceCollectionExtensions.cs), method AddMetrics/TryAddWebMetricsServices.
- [App accumulator owner](../src/Presentation.Web/Metrics/MetricsSnapshotService.cs), baseline lines 126/137/162, methods GetSnapshot/RecordMeasurement/Clear.
- [HTTP tracker and runtime service](../src/Presentation.Web/Metrics/PlatformMetricsSnapshotServices.cs), types AspNetMetricsTracker/AspNetMetricsSnapshotService/DotNetMetricsSnapshotService.
- [Current runtime history](../src/Presentation.Web/Dashboard/DashboardSystemHistory.cs) and [workload history](../src/Presentation.Web/Dashboard/DashboardMetricsHistory.cs), methods Snapshot/Capture/Record.
- [Usage coordinator](../src/Application.Storage/Usage/StorageUsageCollectionCoordinator.cs), baseline line 11, and [current usage registration](../src/Application.Storage/Usage/StorageUsageServiceCollectionExtensions.cs).
- [EF profiling registration](../src/Infrastructure.EntityFramework/Profiling/ServiceCollectionExtensions.cs), [host context interface](../src/Infrastructure.EntityFramework/Profiling/IProfilingDbContext.cs), and [model configuration](../src/Infrastructure.EntityFramework/Profiling/ProfilingModelBuilderExtensions.cs).
- [LiteDB provider registration](../src/Infrastructure.LiteDB/Profiling/LiteDbProfilingBuilderExtensions.cs), [owned native command API](../src/Infrastructure.LiteDB/Durable/LiteDbFeatureDatabase.cs), and [keyed collection enumeration implementation](../src/Infrastructure.LiteDB/Durable/LiteDbKeyedCollection.cs).
- [Maintenance worker](../src/Application.Storage/Maintenance/StorageMaintenanceBackgroundService.cs) and [retention options](../src/Application.Storage/Retention/StorageRetentionOptions.cs).
- [Existing scale proof pattern](../tests/Infrastructure.IntegrationTests/EntityFramework/Storage/Usage/StorageUsagePerformanceTests.cs) and [shared profiling contract pattern](../tests/Shared/Profiling/ProfilingStorageContractTestsBase.cs).
