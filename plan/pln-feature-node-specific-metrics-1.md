---
goal: 'Make durable metrics node-aware, coordinate shared-resource collection, and reuse one identity service with Profiling'
version: '1.0'
date_created: '2026-12-11'
last_updated: '2026-12-12'
owner: 'bITdevKit maintainers'
status: 'Completed'
tags: ['feature', 'metrics', 'profiling', 'nodes', 'storage', 'broadcasting', 'dashboard']
---

# Introduction

![Status: Completed](https://img.shields.io/badge/status-Completed-green)

Capture node and process-run identity with every measurement. Let the Metrics dashboard query a logical node, one of its runs, or all nodes from the configured storage provider. Include shared application resources once in every view, independently of the selected node. Use one identity service for Metrics and Profiling, fenced resource collectors, and transient Broadcast controls for application-wide pause and resume.

This plan captures the completed design interview and the related review follow-ups. Its requirements are self-contained. The inspected baseline is commit `44d874c2e`. Implementation is complete under the user-accepted latency disposition recorded below. Preserve unrelated working-tree changes.

Implementation and documentation are complete. The normal solution build passes with zero warnings and errors. The five complete unit suites pass 11,365 tests, the affected integration suite passes 491 tests, and all 114 JavaScript tests pass. Existing proof-only skips remain separate from passed tests. All five metrics providers pass their standard profile through five million retained history records and their separate wide profile.

TASK-059 is complete with the user's explicit acceptance of small millisecond-level latency differences. All four final usage profiles completed native sampling and bounded-I/O checks for their six actual datasets. Foreground comparisons cover 12 of 24 dataset stages, with three counterbalanced pairs per measured stage. The existing fail-fast harness skipped later foreground comparisons after timing misses. Those stages remain unmeasured; the four raw usage qualification flags remain false. Correctness, native capability, I/O bounds, minimum actual operations, and positive durable publication pass for the measured stages. No skipped stage or catalog-only result is counted as foreground qualification.

The user authorized short defaults of 10 seconds warmup and 30 seconds measured. The final SQL Server document/blob profile uses extended 30-second/120-second windows; the other profiles use short windows. Eight workers, one-second native collection and durable capture, ten-second flushes, and original raw thresholds are preserved. The production usage interval remains 30 seconds. Commands, actual binary hashes, raw failures, accepted-result receipts, coverage limits, and the bounded verification summary remain under `artifacts/metrics-storage/node-specific/`. Further timing reruns were stopped at the user's instruction.

The completed [durable metrics plan](pln-feature-durable-metrics-storage-1.md) remains the baseline for persistence, retention, asynchronous recording, clear, and charts. This plan replaces its single-writer restriction, process-local dashboard read model, and restart hydration into the current process's cumulative counters. Retained runs contribute through provider queries instead. No compatibility layer or migration from the current metrics or Profiling identity layout is required.

## 1. Requirements & Constraints

### Agreed behavior

- **REQ-001**: Introduce one feature-neutral identity service in Common. Metrics and Profiling consume the same descriptor. Either feature works when the other is absent.
- **REQ-002**: `NodeId` identifies a logical node across restarts. Default to the normalized machine name. Support an explicit override through appsettings and a fluent builder.
- **REQ-003**: Generate a new `RunId` for each process start. Capture host name, display name, process ID, actual process start time, and application version through the same service. Concurrent processes may share a `NodeId`; their runs, checkpoints, and process metadata remain independent.
- **REQ-004**: Store node and run metadata with every provider. Shared EF storage supports concurrent application nodes and cross-node reads. In-memory and native Direct-mode LiteDB expose only the records available in their local store.
- **REQ-005**: Assign process CPU and memory, HTTP activity, operation counts and durations, transfer counts, and bytes transferred to the producing node and run. Do not assign stored inventory or database allocation to the collector node.
- **REQ-006**: Assign stored document, blob, and file inventory, original and stored payload bytes, compression ratios, and physical database allocation to an identified shared resource. Keep collector node and run as provenance. Local disk measurements remain node-specific unless the producer explicitly declares the disk shared.
- **REQ-007**: Custom metrics default to node and run ownership. Provide an explicit resource-ownership API. Ownership is independent of existing feature, client, container, document-type, location, and route dimensions.
- **REQ-008**: Include every shared application resource exactly once in every node or run view and in All nodes. Do not limit shared resources to those observed or configured on the selected node.
- **REQ-009**: Allow one eligible collector for each shared physical resource. Use short renewable provider-backed leases with fencing and automatic takeover. Keep existing background services. Do not require Jobs or Broadcasting for periodic measurement.
- **REQ-010**: Export shared-resource gauges to the .NET Meter only on the active collector. Tag them with resource identity. Other nodes render persisted shared observations without re-exporting them. Never read a provider from a Meter callback.
- **REQ-011**: Default the Metrics dashboard to the current logical node across retained runs. Offer an optional Run filter and All nodes. Resolve the default once and preserve the explicit selection across tabs, refreshes, links, and load-balanced requests.
- **REQ-012**: Query persisted provider data for every dashboard selection, including the current node. Use bounded indexed queries and a short bounded cache. Accept flush, cache, and refresh lag. Page refresh must not measure feature tables or force a flush.
- **REQ-013**: Sum additive counts and bytes across selected runs. Compute duration averages from duration sum and count; combine maxima using maximum. Keep non-additive gauges such as CPU percentage separate by node and run. Include each shared resource once. Expose incomplete, stale, unavailable, and missing data instead of inventing zeros or complete totals.
- **REQ-014**: The collection and storage switches on every Metrics tab apply to all currently active application nodes through Broadcasting. Reuse Profiling's target-snapshot, validation, idempotency, and per-node result patterns. Report partial delivery; do not claim atomic deployment-wide success.
- **REQ-015**: Code-level `Enable`, `Disable`, `Suspend`, and `SuspendAsync` remain local. A dashboard resume cannot lift an explicit local disable or an active local suspension.
- **REQ-016**: Global pause and resume are ad hoc and transient. Do not persist desired control state or synchronize it to joining processes. A new or restarted process uses its startup configuration. Control delivery remains possible while metrics storage is paused.
- **REQ-017**: Clear all metrics across every node, run, and shared resource in the application's provider, regardless of current filters. Require an explicit label and confirmation. Advance a durable clear fence before resetting local caches through Broadcasting. Delayed or disconnected writers must not restore cleared measurements. Preserve collection and storage pause state.
- **REQ-018**: Keep node and run metadata while active or referenced by retained measurements. Use the existing bounded retention worker to remove inactive, unreferenced metadata. Historical runs remain selectable. Display measurement freshness separately from process liveness.
- **REQ-019**: Preserve asynchronous Collect snapshot tools for documents, blobs, and files. A request accepted on another node must reach an eligible resource collector through provider-backed background coordination, without a mandatory Broadcasting dependency. Subsequent refreshes display the published result; the request does not synchronously measure or flush.
- **REQ-020**: Preserve existing `bdk_<feature>_<measurement>` names, including `blobstorage`, `documentstorage`, `filestorage`, and `storagepermalinks`. Add ownership dimensions without renaming instruments or adding namespace-qualified document display names.
- **REQ-021**: Preserve all existing persisted sources: App aggregates; .NET and ASP.NET histories; HTTP and route statistics; System and Workload histories; Jobs, Messaging, Queueing, and Orchestrations diagnostics; storage transfer diagnostics; and typed document, blob, and file usage histories.
- **REQ-022**: Fix the four outstanding review findings: timestamp durations recorded across a collection pause, gauge updates discarded during a pause, unmatched HTTP completion decrementing another active request, and charts connecting across a missing one-second observation.
- **REQ-023**: Retain configurable collection and storage enablement, intervals, timeouts, retention, and bounded buffering. The agreed default usage collection interval is 30 seconds. Correct the current five-minute default in `StorageUsageCollectionOptions.Interval` and align its examples and documentation.
- **REQ-024**: Keep the removed metrics qualification document removed. Store execution evidence under ignored `artifacts/metrics-storage/`, outside documentation.

### Boundaries and operational constraints

- **CON-001**: One application owns its metrics database. Do not add tenancy, database-per-node requirements, a distributed time-series backend, historical rollups, or downsampling.
- **CON-002**: Keep storage contracts and orchestration in `src/Common.Utilities/Metrics/Storage/`. Infrastructure implements them. Application and Presentation own their typed payloads and aggregation. Preserve inward project dependencies.
- **CON-003**: Keep exactly two EF sets, `IMetricsDbContext.MetricsRecords` and `IMetricsDbContext.MetricsState`, and two tables, `__Metrics_Records` and `__Metrics_State`. Put new run metadata and coordination rows in the state table. Native LiteDB retains its managed `records` and `state` collections.
- **CON-004**: Configure metrics entities using annotations on the entity types. Do not add metrics `OnModelCreating` calls or model-builder helpers. Put scalar query columns and indexes on the types. JSON holds bounded source payloads and metadata that are not used in predicates or sorting.
- **CON-005**: Foreground business recording performs no provider I/O and never waits for storage capacity. Retain bounded queues, byte accounting, retry backoff, loss reporting, and bounded shutdown. Node identity is cached; it is not resolved through database queries per operation.
- **CON-006**: Use indexed seeks and bounded batches for measurement reads, node catalogs, leases, cleanup, and provider queries. No full metrics-table or LiteDB collection materialization, unbounded distinct/group operations, or feature-table scans. Qualification must cover at least five million real retained records.
- **CON-007**: Resource ownership is distributed only when the selected metrics provider supports shared coordination. Memory and native LiteDB coordinate their local owner only. Do not claim cross-process exclusion for separate local stores. SQL Server and PostgreSQL are the shared multi-node deployment targets; retain SQLite's metrics persistence contract and its engine-specific write limits.
- **CON-008**: Preserve bounded metadata sampling and system-catalog queries for supported SQL document, blob, and file usage collectors. SQLite and in-memory usage collection remain unsupported. Do not add exact item counts, encryption-overhead accounting, or per-folder file dimensions.
- **CON-009**: Preserve one-second history resolution and original observation timestamps. Restart and retry do not extend measurement lifetime. Keep default flush at 10 seconds, durable retention at seven days, and sweep interval at five minutes.
- **CON-010**: No backward compatibility is required for public identity contracts, persisted envelopes, schemas, archive identity formats, or affected routes. Detect unsupported schemas clearly. Do not automatically delete, recreate, or migrate live application databases.
- **CON-011**: Use the existing `BackgroundWorkerService` infrastructure, cancellation, command deadlines, ambient-transaction suppression, scoped EF contexts, and native LiteDB ownership. Do not add a Jobs dependency, a second sampler per source, or a new storage package.
- **CON-012**: Preserve unrelated workspace changes. Run builds and tests sequentially. Audit public visibility, XML documentation with examples, declaring types, nullability, and formatting for every edited API.
- **SEC-001**: Keep all control and clear POSTs behind dashboard authorization, same-origin validation, and the existing action-header checks. Keep Broadcast operational authorization and configured application scopes. View filters never limit or grant mutation authority.
- **SEC-002**: Persist only bounded operational identity metadata. Never expose connection strings, credentials, raw item identifiers, local paths, or arbitrary payloads. Resource identities are opaque hashes; explicit physical-store aliases must not contain secrets.
- **SEC-003**: Validate owner combinations, lengths, enum values, timestamps, finite measurements, byte budgets, schema versions, and query-bound cursors. Reject malformed or mismatched run filters before provider access.
- **PAT-001**: Reuse `MetricsStorageIdentity` length-prefixed hashing and continuation validation. Reuse provider-selection semantics: identical registration is harmless, conflicting explicit providers fail configuration.
- **PAT-002**: Reuse `RuntimeProfilingBroadcastService` target snapshots and existing Broadcasting transport, registry, deduplication, and delivery outcomes. Keep transport identity distinct from logical `NodeId`; two runs on one machine must remain separately addressable.
- **PAT-003**: Reuse dashboard filters, refresher lifecycle, chart helpers, UTC rendering, and missing-data behavior. Keep the node/run selection visible on all Metrics tabs and distinguish global commands from selected-node views.

### Identity contract

Add `NodeRun` and `INodeIdentityProvider` under `src/Common.Abstractions/Hosting/`. `INodeIdentityProvider.GetCurrent()` returns the immutable current descriptor. Add `NodeIdentityOptions`, `NodeIdentityOptionsBuilder`, `NodeIdentityProvider`, and `NodeIdentityServiceCollectionExtensions` under `src/Common.Utilities/Hosting/`.

| Field | Definition |
| --- | --- |
| `NodeId` | Logical string identity, 1 to 128 characters. Normalize machine-name defaults and explicit values using invariant lowercase, ASCII letters and digits, collapsed underscores for other characters, and trimmed leading/trailing underscores. Reject an empty result or a result longer than 128 characters. Do not add `bdk_` or silently truncate identity. |
| `RunId` | Non-empty GUID created once per process start and reused by every feature. Use the complete GUID for storage and routing. A short display value is not a unique key. |
| `HostName` | Original machine name, bounded to 128 characters without splitting a surrogate pair. |
| `DisplayName` | Optional configured label, defaulting to host name, with the same bound. |
| `ProcessId` | Actual current process ID. |
| `ProcessStartedUtc` | Actual UTC process start time, not the identity service's construction time. |
| `ApplicationVersion` | Optional configured value, otherwise entry-assembly informational version, then assembly version, then an empty value. Bound to 128 characters. |

`services.AddNodeIdentity(configuration.GetSection("NodeIdentity"), configure)` applies defaults, configuration, then explicit fluent values. Feature registration ensures the default service without overwriting explicit settings. Freeze and validate configuration before hosted services start. Use a process-cached run identity and a singleton descriptor per host; tests can inject deterministic descriptors. Metrics and Profiling must return the same descriptor independent of registration order. Remove Profiling's duplicate identity provider and configuration fields instead of retaining forwarding shims.

For example, `BUILD-01.example` becomes `build_01_example`. Two processes configured with `NodeId = "worker_a"` intentionally form one logical node and still retain different `RunId` values. Do not infer identity equivalence from host name or PID.

### Ownership and aggregation contract

Add `MetricsOwnershipKind.NodeRun` and `MetricsOwnershipKind.SharedResource`. Add an immutable `MetricsOwner` value with factories for the current run and an explicit resource. Carry `NodeId`, `RunId`, and `ResourceId` as scalar envelope fields, plus `CollectedByNodeId` and `CollectedByRunId`. Node ownership requires node and run and forbids a resource. Shared ownership requires a resource; its collector fields identify provenance and never control view inclusion.

Keep `MetricsStorageScopeKind` for existing dimensions. A document-type estimate can have shared-resource ownership and document-type scope simultaneously. Resource identity uses the existing resolved provider, catalog, and physical feature-table layout, with `PhysicalStoreId` overrides for equivalent connection aliases. Include the feature/table group so document and blob allocations in one database remain distinct feature resources. Do not derive identity from process-local registration order or secrets.

| Measurement | Owner | Combining selected runs or nodes |
| --- | --- | --- |
| Operation and HTTP cumulative counts, bytes transferred | Node and run | Sum the latest retained contribution from each selected run once. Never sum cumulative history points. |
| Duration observations | Node and run | Combine sum and count for weighted mean. Maximum is the largest maximum. Preserve available histogram information; do not average percentiles. |
| Throughput and other rates | Node and run | Derive from compatible time-bucket deltas and elapsed time. Do not differentiate across a restart, a pause, or a clear. |
| CPU percentage, process memory, active work, and other non-additive gauges | Node and run | Separate series and per-run values. Do not synthesize one summed CPU percentage or restore active work into a new process. |
| Stored inventory, payload bytes, physical allocation | Shared resource | Select the newest valid resource observation. Include the resource once across collector transitions. Sum only disjoint resources with compatible dimensions and complete coverage. |
| Compression ratio | Shared resource | Derive stored bytes divided by original bytes from the selected totals. An unknown input produces an unavailable ratio. Do not average ratios. |
| Local disk usage | Node and run by default | Keep separate by owner. An explicit shared-resource producer opts into resource deduplication and ownership. No new disk collector is required by this plan. |

Old runs remain query contributions and history. Never hydrate another run's cumulative counters into a fresh run's accumulator and then persist them under the new `RunId`. Within one run, retry and reconnect preserve sequence watermarks and idempotence. New runs start their process-local counters and active-work state independently.

### Two-store layout and fencing

The following is the target logical layout. Scalar properties participate in annotations and indexes. Keep source JSON opaque to providers. Use equivalent indexed structures in memory and native LiteDB.

| Store | Scalar query and coordination fields | JSON |
| --- | --- | --- |
| `__Metrics_Records` | Existing record ID, generation, checkpoint/history kind, source, stream, feature, instrument, dimension keys, observation/expiry, sequence, and payload size/version. Add ownership kind, hashed owner key, logical node ID, owner run ID, resource ID, and collector node/run. | Existing bounded source payload. |
| `__Metrics_State`, `Global` row | Hashed string ID, row kind, schema version, active clear generation, last clear ID/time, concurrency token. This row has no global writer or pause policy. | Empty or bounded schema metadata. |
| `__Metrics_State`, `RunWriter` rows | Hashed ID per `RunId`, logical node ID, run ID, writer token, generation acknowledgement, writer-lease expiry, last seen, latest referenced measurement expiry, metadata expiry, concurrency token. | Immutable `NodeRun` descriptor and bounded source/capability metadata. |
| `__Metrics_State`, `ResourceLease` rows | Hashed ID per resource, feature, resource ID, generation, owner node/run, token, increasing fence, lease expiry, latest referenced observation expiry, concurrency token. One coalesced pending collection request ID with requested/expiry times and last-completed request ID/time. | Bounded display and physical-source metadata. |

Replace the state table's singleton integer key with a hashed string key and explicit row kind. Do not add a third metrics table or an `IMetricsDbContext` node set. Keep Profiling's own persistence model separate while reusing the common identity descriptor.

Record and stream identities include generation, source, ownership, complete node/run or resource identity, instrument, and dimensions. Shared-resource stream identity excludes collector identity so takeover continues the same resource history. Checkpoint IDs stay stable within their owner and generation. History IDs retain capture sequence and observation identity for retries.

Add indexes for owner/source checkpoints, node/run selection, resource checkpoints, stream/time history, and generation/expiry cleanup. Use hashed equality prefixes to keep compound indexes within provider key-width limits. State indexes cover row-kind/node/run catalog seeks, feature/resource lookup, pending-request expiry, and metadata expiry. Queries select node records and shared-resource records separately rather than using a broad ownership `OR`. No predicate or sort deserializes JSON.

Opening or renewing run B must not invalidate run A, including when both share one `NodeId`. Admission validates the clear generation and the calling run's token. Shared-resource writes also validate the captured resource token and fence, not a newly acquired token applied to an old observation. Clear and write admission have a defined transaction ordering. Keep transactions bounded and do not update a singleton global writer token on every batch.

Global clear advances generation once for an idempotent `ClearId`. All reads exclude older generations immediately. A writer discovering a changed generation discards old queued/retrying captures, resets accumulators and histories, and acknowledges the new generation before collecting or publishing fresh data. It must not relabel old counters with the new generation. Keep active identity metadata, retire inactive metadata, and remove old records through indexed maintenance.

Use the shared database's UTC clock for EF resource and writer lease decisions. Use `TimeProvider` for memory and native local ownership. Fences increase on takeover, and expired owners cannot write or export. No database lock is held while sampling a resource, executing business work, waiting in a queue, or rendering a page.

### Configuration and bounded queries

The existing user-selected flush, retention, and sweep defaults stay unchanged. Usage interval is corrected to the agreed 30 seconds. Values marked implementation default below make the plan executable; they were not additional interview choices. Expose new options in configuration and matching fluent builders, and validate them before workers start.

| Identifier | Option | Default | Validation and use |
| --- | --- | --- | --- |
| CFG-001 | `NodeIdentity:NodeId` | Normalized machine name | Identity rules above. Optional override. |
| CFG-002 | `Metrics:Storage:FlushInterval` | 10 seconds | Existing behavior and bounds. |
| CFG-003 | `Metrics:Storage:Retention` | 7 days | Based on original observation time. |
| CFG-004 | `Metrics:Storage:SweepInterval` | 5 minutes | Existing bounded maintenance schedule. |
| CFG-005 | Usage `Enabled`, `Interval`, `CollectionTimeout` | `true`, 30 seconds, 10 seconds | Preserve startup jitter, short lock timeout, sample limits, and capability checks. |
| CFG-006 | `Metrics:Storage:WriterLeaseDuration`, `WriterRenewInterval` | 60 seconds, 20 seconds | Implementation default. Positive durations, renew interval less than half the lease. Renewal is background work and stops while storage is paused. |
| CFG-007 | `Metrics:Storage:ResourceLeaseDuration`, `ResourceRenewInterval` | 30 seconds, 10 seconds | Implementation default. Positive, renew less than half the lease. Renew during long collection and while retaining ownership between cycles. |
| CFG-008 | `Metrics:Storage:QueryCacheDuration`, `QueryCacheEntries`, `QueryCacheBytes` | 1 second, 128, 16 MiB | Implementation default. Per-host bounded cache, keyed by provider, generation, selection, view, time range, and cursor. Never overlay unflushed local measurements. |
| CFG-009 | `Metrics:Storage:QueryMaxPages`, `QueryMaxSeries` | 64, 64 | Implementation default. Bound work per view. Return continuation and incomplete-coverage state rather than a silently complete subtotal. |
| CFG-010 | `Metrics:Storage:NodePageSize` | 200 | Implementation default. Keyset paging for node/run selectors, with bounded search and continuation. Never load every historical run to build a dropdown. |
| CFG-011 | Existing page, history, and command budgets | 256 records, 4 MiB/page, 900 history points, 10-second command timeout | Preserve tighter configured limits. A view has one shared command deadline and page budget across its subqueries. Keep existing write, queue, and sweep budgets. |
| CFG-012 | On-demand collection pending lifetime | 60 seconds | Implementation default for accepted feature-wide requests. Coalesce pending requests. Report expired/unreachable work; do not create a durable job or command table. |

Add `IMetricsStorageQueryService` in Common for bounded owner/catalog/history reads and a typed `MetricsDashboardQueryService` in Presentation. Use `MetricsViewSelection` with logical `NodeId`, optional `RunId`, or explicit All nodes. An omitted selection resolves to the local logical node on initial navigation and is then written to links and refresh requests. Reject a run belonging to another selected node. Historical/offline selections are valid even if no live process matches them.

Use latest checkpoints for cumulative totals and history for time series. Page catalog and stream headers first, then fetch bounded payloads for admitted candidates. Apply expiry and generation predicates before presenting records. Cache results, including generation checks, for at most `QueryCacheDuration`; publish the observed and refreshed times. Invalidate the issuing host immediately after clear and Broadcast invalidation to peers. A missed invalidation can expose a cached old view only until cache expiry, never rewrite cleared data. Provider errors return the last valid bounded cached result marked stale, or an unavailable result. They do not fall back to another node's local live state.

### Collection ownership and control protocol

Eligibility requires a configured resource provider, enabled feature collection, effective local collection/storage permission, and successful metrics-provider reconciliation. A background coordinator acquires and renews resource ownership. The existing per-database semaphore still limits simultaneous work against one database in a process. A denied lease skips sampling; it does not wait on feature tables. On ownership loss, stop sampling, cancel admitted work where supported, reject late results, and stop Meter export. Cache the lease deadline using a monotonic local deadline so callbacks require no provider access.

Register global controls through a new `MetricsBuilderContext.WithBroadcastingControls()` integration. This reopens `AddBroadcasting()` and adds typed metrics handlers without replacing the application's registry, transport, scopes, or authorizer. Collection and provider storage work without this integration. Hosts that expose global controls must configure Broadcasting for their application. Both SQL-backed sample hosts enable the integration. A missing integration or insufficient remote transport is a visible capability limitation, not a successful local-only global action.

For each action, snapshot the currently active configured Broadcast targets. Reuse the registry's process-specific transport identities and start times so concurrent runs sharing `NodeId` receive independent commands. Handlers apply transient state in memory and perform no metrics-provider read to accept pause/resume. Include command ID, issue/expiry time, sender, and target process start in control validation. Deduplicate commands and ignore commands for a previous process occupying a reused transport address. Use existing delivery deadlines and show per-target success, failure, or timeout. This is a best-effort command to that target snapshot, not a persistent policy or consensus protocol.

Maintain independent local code overrides, global command overrides, and suspension counts for collection and storage. For each activity, compute effective enablement as `no active suspension && local override is not false && global override is not false && (global override ?? local override ?? configured startup value)`. Both overrides start unset. Code methods change only the local override. Broadcast handlers change only the global override. Disposing a code scope never clears either override. Pauses reject new work immediately; `SuspendAsync` remains the code API for draining admitted local work. Display a delivered pause separately from a confirmed drain.

Storage pause stops all metrics-provider reads, writes, renewal, and maintenance after admitted work drains. Already cached dashboard results remain available, explicitly marked paused/stale; an uncached selection is unavailable until resume. Do not bypass code-level storage suspension for administrative queries or node catalogs. Let leases expire when storage cannot be touched. Resume reconciles generation and writer ownership before restarting provider work. Broadcast controls remain independent of this gate.

Clear first commits its provider fence, then broadcasts local resets and reports partial delivery. It is not scoped by Node or Run filters. Keep the existing conflict response when clear is requested while storage mutations are paused; ask the operator to resume storage rather than silently bypassing the pause. A later reconciling writer must reset even if it missed the Broadcast. Clear does not change pause overrides or scope counts.

For on-demand usage collection, enqueue a typed feature request in the existing background infrastructure. A bounded provider command enumerates the feature's known resource-state headers and coalesces one pending request into each resource row. The current owner reads its pending marker during ordinary lease renewal, wakes its existing background service, and acknowledges completion only with a fenced publication. An eligible collector can claim an unowned or expired lease and handle its pending marker. No separate command table or durable job queue is required. Clear retires old-generation requests, and expired markers are ignored and swept.

Keep the accepted request's local state and provider publication status bounded and visible. A resource with a valid lease on an unreachable node waits until takeover or the request deadline. Storage-paused nodes cannot publish requests and return the existing paused conflict state. Optional Broadcast notification can reduce wake-up latency but is not required for correctness. Return accepted/pending, resource coverage, and safe publication failures, then use normal flush and refresh paths. No controller queries feature tables or waits for collection.

## 2. Implementation Steps

Each phase declares its dependencies. Within a phase, tasks depend only on the tasks named in their description. Independent tasks may be developed separately, but top-level build and test commands run sequentially in this worktree. A phase is complete only when its completion criteria and referenced tests pass. Leave every completion cell empty until execution provides evidence.

### Implementation Phase 1

- GOAL-001: Establish feature-neutral logical-node and process-run identity.
- Dependencies: none.
- Completion criteria: Metrics-only, Profiling-only, and combined hosts resolve one deterministic descriptor; configuration and registration-order tests pass.

| Task | Description | Completed | Date |
| --- | --- | --- | --- |
| TASK-001 | Add public `NodeRun` and `INodeIdentityProvider.GetCurrent()` in new `src/Common.Abstractions/Hosting/NodeRun.cs` and `INodeIdentityProvider.cs`. Implement the field types, length rules, immutable metadata, and XML examples defined above. Keep these contracts independent of Metrics, Profiling, and Broadcasting. | true | 2026-12-12 |
| TASK-002 | After TASK-001, add `NodeIdentityOptions.cs`, `NodeIdentityOptionsBuilder.cs`, and `NodeIdentityProvider.cs` under `src/Common.Utilities/Hosting/`. Implement the exact normalization, process-cached GUID, actual process-start metadata, version fallback, and cached immutable descriptor. Do not use metric-name normalization. | true | 2026-12-12 |
| TASK-003 | After TASK-002, add `NodeIdentityServiceCollectionExtensions.cs` under `src/Common.Utilities/Hosting/`. Implement re-entrant `AddNodeIdentity(section, configure)`, defaults/configuration/fluent precedence, freeze/validation, and deterministic injected identities for tests. Ensure repeated feature registration never replaces explicit configuration. | true | 2026-12-12 |
| TASK-004 | After TASK-003, update `src/Common.Utilities/Metrics/Storage/MetricsStorageServiceCollectionExtensions.cs` and `src/Common.Utilities/Profiling/ProfilingServiceCollectionExtensions.cs` to ensure the shared identity service. Ensure Metrics and Profiling can each be omitted without unresolved services. | true | 2026-12-12 |
| TASK-005 | After TASK-004, add identity tests under `tests/Common.UnitTests/Utilities/Hosting/`. Cover normalization, invalid overrides, bounds, version fallback, restart versus concurrent-run identity, all registration orders, and feature independence. Use injected process descriptors instead of relying on the test runner's machine identity. | true | 2026-12-12 |

### Implementation Phase 2

- GOAL-002: Refactor Profiling to consume the shared identity without confusing logical nodes with process runs.
- Dependencies: Phase 1.
- Completion criteria: operation and runtime Profiling preserve exact-run correlation, persistence, targeting, exports, and historical queries for two simultaneous runs with one logical node.

| Task | Description | Completed | Date |
| --- | --- | --- | --- |
| TASK-006 | Update `src/Common.Abstractions/Profiling/ProfilingModels.cs`, `OperationProfilingModels.cs`, `OperationProfilingQueryModels.cs`, `OperationProfilingTimelineModels.cs`, `OperationProfilingInsightsModels.cs`, `RuntimeProfilingQueryModels.cs`, `RuntimeProfilingArchiveModels.cs`, and storage/runtime abstraction files. Replace process-as-node semantics with logical string `NodeId` plus GUID `RunId`. Use complete run IDs in keys. Keep session, operation, and segment identity distinct. | true | 2026-12-12 |
| TASK-007 | After TASK-006, update `src/Common.Utilities/Profiling/Operations/OperationProfiler.cs`, `Runtime/RuntimeProfilingCollector.cs`, `RuntimeProfilingContextFactory.cs`, and `RuntimeProfilingNodeRegistrationAdapter.cs` to consume `INodeIdentityProvider`. Update `ProfilingIdentityFactory.cs` to retain only non-node factories. Remove `Runtime/ProfilingNodeIdentityProvider.cs`, `IProfilingNodeIdentityProvider`, and duplicate node display/version options from `ProfilingOptions.cs`. | true | 2026-12-12 |
| TASK-008 | After TASK-007, update `src/Common.Utilities/Profiling/InMemoryRuntimeProfilingStore.cs`, `Storage/ProfilingWriterRegistry.cs`, `ProfilingRecordSnapshot.cs`, in-memory query partials, and `Query/` matchers, validators, timeline, insights, and correlation services. Key process participation and writer ownership by `RunId`; filter logical nodes separately. Runtime correlation requires the exact run and overlapping time, never just logical node equality. | true | 2026-12-12 |
| TASK-009 | After TASK-006, update `src/Infrastructure.EntityFramework/Profiling/Entities/ProfilingNodeEntities.cs`, `OperationProfilingEntities.cs`, `ProfilingSnapshotEntity.cs`, both entity mappers, and EF store/query/correlation partials. Keep existing process foreign-key relationships tied to `RunId`, add indexed logical node selection, and map new scalar fields with annotations. Do not add a metrics-node table or move Profiling storage into metrics tables. | true | 2026-12-12 |
| TASK-010 | After TASK-008, update `src/Infrastructure.LiteDB/Profiling/LiteDbProfilingStorageProvider.cs` and its runtime, operations, queries, correlation, serialization, snapshot, state, and codec partials. Persist both identities and retain native Direct-mode ownership. Keep exact-run lookups indexed. | true | 2026-12-12 |
| TASK-011 | After TASK-008, update `src/Common.Utilities/Profiling/Archive/RuntimeProfilingArchiveService.cs`, `Export/RuntimeProfilingPerfettoExportService.cs`, and `Control/RuntimeProfilingBroadcastService.cs` with its handlers/models. Archive, import remapping, export labels, and Broadcast targets must preserve separate node/run identity. Reject old identity-format archives explicitly rather than guessing a conversion. | true | 2026-12-12 |
| TASK-012 | After TASK-009 through TASK-011, update `src/Presentation.Web/Profiling/Dashboard/OperationProfilingDashboardQuery.cs`, `OperationProfilingViewModelBuilder.cs`, endpoint files, `Pages/Operations/Nodes.cshtml`, and generated links. Add separate logical-node and run selection where the existing node selection meant a process. Use GUID run parameters for runtime archive URLs and update ConsoleCommands/MCP mappings. Preserve Profiling's existing default view selection. | true | 2026-12-12 |
| TASK-013 | After TASK-012, update Profiling fixtures/tests under `tests/Common.UnitTests/Utilities/Profiling/`, `tests/Shared/Profiling/`, `tests/Infrastructure.UnitTests/EntityFramework/Profiling/`, `tests/Infrastructure.IntegrationTests/EntityFramework/Profiling/`, and Presentation/native LiteDB suites. Verify same-node concurrent runs, restart history, exact-run correlation, archive round-trip, and process-specific control routing. | true | 2026-12-12 |

### Implementation Phase 3

- GOAL-003: Make measurement contracts and capture state owner-aware and repair pause correctness.
- Dependencies: Phase 1. This phase does not depend on the Profiling implementation in Phase 2.
- Completion criteria: capture identities cannot collide across runs or resources; new runs do not inherit old counters; the four review regressions have focused tests.

| Task | Description | Completed | Date |
| --- | --- | --- | --- |
| TASK-014 | Add `MetricsOwnershipKind`, `MetricsOwner`, and `MetricsViewSelection` under `src/Common.Utilities/Metrics/Storage/`. Extend `MetricsStorageModels.cs` with owner/provenance fields, typed Global/RunWriter/ResourceLease state, schema version, capability descriptors, per-run writer admission, resource lease requests/results, and paged catalog/query results. Implement validation from the contracts above. | true | 2026-12-12 |
| TASK-015 | After TASK-014, extend `IMetricsStorageProvider.cs` with bounded run open/renew, resource acquire/renew/release, coalesced resource collection request/acknowledgement, catalog/owner reads, and generation reconciliation. Retain bounded checkpoint/history/write/clear/sweep operations with explicit cancellation. Extend `MetricsStorageIdentity.cs` so IDs and cursors bind complete ownership and selection. Publish contract tests before provider changes. | true | 2026-12-12 |
| TASK-016 | After TASK-015, update `MetricsStorageCoordinator.cs`, `MetricsStorageQueue.cs`, `IMetricsStorageSource.cs`, and `MetricsStorageSourceRegistry.cs`. Use the shared RunId, per-run tokens and watermarks, and immutable captured lease fences. Remove cross-run accumulator hydration. On clear, discard old captures and reset before acknowledging the new generation. Keep retries, coalescing, bytes, and dropped-data diagnostics bounded per owner. | true | 2026-12-12 |
| TASK-017 | After TASK-015, extend `MetricsStorageOptions.cs`, `MetricsStorageOptionsBuilder.cs`, `MetricsStorageDiagnostics.cs`, and capture/writer/maintenance workers with CFG-006 through CFG-011. Reconcile writer ownership on background resume, renew within deadlines, expose capabilities safely, and apply the storage gate to every provider operation including view queries. Keep configuration precedence and frozen options. | true | 2026-12-12 |
| TASK-018 | In `src/Common.Utilities/Metrics/MetricsService.cs`, `Metrics.cs`, and the existing metrics service contract, replace unguarded raw-duration admission with a public `MetricsTimestamp` carrying start timestamp and collection epoch. Reject durations started disabled or crossing a pause/clear. Update requester, repository, ActiveEntity, caching, job, scheduling, messaging, queueing, orchestration, blob, document, and file metric behaviors to use the guarded API, including direct elapsed-histogram paths. Preserve instrument names and tags. | true | 2026-12-12 |
| TASK-019 | After TASK-018, update `MetricsService.SetGauge` to retain the newest gauge value while export is paused. In `src/Presentation.Web/Metrics/PlatformMetricsSnapshotServices.cs` and `RequestMetricsMiddleware.cs`, replace unpaired HTTP begin/complete calls with an admission receipt containing acceptance and epoch. Complete only admitted requests once, reject cross-pause measurements, and always release their own active-request reservation. Add focused Common, Application/Domain behavior, and Presentation regression tests. | true | 2026-12-12 |
| TASK-020 | Update `src/Presentation.Web/Dashboard/MetricsStorageHistory.cs` and shared gap handling so a missing one-second bucket, a pause, a run boundary, or a clear creates a null chart point. Use bucket cadence and explicit boundaries instead of the current strict greater-than-two-seconds test. Preserve normal sampling jitter without connecting across a missing bucket. Extend `DashboardMetricChartsTests.cs` and `metrics-charts.test.cjs`. | true | 2026-12-12 |

### Implementation Phase 4

- GOAL-004: Implement concurrent owner-aware providers with two-store schemas and fenced coordination.
- Dependencies: Phase 3.
- Completion criteria: all five targets pass the updated provider contract; a second run cannot fence the first; stale resource owners and pre-clear batches cannot become visible.

| Task | Description | Completed | Date |
| --- | --- | --- | --- |
| TASK-021 | Update `src/Common.Utilities/Metrics/Storage/InMemoryMetricsStorageProvider.cs` with keyed state rows, per-run admission, local resource leases, and indexed owner/catalog/history/expiry structures. Charge new metadata/index memory and preserve configured eviction bounds. Expose local-only capabilities; do not simulate a shared backend. | true | 2026-12-12 |
| TASK-022 | Update `src/Infrastructure.EntityFramework/Metrics/Entities/MetricsRecordEntity.cs`, `MetricsStateEntity.cs`, and `IMetricsDbContext.cs` for the two-store layout. Add annotations for scalar fields, lengths, concurrency, and bounded query indexes. Assert exactly the existing two sets/tables and no metrics model-builder requirement in model tests. | true | 2026-12-12 |
| TASK-023 | After TASK-022, update `EntityFrameworkMetricsStorageProvider.cs` and extracted provider partials as needed. Implement per-run concurrent writes, transactional fenced lease CAS, coalesced collection request markers, provider UTC clock reads, ordered keyset queries, and indexed sweeps for SQL Server, PostgreSQL, and SQLite. Use fresh scoped contexts, ambient-transaction suppression, execution strategies, bounded lock waits, and deterministic lock ordering. Preserve bulk/idempotent batches without a singleton writer takeover. | true | 2026-12-12 |
| TASK-024 | Update `src/Infrastructure.LiteDB/Metrics/LiteDbMetricsStorageProvider.cs` for the same envelope and keyed state contract using exactly `records` and `state`. Add compound encoded indexes, native transactions, paged header-before-payload reads, and local leases. Retain managed database ownership and Direct-mode local capabilities; never enable unsafe shared file access. | true | 2026-12-12 |
| TASK-025 | After TASK-021, TASK-023, and TASK-024, implement clear/sweep races and metadata retention in every provider. Advance generation idempotently; fence delayed batches and resource results; keep active identities and metadata through their latest referenced expiry. Delete inactive/unreferenced state using indexed bounded batches. Do not inspect every record to decide whether metadata is referenced. | true | 2026-12-12 |
| TASK-026 | After TASK-025, extend `tests/Shared/Metrics/MetricsStorageProviderContractTestsBase.cs` and all five provider fixtures. Cover independent concurrent writers, same-node runs, opaque selection-bound cursors, expiry, retry order, lease renewal/takeover/fencing, global clear races, and annotation-only schema discovery. Treat unsupported distributed capabilities as explicit assertions. | true | 2026-12-12 |

### Implementation Phase 5

- GOAL-005: Query durable contributions and histories through bounded owner-aware read services.
- Dependencies: Phases 3 and 4.
- Completion criteria: a fresh process and a different node return retained data without local hydration, live overlays, foreground sampling, or unbounded reads.

| Task | Description | Completed | Date |
| --- | --- | --- | --- |
| TASK-027 | Add `IMetricsStorageQueryService` and implementation under `src/Common.Utilities/Metrics/Storage/`. Implement indexed node/run catalog, owner checkpoint, resource checkpoint, and history queries with CFG-008 through CFG-011. Fix generation/time cutoffs per request, bind continuations to selection, report examined work and incomplete coverage, and use one shared page/time budget across subqueries. While storage is paused, serve only already cached results marked paused/stale or report unavailable. | true | 2026-12-12 |
| TASK-028 | After TASK-027, add `src/Presentation.Web/Metrics/MetricsDashboardQueryService.cs` and typed read models. Build App totals, duration sum/count/max, runtime, HTTP, and route views from selected run checkpoints plus all shared resources. Implement the ownership aggregation table exactly. Separate non-additive per-run values and preserve stale/missing/partial states. | true | 2026-12-12 |
| TASK-029 | After TASK-028, update `MetricsSnapshotService.cs`, `MetricsSnapshotService.Storage.cs`, `PlatformMetricsSnapshotServices.cs`, and `PlatformMetricsSnapshotServices.Storage.cs` so capture stays local to the current run and REST/dashboard reads use the durable query facade. Register sources with owner and provenance. Remove old-run counter restore into live accumulators and phantom active-work recovery. | true | 2026-12-12 |
| TASK-030 | After TASK-027, update `src/Presentation.Web/Dashboard/DashboardMetricsHistory.cs`, its storage partial, `DashboardSystemHistory.cs`, its storage partial, and `MetricsStorageHistory.cs`. Persist per-run buckets, read selected durable histories, and reset derivative calculations at run/pause/clear boundaries. Preserve one-second observations, original timestamps, existing chart limits, and retained points after long downtime. | true | 2026-12-12 |
| TASK-031 | After TASK-030, update diagnostic source registration and reads in `src/Presentation.Web.{Jobs,Messaging,Queueing,Orchestrations}/Dashboard/DashboardEndpoints.cs` and `src/Presentation.Web.Storage/StorageDashboardMetrics.cs` with its storage partial. Propagate owner selection to persisted diagnostic histories. Eliminate reused local System/Workload chart paths that could contradict a remote Metrics selection. | true | 2026-12-12 |
| TASK-032 | After TASK-028 through TASK-031, add bounded cache/query tests under `tests/Common.UnitTests/Utilities/Metrics/Storage/` and `tests/Presentation.UnitTests/Web/Metrics/`. Verify current-node reads also use persisted data; provider failures yield stale/unavailable states; refresh performs no sampling/forced flush; expired rows and cache generations cannot leak into a fresh view. | true | 2026-12-12 |

### Implementation Phase 6

- GOAL-006: Coordinate shared-resource usage collection and avoid duplicate gauge exports.
- Dependencies: Phases 4 and 5.
- Completion criteria: two EF-connected nodes sample a resource through one fenced owner, take over after expiry, and display its history once on either node.

| Task | Description | Completed | Date |
| --- | --- | --- | --- |
| TASK-033 | Update `src/Application.Storage/Usage/StorageUsageModels.cs`, provider/source interfaces, and `src/Infrastructure.EntityFramework/Storage/Usage/StorageUsageStoreIdentity.cs` to expose stable resolved resource identity independent of process registration order. Preserve aliases, clients, document types, locations, chunk allocation, and dimension/name table groups. Validate consistent explicit `PhysicalStoreId` overrides without persisting connection secrets. | true | 2026-12-12 |
| TASK-034 | After TASK-033, update `StorageUsageCollectionCoordinator.cs` and `StorageUsageCollectionBackgroundService.cs` to acquire/renew provider leases, read coalesced pending collection markers, keep the local per-database limiter, and attach the captured fence to results and acknowledgements. Measure only while eligible. Cancel/drop late work after ownership loss. Release best-effort when allowed or let the lease expire while storage is paused. | true | 2026-12-12 |
| TASK-035 | After TASK-034, update `StorageUsageSnapshotService.cs` and its storage partial to capture shared ownership and collector provenance. Query all retained resources through the provider, deduplicate collector transitions, and preserve estimate confidence, coverage, last successful observation, original/stored lengths, ratio, physical groups, and unavailable states. Never create node-specific copies of shared snapshots. | true | 2026-12-12 |
| TASK-036 | After TASK-034, update `StorageUsageMetricsPublisher.cs` and public metric ownership registration in `MetricsService.cs`. Register default current-run owners and explicit shared owners. Emit shared gauges only under a valid cached lease and effective collection permission; remove or suppress them immediately on loss/pause. Add resource tags without changing names. Callback execution performs zero provider I/O. | true | 2026-12-12 |
| TASK-037 | Update `StorageUsageCollectionOptions.cs`, its builder, feature registrations, and option tests. Set `Interval` and its XML example to 30 seconds; retain enabled-by-default and 10-second collection timeout. Preserve provider capability limits, sampling budgets, startup jitter, and lock timeout. Appsettings and fluent overrides continue to work. | true | 2026-12-12 |
| TASK-038 | After TASK-035 through TASK-037, extend `tests/Application.UnitTests/Storage/Usage/`, `tests/Presentation.UnitTests/Web/Storage/StorageUsageMetricsExportTests.cs`, and EF usage integration tests. Verify one owner, takeover, late-result rejection, same-store alias deduplication, all-resource inclusion, no duplicate Meter observations, unsupported collectors, and separate node-owned transfer activity. | true | 2026-12-12 |

### Implementation Phase 7

- GOAL-007: Deliver transient global controls and clear resets through Broadcasting, and on-demand collection through provider-backed background coordination.
- Dependencies: Phases 3 through 6. Reuse the shared identity and Profiling control patterns from Phases 1 and 2.
- Completion criteria: global actions reach active target snapshots, local code pauses survive resume, storage-paused nodes receive commands, and missed clear delivery cannot restore old data.

| Task | Description | Completed | Date |
| --- | --- | --- | --- |
| TASK-039 | Update `src/Common.Utilities/Metrics/MetricsControl.cs` and `MetricsService.Control.cs` with separate nullable local/global overrides and existing suspension counts. Implement the exact effective-enable formula above for both activities. Preserve epoch changes and `SuspendAsync` draining. New processes start with unset overrides; do not serialize control state. Add focused override/scope tests in `MetricsControlTests.cs`. | true | 2026-12-12 |
| TASK-040 | After TASK-039, add typed metrics Broadcast models, handlers, and a coordinator under new `src/Common.Utilities/Metrics/Control/`. Add `MetricsBuilderContext.WithBroadcastingControls()` and re-entrant handler registration. Reuse configured scopes, process-target snapshots, sender validation, deduplication, delivery deadlines, and operational authorization from Broadcasting/Profiling. Do not change global registry/transport defaults or persist pause policy. | true | 2026-12-12 |
| TASK-041 | After TASK-040, implement global pause/resume result models and capability reporting. Target every active configured application process independently of view filters. Keep command acceptance independent of metrics-provider I/O, report partial delivery and drain state, and distinguish local code restrictions from global overrides. Refuse an unavailable global capability instead of reporting local-only work as global success. | true | 2026-12-12 |
| TASK-042 | After TASK-040, integrate clear in `MetricsStorageCoordinator.cs`, the Broadcast handlers, and `src/Presentation.Web/Metrics/Dashboard/DashboardEndpoints.cs`. Commit the global fence first; invalidate query caches and local sources afterward; preserve pause flags. Rejoining writers must reset before new-generation capture. Keep storage-paused clear conflicts and secure action validation. | true | 2026-12-12 |
| TASK-043 | After TASK-034, add the typed feature-wide Collect snapshot background command under `src/Application.Storage/Usage/` and wire document/blob/file dashboard tools to the coordinator. Publish coalesced pending markers through bounded resource-state queries, with CFG-012 expiry and fenced completion. Only a valid owner or successful claimant measures. Return accepted/pending, publication failures, and coverage without synchronous sampling, Jobs, or mandatory Broadcasting. | true | 2026-12-12 |
| TASK-044 | After TASK-041 through TASK-043, add three-node tests with deterministic Broadcast registries/transports and real per-run controls. Verify partial delivery, retries/deduplication, stale process targets, joining/restarted nodes using startup defaults, local code-disable protection, storage-paused delivery, and disconnected-writer clear recovery. Separately prove non-owner Collect snapshot requests reach the owner with Broadcasting absent, including pending expiry and takeover. | true | 2026-12-12 |

### Implementation Phase 8

- GOAL-008: Add consistent node/run selection and clear ownership to Metrics dashboards and related charts.
- Dependencies: Phases 2, 5, 6, and 7.
- Completion criteria: all four Metrics tabs retain explicit selection across requests; shared values appear once; global controls and coverage are unambiguous.

| Task | Description | Completed | Date |
| --- | --- | --- | --- |
| TASK-045 | Update `src/Presentation.Web/Metrics/Dashboard/DashboardEndpoints.cs` and add a dashboard query parser for `NodeId`, optional `RunId`, and All nodes. Resolve an omitted initial node once, emit explicit query values into every fragment/chart/tab URL, and validate run membership using bounded catalog queries. Do not re-resolve the default on a load-balanced fragment request. | true | 2026-12-12 |
| TASK-046 | After TASK-045, update `Pages/DashboardMetricsViewModel.cs`, `Index.cshtml`, and `Content.cshtml` under `src/Presentation.Web/Metrics/Dashboard/`. Add paged node/run selectors showing retained historical runs and available metadata. Keep App, .NET, ASP.NET, and Routes filters consistent. Show provider locality and unavailable/truncated selections without a local-node fallback. | true | 2026-12-12 |
| TASK-047 | After TASK-046, update Metrics chart requests and `src/Presentation.Web/Dashboard/Pages/WorkloadCharts.cshtml` to render selected durable per-run series. Separate non-additive gauges, show gaps at run boundaries, and use weighted aggregation for additive/duration charts. Limit series and display incomplete coverage when budgets are reached. Do not connect unrelated processes into one CPU line. | true | 2026-12-12 |
| TASK-048 | After TASK-046, update the shared Metrics tools/control area on all tabs. Label pause/resume as applying to all active nodes; show per-node outcomes and remaining local restrictions. Label clear as all nodes, runs, and shared resources and retain explicit confirmation. Preserve the active Node/Run view after actions and report publication lag without forcing measurement. | true | 2026-12-12 |
| TASK-049 | After TASK-035 and TASK-045, update `src/Presentation.Web.Storage/{Blobs,Documents,Files}/Dashboard/DashboardEndpoints.cs` and their usage view models/pages to read shared resource snapshots consistently and use the new background request path. Keep existing Usage-before-Diagnostics navigation, short document type labels, scope filters, and concise page copy. Distinguish shared inventory from node-owned transfer diagnostics. | true | 2026-12-12 |
| TASK-050 | After TASK-047 through TASK-049, extend `DashboardMetricsControlTests.cs`, `DashboardMetricClearTests.cs`, `DashboardMetricStateTests.cs`, `DashboardMetricChartsTests.cs`, storage selector tests, and dashboard `.test.cjs` suites. Cover every tab, preserved filters under a different serving node, historical/offline runs, All nodes math, global-action labels, partial results, selection-bound chart URLs, and resource deduplication. | true | 2026-12-12 |

### Implementation Phase 9

- GOAL-009: Compose shared identity and Broadcast controls in both SQL-backed sample hosts without destructive schema automation.
- Dependencies: Phases 2 through 8.
- Completion criteria: both host configurations compose the new APIs, use SQL-backed metrics, and provide matching fresh-schema scripts without automatic catalog deletion.

| Task | Description | Completed | Date |
| --- | --- | --- | --- |
| TASK-051 | Update `examples/WeatherFiesta/WeatherFiesta.Presentation.Web.Server/Program.cs` and `examples/DoFiesta/DoFiesta.Presentation.Web.Server/Program.cs`. Configure shared identity once, enable Broadcast controls through `AddMetrics(...WithStorage(...).WithEntityFramework<CoreDbContext>().WithBroadcastingControls())`, and reuse existing application Broadcast registry/transport/authentication. Remove obsolete Profiling identity settings. Do not introduce a separate top-level metrics storage composition path. | true | 2026-12-12 |
| TASK-052 | After TASK-051, update both server `appsettings.json` files and relevant environment overrides for optional `NodeIdentity` configuration and existing/new metrics options. Leave machine-derived node IDs as the default. Keep startup enablement and SQL provider choice, avoid hard-coded node IDs shared accidentally by example hosts, and align usage interval to 30 seconds. | true | 2026-12-12 |
| TASK-053 | After TASK-022 and TASK-051, update `examples/WeatherFiesta/WeatherFiesta.Infrastructure/Modules/Core/EntityFramework/MetricsStorage.sql`, the matching file under `examples/DoFiesta/DoFiesta.Infrastructure/Modules/Core/EntityFramework/`, and adjacent READMEs. Match the annotated two-table schema, state key/version, and indexes. Verify `CoreDbContext` still has exactly the two metrics sets and no metrics `OnModelCreating` mapping. Document explicit fresh metrics/Profiling schema setup for disposable development stores without automatic destructive resets or touching unrelated data. | true | 2026-12-12 |

### Implementation Phase 10

- GOAL-010: Qualify correctness, indexed scaling, and regressions across all storage targets.
- Dependencies: Phases 1 through 9.
- Completion criteria: contract and regression suites pass; every target passes standard and wide qualification with actual records; query evidence shows bounded indexed access; the solution builds.

| Task | Description | Completed | Date |
| --- | --- | --- | --- |
| TASK-054 | Extend `tests/Shared/Metrics/MetricsStorageScaleFixture.cs` and EF/native seeding helpers with 100 logical nodes, two runs per node, shared resources, equal timestamps, stale runs, and expired/retired records. Distribute at least five million actual rows for the standard profile and retain the existing 100,000-row 16-KiB payload profile. Seed through bounded fixture helpers, then create/validate production indexes before query probes. Never substitute synthetic record counts or smoke evidence. | true | 2026-12-12 |
| TASK-055 | After TASK-054, add scale probes for one logical node, exact run, All nodes with continuation, resources observed only by another node, latest checkpoints after gaps, empty/expired reads, lease failover, simultaneous writers, and stale post-clear retries. Record candidates examined, bytes, timings, query plans, allocations, losses, and writer latency under concurrent reads. Assert configured page/time/series budgets and absence of scans or unbounded client grouping. | true | 2026-12-12 |
| TASK-056 | After TASK-055, run focused identity, pause, capture, durable-query, global-control, usage, and dashboard suites in Common, Domain, Application, and Presentation unit projects, sequentially. Run the new and existing dashboard `.test.cjs` tests with Node. Fix failures before provider qualification; record commands and results under `artifacts/metrics-storage/node-specific/`. | true | 2026-12-12 |
| TASK-057 | After TASK-056, run all five updated metrics provider contracts and affected Profiling persistence/query/archive contracts sequentially. Use the existing integration fixtures and required Docker services. Verify SQL Server and PostgreSQL with two independent hosts sharing the same metrics database and a third reader. Verify SQLite and local-provider capability limits explicitly. | true | 2026-12-12 |
| TASK-058 | After TASK-055 and TASK-057, run standard and wide metrics qualification for `memory` using `tests/Common.UnitTests/Common.UnitTests.csproj`, then `sqlserver`, `postgres`, `sqlite`, and `litedb` using `tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj`. Set `BDK_METRICS_STORAGE_PROOF=1` and select `BDK_METRICS_STORAGE_TARGET`. The Category filter runs both existing `StandardProfile` and `WideProfile` facts. Run targets sequentially with smoke disabled and include final provider output in evidence. | true | 2026-12-12 |
| TASK-059 | After TASK-058, run supported document/blob/file collection integration and scale checks with two EF-connected nodes under increasing foreground load. Verify bounded sampling, short lock waits, one measurement owner, takeover, background on-demand requests, and unchanged unsupported-provider states. Assert no full feature-table scans and compare foreground latency with collection enabled/disabled using existing fixture thresholds. Completed with the user-accepted latency disposition and explicit partial foreground coverage recorded above; raw thresholds and failures remain intact. | true | 2026-12-12 |
| TASK-060 | After TASK-056 through TASK-059, run `dotnet build` from the repository root, followed sequentially by affected complete Common, Domain, Application, Infrastructure, and Presentation unit test projects. Run additional affected integration tests explicitly. Do not run solution builds/tests concurrently or count skipped scale tests as qualification. | true | 2026-12-12 |
| TASK-061 | After TASK-060, audit edited public contracts and annotations, query paths, registration behavior, removed duplicate identity APIs, and control semantics. Run `git diff --check`. Verify no metrics model-builder hook, extra metrics table/set, persisted pause policy, changed instrument name, foreground provider call, or generated qualification document was introduced. | true | 2026-12-12 |
| TASK-062 | After TASK-061, write a bounded verification summary to `artifacts/metrics-storage/node-specific/verification-summary.json` with baseline/head, exact commands, target/profile record counts, contract/scale outcomes, multi-node results, and any remaining failures. Do not claim implementation complete when a required provider proof or regression remains unverified. | true | 2026-12-12 |

### Implementation Phase 11

- GOAL-011: Update architecture, feature guides, and references to match the verified implementation.
- Dependencies: Phase 10. The plan itself is created before implementation; the following documentation tasks remain pending.
- Completion criteria: public examples compile against the final APIs, prior single-writer/cache-only claims are superseded, links resolve, and all requirements map to completed evidence.

| Task | Description | Completed | Date |
| --- | --- | --- | --- |
| TASK-063 | Update `docs/features-metrics.md` and `docs/common-utilities.md` for shared identity configuration, node/run ownership, provider capabilities, persisted read lag, aggregation rules, global versus local controls, clear semantics, retention, and custom shared-resource registration. Use fictional application examples and final public APIs. Preserve the feature-guide structure. | true | 2026-12-12 |
| TASK-064 | Update `docs/features-profiling.md`, `docs/features-storage-usage.md`, and `docs/features-infrastructure-litedb.md` for logical nodes versus runs, exact-run correlation, resource collector ownership/failover, on-demand requests, owner-only export, 30-second collection default, and local provider limitations. Flag or replace captures that show obsolete identity/control behavior without publishing repository sample execution evidence in docs. | true | 2026-12-12 |
| TASK-065 | Update `docs/specs/spec-common-metrics-storage.md`, `docs/specs/spec-application-metrics-api.md`, and `docs/specs/spec-profiling-runtime-and-requests.md`. Define the final schema, provider/query/control contracts, versions, configuration, validation, and coverage semantics. Remove contradictory single-global-writer and cache-only-read requirements; retain the completed durable plan as historical implementation evidence. | true | 2026-12-12 |
| TASK-066 | Add `docs/adr/0050-node-specific-metrics.md` with Context, Decision, Consequences, Alternatives Considered, and References. Record shared identity, owner/run separation, provider-backed leases, all-resource inclusion, indexed durable views, and transient Broadcast controls. Mark only superseded portions of `docs/adr/0049-durable-metrics-storage.md`; preserve its other decisions. Update `docs/adr/README.md` and `docs/INDEX.md`. | true | 2026-12-12 |
| TASK-067 | Update `examples/WeatherFiesta/WeatherFiesta-README.md`, `examples/DoFiesta/DoFiesta-README.md`, and adjacent schema READMEs with host configuration, optional node overrides, Broadcast setup, expected publication delay, and fresh-schema instructions. Keep real sample execution evidence under artifacts. Verify documentation links and compile referenced configuration snippets in existing registration tests. | true | 2026-12-12 |
| TASK-068 | After TASK-063 through TASK-067, apply technical-writing and unslop checks, verify every requirement/test mapping below, and update this plan's task cells and status only from recorded evidence. Keep `docs/metrics-storage-qualification.md` absent. Report changes, validation, and material limitations without committing, pushing, restarting hosts, or resetting databases unless separately authorized. | true | 2026-12-12 |

## 3. Alternatives

- **ALT-001**: Use a new random node identity on every process start. Rejected because a logical node's history must survive restarts. A separate RunId identifies the process.
- **ALT-002**: Keep unrelated Metrics and Profiling identity providers. Rejected because metadata and process correlation would disagree or require adapters between features.
- **ALT-003**: Store all measurements under the collecting node. Rejected because shared inventory/allocation would be multiplied across nodes and disappear under unrelated node filters.
- **ALT-004**: Include shared resources only when associated with the selected node. Rejected by the user. Every shared application resource belongs in every node view once.
- **ALT-005**: Let every node sample and export shared usage, then deduplicate only in the dashboard. Rejected because it wastes measurement work and duplicates external Meter series. Fenced ownership covers collection and export.
- **ALT-006**: Serve the current node from live caches and remote nodes from the provider. Rejected because views would have different semantics, publication delays, and restart behavior.
- **ALT-007**: Restore retained totals into every new run and sum those runs. Rejected because each restart would duplicate older contributions. Aggregate independent run checkpoints at query time.
- **ALT-008**: Persist desired pause state, replay controls to joining nodes, or add polling/consensus for ad hoc pause. Rejected by the user. Broadcast only to the active target snapshot; startup settings apply to new processes.
- **ALT-009**: Clear only the selected node or send only cache-reset messages. Rejected because clear is application-wide and needs durable fencing against delayed writes.
- **ALT-010**: Add separate nodes, resources, leases, and control tables. Rejected to preserve the two-store metrics design. Typed indexed state rows cover metadata and coordination.
- **ALT-011**: Scan feature tables, maintain per-item instrumentation for exact inventory, or depend on Jobs. Rejected because background estimates/system catalogs and existing services preserve bounded overhead without a Jobs dependency.
- **ALT-012**: Keep legacy schemas, routes, or identity adapters. Rejected because backward compatibility and migration are explicitly unnecessary for this change.

## 4. Dependencies

- **DEP-001**: Existing durable metrics source/queue/provider infrastructure and the completed `plan/pln-feature-durable-metrics-storage-1.md` baseline. Do not repeat its initial provider implementation or replace its bounded queue with another pipeline.
- **DEP-002**: Shared `Common.Abstractions` and `Common.Utilities`, `TimeProvider`, process metadata, hashing, serialization, and existing DI/configuration dependencies. No new package is required for identity.
- **DEP-003**: Existing EF Core providers for SQL Server, PostgreSQL, and SQLite, host-owned contexts, and annotations. Resolve SDK/framework/package versions from repository build files; do not copy older prose version numbers.
- **DEP-004**: Existing native LiteDB database registry, managed feature collections, command execution, transactions, and Direct-mode lifetime. Shared EF coordination does not expand LiteDB's file-sharing capability.
- **DEP-005**: Existing Broadcasting registration, transport, application scopes, authorization, deduplication, and operational delivery status. Remote global controls require a shared registry and reachable transport. Periodic collection and basic persistence do not require Broadcasting.
- **DEP-006**: Existing document/blob/file usage descriptors, physical identity resolution, sampling adapters, background services, and owner-specific source payloads. Do not expand unsupported collection providers.
- **DEP-007**: Existing RazorSlices dashboards, chart/refresher helpers, dashboard authorization, tests, Docker integration fixtures, and standard/wide scale harnesses. Use local fake identities for unit multi-node tests and independent hosts for EF integration proof.
- **DEP-008**: The phase dependency declarations are the execution order. Phase 2 and Phase 3 can proceed independently after Phase 1; provider integration and top-level verification remain sequential.

## 5. Files

Entries list existing paths or explicitly mark new files. A directory entry includes the partials named by its tasks. Preserve unrelated files in those directories.

- **FILE-001**: New `src/Common.Abstractions/Hosting/NodeRun.cs` and `INodeIdentityProvider.cs`; new `src/Common.Utilities/Hosting/NodeIdentityOptions.cs`, `NodeIdentityOptionsBuilder.cs`, `NodeIdentityProvider.cs`, and `NodeIdentityServiceCollectionExtensions.cs`.
- **FILE-002**: `src/Common.Abstractions/Profiling/` contracts and models, especially `ProfilingModels.cs`, operation/query/timeline/insights models, runtime/archive models, and storage abstractions.
- **FILE-003**: `src/Common.Utilities/Profiling/` registration, options, identity factory, runtime/operations, memory storage, queries/correlation, control, archive, and export. Delete `Runtime/ProfilingNodeIdentityProvider.cs` and the obsolete profiling identity interface.
- **FILE-004**: `src/Infrastructure.EntityFramework/Profiling/` entities, mapping, coordination, queries, runtime storage, and correlation; `src/Infrastructure.LiteDB/Profiling/` corresponding native partials and codecs.
- **FILE-005**: `src/Presentation.Web/Profiling/Dashboard/`, `ConsoleCommands/`, `Mcp/`, and `Models/` identity filters, routes, links, and displays.
- **FILE-006**: `src/Common.Utilities/Metrics/Storage/` provider/source contracts, models, identity hashing, options, queue, coordinator, workers, diagnostics, and registry. New ownership, selection, and query-service files in this directory.
- **FILE-007**: `src/Common.Utilities/Metrics/MetricsService.cs`, `MetricsService.Control.cs`, `MetricsControl.cs`, `Metrics.cs`, `MetricsBuilderContext.cs`, and existing service abstraction. New `MetricsTimestamp.cs` and `Control/` Broadcast integration.
- **FILE-008**: `src/Common.Utilities/Requester/Behaviors/`, `src/Domain/Repositories/Behaviors/`, `src/Domain/ActiveEntity/Behaviors/`, and Metrics behaviors in `src/Application.{Caching,JobScheduling,Jobs,Messaging,Queueing,Orchestrations,Storage}/` for guarded timing and owner propagation.
- **FILE-009**: `src/Infrastructure.EntityFramework/Metrics/IMetricsDbContext.cs`, `Entities/MetricsRecordEntity.cs`, `Entities/MetricsStateEntity.cs`, provider implementation, and service registration. No metrics model-builder helper is added.
- **FILE-010**: `src/Infrastructure.LiteDB/Metrics/LiteDbMetricsStorageProvider.cs` and registration; retain the existing collection declaration and local native owner.
- **FILE-011**: `src/Presentation.Web/Metrics/` source/storage partials, request middleware, endpoints, models, service registration, and dashboard. New durable dashboard query service and query parser.
- **FILE-012**: `src/Presentation.Web/Dashboard/` System/Workload histories, storage history helper, source registration, and shared chart fragments.
- **FILE-013**: `src/Presentation.Web.{Jobs,Messaging,Queueing,Orchestrations}/Dashboard/DashboardEndpoints.cs` and `src/Presentation.Web.Storage/StorageDashboardMetrics.cs` with its storage partial.
- **FILE-014**: `src/Application.Storage/Usage/` models, interfaces, coordinator/worker, publisher, snapshot/storage source, options/builder, and registration. New typed provider-backed collection background command. `src/Infrastructure.EntityFramework/Storage/Usage/StorageUsageStoreIdentity.cs`.
- **FILE-015**: `src/Presentation.Web.Storage/{Blobs,Documents,Files}/Dashboard/` endpoints, view models, usage/diagnostic data, and tools.
- **FILE-016**: Both `examples/{WeatherFiesta,DoFiesta}/` server `Program.cs` and appsettings; their infrastructure Core context, `MetricsStorage.sql`, and schema READMEs; application READMEs.
- **FILE-017**: `tests/Shared/Metrics/MetricsStorageProviderContractTestsBase.cs`, `MetricsStorageScaleFixture.cs`, `MetricsTestTimeProvider.cs`, and `tests/Shared/Profiling/` query scenarios.
- **FILE-018**: `tests/Common.UnitTests/Utilities/{Hosting,Metrics,Profiling}/`, affected requester tests, `tests/Domain.UnitTests/`, `tests/Application.UnitTests/`, and `tests/Presentation.UnitTests/Web/{Metrics,Dashboard,Storage,Profiling}/`. Add focused identity, multi-run, and Broadcast fixtures here.
- **FILE-019**: `tests/Infrastructure.UnitTests/EntityFramework/Profiling/` and new/updated metrics model tests; `tests/Infrastructure.IntegrationTests/{EntityFramework,LiteDB}/` metrics/Profiling contracts and scale fixtures, plus EF storage usage fixtures.
- **FILE-020**: `docs/features-metrics.md`, `docs/common-utilities.md`, `docs/features-profiling.md`, `docs/features-storage-usage.md`, and `docs/features-infrastructure-litedb.md`.
- **FILE-021**: `docs/specs/spec-common-metrics-storage.md`, `spec-application-metrics-api.md`, `spec-profiling-runtime-and-requests.md`, and `docs/adr/0049-durable-metrics-storage.md`. New `docs/adr/0050-node-specific-metrics.md`; update `docs/adr/README.md` and `docs/INDEX.md`.
- **FILE-022**: `plan/pln-feature-node-specific-metrics-1.md` for execution status. New ignored evidence under `artifacts/metrics-storage/node-specific/`. Do not recreate `docs/metrics-storage-qualification.md`.

## 6. Testing

### Required behavior coverage

| Test | Behavior and acceptance | Requirements |
| --- | --- | --- |
| TEST-001 | Identity is stable by normalized machine/configured node across simulated restarts; RunId changes between starts and differs for simultaneous runs. Metrics-only, Profiling-only, both orders, and explicit identity injection work. Invalid/oversize identities fail setup. | REQ-001 through REQ-004 |
| TEST-002 | Profiling operation/runtime records, archive import/export, timelines, insights, controls, and correlation retain logical node plus exact run. Two overlapping runs with one NodeId never correlate or target each other accidentally. | REQ-001, REQ-003 |
| TEST-003 | Every metrics target round-trips owner/provenance/dimensions. Opening B does not fence A. Streams/checkpoints distinguish runs, while resource streams continue across collectors. Malformed owners/cursors fail without unbounded work. | REQ-004 through REQ-007 |
| TEST-004 | Fresh run counters start independently. A durable node view combines retained contributions exactly once after restart; active work is not hydrated. Durations combine sum/count/max correctly; ratios derive from totals; rates do not cross boundaries; non-additive gauges remain separate. | REQ-011 through REQ-013, REQ-021 |
| TEST-005 | One resource owner samples/exports, renews, and loses authority on expiry or takeover. Old fences cannot publish. Aliases identify one store. A resource known only to another node appears once in every view. Meter callbacks make zero provider calls. | REQ-006 through REQ-010 |
| TEST-006 | Provider queries are used for current and remote nodes. Reads are bounded by records, bytes, pages, series, and deadline. Cached selection/generation is correct; failures are stale/unavailable; refresh never samples or forces flush. | REQ-011 through REQ-013 |
| TEST-007 | Timestamp tokens reject cross-pause/clear and disabled-start durations. Gauge updates during a pause are visible on resume. Non-admitted and duplicate HTTP completions cannot decrement another request. Exactly one missing one-second sample produces a chart gap. | REQ-022 |
| TEST-008 | Global collection/storage commands reach a fixed active target snapshot. Local disables/scopes survive global resume. Missed targets report partial results; duplicate or stale-process commands are safe. New/restarted nodes use startup defaults, with no persisted desired policy. | REQ-014 through REQ-016 |
| TEST-009 | A storage-paused node accepts Broadcast controls without metrics-provider I/O. History/catalog queries use existing caches only and return paused/stale or unavailable. Resume reconciles generation before capture. Long pauses let leases expire without permanently disabling later collection. | REQ-014 through REQ-016 |
| TEST-010 | Global clear ignores view filters and preserves pause state. Concurrent clears with the same ID are idempotent. Delayed, retrying, expired-lease, and disconnected writers cannot republish old accumulators after clear, including when Broadcast reset is missed. | REQ-017 |
| TEST-011 | Active and referenced identity metadata survives sweeps; inactive/unreferenced metadata expires through bounded indexed batches. Offline retained runs remain selectable. Stale measurement timestamps do not imply process death. | REQ-018 |
| TEST-012 | Non-owner document/blob/file Collect snapshot requests enqueue provider-backed background work with Broadcasting absent, reach an eligible owner, coalesce, and expire/report failures within the bounded pending lifetime. Old-generation requests cannot survive clear. Unsupported usage providers stay unsupported. Foreground operations and page refresh never scan feature tables. | REQ-019, REQ-023 |
| TEST-013 | All four Metrics tabs preserve Node/Run filters under navigation, refresh, browser state, and a different serving node. Global tools clearly retain app-wide scope. Resource-only, empty, historical, local-provider, and truncated views render without fabricated totals. | REQ-008, REQ-011 through REQ-018 |
| TEST-014 | Existing instrument names, short document labels, tabs, histories, confidence, compression, physical allocation groups/chunks, clear security, and configurable intervals remain correct. Annotation-only EF discovery uses exactly two metrics sets/tables. | REQ-020 through REQ-024, CON-003, CON-004, SEC-001 |
| TEST-015 | At 100,000, 1,000,000, and at least 5,000,000 real retained records, query work stays within budgets for exact owner, absent owner, shared resources, expiry, and All nodes continuation. Wide 100,000-row 16-KiB payload profile passes separately on all five targets. Preserve old scale gates and inspect new query plans/indexes. | CON-005 through CON-009 |
| TEST-016 | Two independent EF hosts concurrently record to one app database while a third host queries. Verify collector failover, clear during retry, Broadcast partial failure, and foreground latency under background usage load. Memory/native LiteDB report their actual local limits. | REQ-004, REQ-009, REQ-014, REQ-017 |

### Execution commands and evidence

Use the repository task equivalents and run them sequentially. The new implementation adds focused tests to the existing projects rather than a separate test framework.

```bash
dotnet test tests/Common.UnitTests/Common.UnitTests.csproj
dotnet test tests/Domain.UnitTests/Domain.UnitTests.csproj
dotnet test tests/Application.UnitTests/Application.UnitTests.csproj
dotnet test tests/Infrastructure.UnitTests/Infrastructure.UnitTests.csproj
dotnet test tests/Presentation.UnitTests/Presentation.UnitTests.csproj
node --test tests/Presentation.UnitTests/Web/Dashboard/*.test.cjs tests/Presentation.UnitTests/Web/Storage/*.test.cjs
dotnet test tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj --filter 'FullyQualifiedName~MetricsStorage|FullyQualifiedName~Profiling|FullyQualifiedName~StorageUsage'
dotnet build
git diff --check
```

Run the integration filter only after checking fixture prerequisites. Run new file-usage or control tests explicitly if their names are outside that filter. Add the documented proof environment to the existing scale fixtures and run each target/profile separately:

Usage foreground tests default to `BDK_STORAGE_USAGE_WINDOWS=short`, with 10 seconds warmup and 30 seconds measured per window. Six datasets and three paired comparisons require 24 minutes of foreground windows per profile, plus seeding and native I/O checks. `BDK_STORAGE_USAGE_WINDOWS=extended` retains 30-second warmup and 120-second measured windows, totaling 90 minutes before setup. Short windows provide coarser tail-latency estimates. Use extended windows to investigate an inconclusive result, not to repeat a failed gate until it passes. Both presets require at least 1,000 actual measured operations in each window and the same latency, error, lock, sampling, and durable publication gates. Artifacts record the selected preset and actual durations at profile and dataset level.

`BDK_STORAGE_USAGE_EXTENDED_STAGES=10000:wide` extends only an explicitly named dataset. A comma-separated selection can name the known sizes with `normal` or `wide`; unknown and duplicate entries fail setup. Mixed profiles expose their default preset and exceptions, leave uniform profile durations unset, and record each dataset's actual windows. One such exception raises the foreground-window floor from 24 to 35 minutes.

The SQL Server document/blob investigation used one full extended profile. Its one-million-row wide stage measured a p95 increase of 2.1445 ms against the original 2 ms budget. The user explicitly accepted that result and subsequently made small millisecond-level differences non-blocking. Further extended reruns were cancelled. Original thresholds and raw qualification flags remain unchanged. Preserve foreground windows skipped by the existing fail-fast harness as unmeasured, rather than counting them as passed. Correctness, native sampling, I/O bounds, and actual durable publication remain required.

For example, run SQL Server document/blob usage with `BDK_STORAGE_USAGE_PROOF=1 BDK_STORAGE_USAGE_SMOKE=0 BDK_STORAGE_USAGE_TARGET=sqlserver BDK_STORAGE_USAGE_WINDOWS=short dotnet test tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj --filter 'FullyQualifiedName~.StorageUsagePerformanceTests.NativeSampling_ScaleAndForegroundImpact_RecordsQualifiedProfile'`. Select `postgres` for that engine and `FileStorageUsagePerformanceTests` for files. Run all four feature/engine combinations sequentially. Preserve each run's raw profile, actual binary hashes, and timing metadata.

Metrics-store qualification uses its separate environment and unchanged datasets:

```bash
BDK_METRICS_STORAGE_PROOF=1 BDK_METRICS_STORAGE_TARGET=memory dotnet test tests/Common.UnitTests/Common.UnitTests.csproj --filter Category=MetricsStorageScale
BDK_METRICS_STORAGE_PROOF=1 BDK_METRICS_STORAGE_TARGET=sqlserver dotnet test tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj --filter Category=MetricsStorageScale
BDK_METRICS_STORAGE_PROOF=1 BDK_METRICS_STORAGE_TARGET=postgres dotnet test tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj --filter Category=MetricsStorageScale
BDK_METRICS_STORAGE_PROOF=1 BDK_METRICS_STORAGE_TARGET=sqlite dotnet test tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj --filter Category=MetricsStorageScale
BDK_METRICS_STORAGE_PROOF=1 BDK_METRICS_STORAGE_TARGET=litedb dotnet test tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj --filter Category=MetricsStorageScale
```

The category filter runs both `StandardProfile` and `WideProfile`; no wide-profile environment switch exists. To retry one profile, add `&FullyQualifiedName~StandardProfile` or `&FullyQualifiedName~WideProfile` to the quoted category filter. Ensure `BDK_METRICS_STORAGE_SMOKE` is unset or `0`. Preserve existing proof output under artifacts and write the new summary at `artifacts/metrics-storage/node-specific/verification-summary.json`. Do not treat skipped tests, lower row counts, or a local fake provider as cross-node EF qualification. Record actual performance and compare existing harness thresholds; these defaults are budgets, not an unsupported throughput promise.

## 7. Risks & Assumptions

- **RISK-001**: Machine names can collide or change in containers and autoscaled hosts. Normalization can also map different strings to the same NodeId. Document explicit overrides; shared NodeId deliberately combines logical history while RunId prevents writer collisions.
- **RISK-002**: Profiling currently uses node identity to mean process identity across storage, routes, archives, and correlation. A partial rename can silently mix runs. Phase 2 requires end-to-end exact-run tests and removes compatibility paths.
- **RISK-003**: Leases provide cooperative ownership, not authority to terminate a partitioned process. Fence storage admission and locally cached Meter export deadlines. A delayed collector result must carry its original fence.
- **RISK-004**: Equivalent database connection aliases on different nodes can produce duplicate resource IDs without a consistent `PhysicalStoreId`. Keep identity opaque and document deployment responsibility for aliases.
- **RISK-005**: All nodes and long retention increase series and metadata cardinality. Enforce page, byte, time, cache, and series budgets, with continuation and explicit incomplete coverage. Do not remove limits to make one dashboard response appear complete.
- **RISK-006**: Provider writes, metadata renewals, lease CAS, clear, and sweep can contend. Keep transactions short, index every access path, use provider UTC, and measure writer latency during multi-node scale probes. SQLite retains its serialized-write limits.
- **RISK-007**: Broadcast pause is intentionally best effort. A missed or joining process can remain enabled. Report target outcomes and do not add a durable control policy as an unrequested fix.
- **RISK-008**: Switching the current-node dashboard to persisted queries introduces visible lag. Show sample/refresh timing and storage health. Do not reintroduce a live overlay that changes semantics depending on the selected node.
- **RISK-009**: Schema and identity changes are intentionally incompatible. Detect old layouts and give actionable fresh-schema instructions. Never reset business catalogs automatically or during plan creation.
- **RISK-010**: A delayed writer can resurrect old cumulative values if it merely adopts a new generation. Reset source accumulators, queue, and watermarks before acknowledging a changed clear fence; test the disconnected case without Broadcast delivery.
- **RISK-011**: Local collection and storage pauses alter lease freshness without proving the process is dead. Keep liveness from Broadcast registrations separate from data freshness and writer-lease health. When liveness evidence is unavailable, show unknown.
- **ASSUMPTION-001**: One app owns each configured metrics store. Application Broadcast scopes and shared EF registry configuration identify that app; cross-app administration is outside scope.
- **ASSUMPTION-002**: Shared-resource coordination across nodes uses a shared metrics EF database. Separate in-memory stores and native LiteDB files cannot coordinate collectors with one another; expose local capability instead of claiming distributed exclusion.
- **ASSUMPTION-003**: Built-in metric sources can supply their aggregation semantics and stable bounded dimensions. Custom metrics default to node/run scope and require explicit shared-resource ownership to opt in.
- **ASSUMPTION-004**: Existing supported SQL usage adapters already provide approximate inventory, payload sizes, and system allocation with bounded sampling. This plan coordinates and persists those observations; it does not make sampled estimates exact.
- **ASSUMPTION-005**: The original interview selected a 30-second usage collection default. The current five-minute source default is a discrepancy to correct, not a new requirement decision.
- **ASSUMPTION-006**: Existing test infrastructure and Docker services are available when implementation qualification runs. Any missing prerequisite is recorded as incomplete validation, never replaced with invented proof.

## 8. Related Specifications / Further Reading

- [Feature map](../docs/INDEX.md)
- [Repository workflows](../README.md)
- [Authoritative architecture and package guidance](../.github/copilot-instructions.md)
- [Clean Architecture](../docs/adr/0001-clean-onion-architecture.md)
- [Modular monolith architecture](../docs/adr/0003-modular-monolith-architecture.md)
- [Completed durable metrics implementation plan](pln-feature-durable-metrics-storage-1.md)
- [Durable metrics storage ADR](../docs/adr/0049-durable-metrics-storage.md)
- [Common metrics storage specification](../docs/specs/spec-common-metrics-storage.md)
- [Metrics API specification](../docs/specs/spec-application-metrics-api.md)
- [Profiling runtime and requests specification](../docs/specs/spec-profiling-runtime-and-requests.md)
- [Metrics feature guide](../docs/features-metrics.md)
- [Profiling feature guide](../docs/features-profiling.md)
- [Storage usage guide](../docs/features-storage-usage.md)
- [Native LiteDB infrastructure guide](../docs/features-infrastructure-litedb.md)
