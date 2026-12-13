---
goal: 'Expose collection, storage and recording health in the node-aware Metrics dashboard'
version: '1.0'
date_created: '2026-12-13'
last_updated: '2026-12-13'
owner: 'bITdevKit maintainers'
status: 'Completed'
tags: [feature, metrics, collection, storage, dashboard, diagnostics]
---

# Introduction

![Status: Completed](https://img.shields.io/badge/status-Completed-brightgreen)

A database collector can hold a valid lease while every read times out. A healthy collector can also produce samples that the writer cannot save. Give operators a **Health** tab that distinguishes these cases, identifies the responsible run, and shows when the last usable measurement arrived.

This plan covers the ten collection health decisions. The implementation uses existing schedules, recording calls, queue operations, and provider state. It adds no monitoring queries to the measured systems. Source locations refer to commit `8844cee0f`. Use the named symbol if line numbers move.

## 1. Requirements & Constraints

| ID | Acceptance contract |
|---|---|
| REQ-001 | Use the same seven health states for scheduled collectors. Keep lease ownership, enabled flags, and measurement success separate. |
| REQ-002 | Report collection success, storage delivery, and the freshness of the values visible to the dashboard independently. Retain the actual observation time on each value. |
| REQ-003 | Track the expected interval, eligibility, last attempt, last success, next due time, and current failure for each owner and scheduled group. Derive a collector summary from its groups. Preserve individual value availability and reasons. |
| REQ-004 | Default the configurable stale threshold to two collection intervals. Degrade on an explicit failure immediately. Allow for flush and query cache delays when evaluating displayed data. |
| REQ-005 | Bound warmup after startup delay and jitter, resume, clear, or takeover. Suspend overdue checks during pause. Apply successful manual results only to the groups measured. Preserve previous timestamps across gaps. |
| REQ-006 | Treat unsupported counters, disabled statistics, and permission restrictions as capability limits. Treat an idle interval as a successful read. Retain prior good values on transient errors. |
| REQ-007 | Track successful recording times and failures by feature and run. Apply pause controls. Event-driven features have no expected interval, stale deadline, synthetic zero, or heartbeat. |
| REQ-008 | Respect the selected node, run, and All nodes. Include each shared resource once in every selection. Show the collector node and run separately from resource identity. Distinguish retained runs from active writers. |
| REQ-009 | Separate normal buffering, delayed delivery, new losses, write retries, unreachable storage, and intentional pause. Recover automatically. Retain cumulative counts, last failure time, and reason after recovery. |
| REQ-010 | Add a routed **Health** tab with **Collection**, **Storage**, and **Recording** sections. Show a compact conditional badge on that tab from every Metrics view. Keep healthy pages quiet and retain the existing Tools controls. |
| SEC-001 | Use existing dashboard authorization, validation, and encoding. Permit only known reason codes, public labels, opaque resource IDs, and existing node and run identifiers. Exclude exception text, SQL, file paths, connection details, arbitrary tags, and lease tokens from health payloads and UI. |
| CON-001 | No new jobs, timers, probes, Meter listeners, storage tables, migrations, or provider-specific monitoring commands. Use the existing two Metrics stores and bounded state reads. Health must never emit a measurement about itself. |
| CON-002 | Keep recording work constant per call after feature lookup. Do not retain series, routes, clients, document types, or samples in the health registry. Keep provider I/O off the recording and collection notification paths. |
| CON-003 | Honor local code switches, nested scopes, and application-wide Broadcast controls. A storage pause prevents all Metrics provider I/O. Node-local collection may continue. Shared collection requires both activities and valid authority. |
| PAT-001 | Place health contracts, policy, and state transport in Common. Report existing outcomes from Application, Infrastructure, and Presentation. Keep dashboard projection and rendering in Presentation. Use existing dependency directions. |
| GUD-001 | Follow repository C# visibility, nullable, and formatting rules. Give public types and members XML documentation and examples. Preserve existing constructors and registration paths. Use fictional sample data for published documentation. |

### Evaluation rules

Use a run key of `NodeId` and `RunId`. Use the existing opaque `ResourceId` for a shared collector. Keep generation, collector run, lease token, fence, and control versions on the local authority check. The token stays private. A change to the storage version invalidates shared work only. Local runtime and HTTP collection keep their existing deadlines during a storage pause. A group key adds a fixed collector and group name to its owner key.

| Collector | Owner | Scheduled groups and interval source |
|---|---|---|
| System | Run | `runtime` and `http` each use the existing one-second timer. Keep independent read outcomes. |
| Database and instance | Physical resource | `rates` uses `CollectionInterval`, default 30 seconds. `sizes` uses `SizeInterval`, default five minutes. Include only groups defined for the provider and scope. Instance CPU belongs to the instance. |
| Document, blob, and file usage | Physical store per feature | One `usage` group per store and feature uses `StorageUsageCollectionOptions.Interval`, default 30 seconds. Retain different field observation times within the group. |
| Feature operations and completed HTTP requests | Run and feature | Event-driven. Keep the one-second HTTP sampler separate from request recording. Treat chart buckets as derived data. |

Use the following rules in order when the relevant control, capability, or ownership evidence is available. Show known capability-only registrations as **Unavailable** without requiring a lease. Evaluate elapsed time with `TimeProvider`. Store UTC timestamps for display and cross-process comparison. A duration exactly at its limit is still within the limit.

| Order | Condition | Result |
|---|---|---|
| 1 | The relevant activity is intentionally suspended for this owner | **Paused**. Stop the overdue clock. Start a new eligibility period on resume. |
| 2 | Evidence confirms no active owner, or a retained run has expired | **Inactive**. Mark the retained run as historical. Keep its last reported details. |
| 3 | No measurement in the group is supported or accessible | **Unavailable**. Show the reasons. Exclude this group from expected work. |
| 4 | Elapsed time since this period's last success, or eligibility before first success, exceeds `interval × multiplier` | **Stale**. Attempts and repeated baselines cannot extend the deadline. |
| 5 | The latest attempt failed for at least one expected measurement | **Degraded**. Preserve its reason. A successful sibling can advance its own timestamp without clearing the failure. |
| 6 | Waiting for first use or a new rate baseline, within the deadline | **Warming up**. Keep prior values and their original observation times. |
| 7 | All expected reads succeeded or reported an idle interval | **Healthy**. A zero operation count does not imply a measured latency. |

- For an active collector, exclude capability-only groups first. If none remain, show **Unavailable**. If all expected groups are stale, show **Stale**. Any failure or a mix of fresh and stale groups gives **Degraded**. Otherwise show **Warming up** while a required group warms up, then **Healthy**.
- A successful observation or explicit idle read advances the group's success time. A baseline, queued request, cached value, control refresh, or flush never does. Keep a failure until a successful attempt resolves it or the deadline passes. Calculate next due from the worker's actual schedule, including manual attempts that change it.
- Evaluate dashboard values separately using `now - observedAt > interval × multiplier + FlushInterval + QueryCacheDuration`. Defaults give 13 seconds for a one-second sample with a ten-second flush and one-second cache. Keep explicit failures visible immediately. Preserve chart gaps and never interpolate missing points.
- Distinguish incomplete evidence from collector health. A failed catalog read, old cached report, missing metadata, or unverified lease gives **Status unknown** as a coverage label. Do not infer death, pause, or current success. Show when the report was captured.

### Storage rules

| Priority | Evidence for one writer | Result |
|---|---|---|
| 1 | Storage disabled or suspended | Paused |
| 2 | Initial admission pending, with no failure | Warming up |
| 3 | Provider open or renewal fails and no usable session remains | Unavailable |
| 4 | A write failed, a retry is pending, a source failed, the oldest outstanding record exceeds twice the flush interval, or new loss occurred | Degraded |
| 5 | Queue empty or buffering within the deadline, with no unresolved failure or loss | Healthy |

Measure queue residence from admission, including selected and retrying records. A failed flush must remain visible through a successful reopen. Resolve a failed operation on its next success. Resolve backlog and loss after a successful drain with no further losses. For an empty queue after rejection, use the next successful writer cycle with unchanged loss counts. Preserve cumulative diagnostics for the run until explicit clear. Expiration before persistence counts as loss. Normal retention cleanup and replacement of a pending checkpoint do not.

## 2. Implementation Steps

Use paths relative to the repository root. Each phase lists prerequisites and an exit check. Within a phase, tasks without an explicit prerequisite can run independently. Run top-level .NET commands sequentially in this worktree. Record a check mark and ISO completion date only after the task's checks pass.

### Implementation Phase 1

- GOAL-001. Define the health model and a deterministic evaluation policy in Common.
- Prerequisites. None.
- Exit check. TEST-001 through TEST-003 pass with a controlled clock.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-001 | Create `src/Common.Utilities/Metrics/Health/MetricsHealthModels.cs`. Define `MetricsHealthState` with the seven states above, `MetricsGroupKey`, `MetricsGroupHealth`, `MetricsRecordingHealth`, and `MetricsWriterHealth` as immutable snapshots. Include the owner, group, interval, eligibility, attempt, success, due time, reason, and report time. Keep availability and coverage separate. | ✅ | 2026-12-13 |
| TASK-002 | In `src/Common.Utilities/Metrics/MetricsOptions.cs` and `src/Common.Utilities/Metrics/MetricsBuilderContext.cs`, add `StaleIntervalMultiplier` and `StaleIntervalMultiplier(int value)`. Default to 2. Reject values below 1. Extend the builder with `WithHealth(IConfiguration section)` to read `Metrics:Health:StaleIntervalMultiplier` from the passed Health section. Apply an explicit fluent value last regardless of call order. Clamp a deadline to `TimeSpan.MaxValue` when multiplying or adding ticks would overflow. | ✅ | 2026-12-13 |
| TASK-003 | After TASK-001 and TASK-002, create `src/Common.Utilities/Metrics/Health/MetricsHealthPolicy.cs`. Implement pure `EvaluateGroup`, `SummarizeCollector`, `EvaluateWriter`, and `IsDisplayedValueStale` functions with the ordered rules in section 1. Pass time and policy values as arguments. | ✅ | 2026-12-13 |
| TASK-004 | After TASK-001, create `src/Common.Utilities/Metrics/Health/MetricsHealthRegistry.cs`. Implement `RegisterGroup`, `BeginAttempt`, `CompleteAttempt`, `RecordSuccess`, `RecordFailure`, `Snapshot`, and `Reset`. Require an attempt receipt with owner, epoch, and sequence. Ignore late completions. Retire ownership on loss and cap shared entries at `MetricsStorageOptions.QueryCacheEntries`, the existing resource registration limit. Set the first eligible time to the later of worker readiness and lease acquisition. Start the deadline even if the worker never completes a read. Return detached snapshots. | ✅ | 2026-12-13 |
| TASK-005 | After TASK-004, register one registry via `TryAddSingleton` in `src/Common.Utilities/Metrics/Storage/MetricsStorageServiceCollectionExtensions.cs` in `AddMetricsStorage` at line 16. In `src/Common.Utilities/Metrics/MetricsControl.cs`, expose transition times from `Publish` and `AdvanceCollectionVersion`. Reconcile versions without calling consumers under the control lock. Use the existing singleton clock and node provider. | ✅ | 2026-12-13 |
| TASK-006 | After TASK-003 and TASK-005, add `tests/Common.UnitTests/Utilities/Metrics/MetricsHealthPolicyTests.cs` and `tests/Common.UnitTests/Utilities/Metrics/MetricsHealthRegistryTests.cs`. Implement TEST-001 through TEST-003 using `MetricsTestTimeProvider.Advance`. | ✅ | 2026-12-13 |

### Implementation Phase 2

- GOAL-002. Feed scheduled health from existing attempts, including failed attempts that produce no values.
- Prerequisites. Phase 1. Phases 2, 3, and 4 can proceed independently.
- Exit check. TEST-004 through TEST-006 pass. Scheduled and manual reads retain their existing command counts.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-007 | In `src/Infrastructure.EntityFramework/Database/Metrics/DatabaseMetricsCollectionCoordinator.cs`, register the slot's supported groups. In `CollectAsync` at line 61, use the existing due flags, slot epoch, captured authority, and `Current()` check. Start a receipt for each attempted group after admission. Complete from the fresh calculator output before the checkpoint merges old values. Reject superseded or cancelled work. | ✅ | 2026-12-13 |
| TASK-008 | After TASK-007, add `src/Infrastructure.EntityFramework/Database/Metrics/DatabaseMetricsHealth.cs`. Map `DatabaseMetricsCalculator.Calculate` results by `DatabaseMetricCatalog.GetDefinitions` and `IsSize`. Treat `baseline` as waiting, `idle` as success, and `unsupported`, `statistics-disabled`, and `permission-denied` as unavailable. Degrade on `busy`, `timeout`, or `read-failed`. Wire the mapper into `CollectAsync`. Keep the prior value handling in `DatabaseMetricsSnapshotService.Publish` and all reader calls unchanged. In `src/Infrastructure.EntityFramework/Database/Metrics/DatabaseMetricsCollectionService.cs`, map uncaught worker errors in `ReadAsync` to any still-open receipt only once. | ✅ | 2026-12-13 |
| TASK-009 | In `src/Application.Storage/Usage/StorageUsageCollectionBackgroundService.cs`, reuse the single startup jitter draw from the constructor at line 29. Pass the actual first due time and interval through `ExecuteAsync` to `StorageUsageCollectionCoordinator.PrepareAsync` in `src/Application.Storage/Usage/StorageUsageCollectionCoordinator.cs`. Register supported physical owners, resolve aliases, and report unsupported or unresolved registrations separately. Do not start a timer on their behalf. | ✅ | 2026-12-13 |
| TASK-010 | After TASK-009, instrument `StorageUsageCollectionCoordinator.CollectAsync` at line 63. Use the existing receipt and authority for each physical store. Classify `StorageUsageCapture` before the estimator merges scope estimates. An empty store or insufficient samples for a small scope can accompany a successful catalog read. Map busy, timeout, description failure, and capture failure to explicit failures. Reject alias, version, or fence changes before completion. Apply the same code to documents, blobs, and files. | ✅ | 2026-12-13 |
| TASK-011 | In `src/Presentation.Web/Dashboard/DashboardSystemHistory.cs`, register the two groups when the existing timer starts. Report `Capture` and `Read<T>` outcomes at lines 131 and 185 independently. Handle absent services as unavailable and thrown reads as failed. Ignore cancelled or superseded samples. Pass the registry from the explicit factory in `src/Presentation.Web/Dashboard/ServiceCollectionExtensions.cs` at line 46 and verify `MetricsServiceCollectionExtensions.TryAddWebMetricsServices` also resolves it. | ✅ | 2026-12-13 |
| TASK-012 | After TASK-008, TASK-010, and TASK-011, extend `tests/Infrastructure.UnitTests/EntityFramework/Database/Metrics/DatabaseMetricsCollectionTests.cs`, `tests/Application.UnitTests/Storage/Usage/StorageUsageWorkerSchedulingTests.cs`, and `tests/Presentation.UnitTests/Web/Dashboard/DashboardSystemHistoryTests.cs` with TEST-004 through TEST-006. | ✅ | 2026-12-13 |

### Implementation Phase 3

- GOAL-003. Track event-driven recording without introducing series-level state.
- Prerequisites. Phase 1.
- Exit check. TEST-007 and TEST-008 pass with bounded feature counts and unchanged metric values.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-013 | Move the prefix rules from `src/Presentation.Web/Metrics/MetricsSnapshotService.cs` at line 354 into `src/Common.Utilities/Metrics/MetricsFeatureNames.cs` as `Resolve(string normalizedName)`. Preserve aliases and the null result for unknown series in dashboard grouping. Use one `custom` bucket for unknown recording features only. Reserve `http` for the request tracker. | ✅ | 2026-12-13 |
| TASK-014 | After TASK-013, instrument `AddCounter`, `AddUpDownCounter`, both `RecordHistogram` overloads, and `SetGauge` in `src/Common.Utilities/Metrics/MetricsService.cs` at lines 264–442. Resolve a fixed feature slot once per existing definition. Use atomic timestamp and count updates on success, definition conflict, or a caught nonfatal recording error. Skip disabled or disposed calls, pause-crossing cleanup, gauge polling, and internal `bdk_metrics_` diagnostics. Keep counter balancing and exception isolation intact. | ✅ | 2026-12-13 |
| TASK-015 | In `src/Presentation.Web/Metrics/PlatformMetricsSnapshotServices.cs`, update the `http` slot once per admitted `AspNetMetricsTracker.CompleteRequest` at line 232, after the version check. Record a tracker exception once and preserve its existing propagation. A recorded HTTP 500 or business failure counter is successful instrumentation. Exclude individual routes, replay, and dashboard queries. | ✅ | 2026-12-13 |
| TASK-016 | After TASK-014 and TASK-015, add `tests/Common.UnitTests/Utilities/Metrics/MetricsRecordingHealthTests.cs` and extend `tests/Presentation.UnitTests/Web/Metrics/MetricsRuntimeCollectionTests.cs` for TEST-007 and TEST-008. Clear the active feature failure on its next successful recording while retaining counts and the last failure time and code. | ✅ | 2026-12-13 |

### Implementation Phase 4

- GOAL-004. Make queue delay and storage recovery observable without extra writes or reads.
- Prerequisites. Phase 1.
- Exit check. TEST-009 and TEST-010 pass. Repeated status reads leave queue ownership, counters, and provider call counts unchanged.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-017 | In `src/Common.Utilities/Metrics/Storage/MetricsStorageQueue.cs`, stamp accepted entries with the existing clock at `TryAdd`. Preserve the first outstanding admission on checkpoint replacement. Track the earliest pending and in-flight stamps across `SelectBatch`, retry, `CompleteBatch`, eviction, and `Clear`. Maintain an admission-ordered linked list with entry handles under the queue lock for constant-time removal and oldest lookup. Preserve existing record and byte charges. | ✅ | 2026-12-13 |
| TASK-018 | Extend `MetricsStorageStatus` in `src/Common.Utilities/Metrics/Storage/MetricsStorageModels.cs` at line 389 using init properties for `OldestPendingAtUtc`, `FailureCount`, `LastFailureAtUtc`, `LastFailureReason`, `LastLossAtUtc`, and `Health`. Preserve positional construction and the existing diagnostics gauges. Keep pending totals inclusive of in-flight records. | ✅ | 2026-12-13 |
| TASK-019 | After TASK-017 and TASK-018, in `src/Common.Utilities/Metrics/Storage/MetricsStorageCoordinator.cs` update `Failed`, `InitializeAsync`, `CaptureAsync`, `FlushAsync`, `SweepAsync`, and `UpdateStatus`. Record outstanding failures by operation separately from the retry exponent. Detect positive deltas of `Dropped` without adding its expired and rejected subsets again. Keep provider evictions separate. Track a loss revision at writer cycle start. Apply the storage rules even when `SelectBatch` is empty. | ✅ | 2026-12-13 |
| TASK-020 | After TASK-019, have `MetricsStorageCoordinator.GetStatus` at line 55 evaluate age against the clock on its detached snapshot. Wire generation reset into `ResetSources` and clear all old receipts and counters once. Keep pause scopes intact. Use `src/Common.Utilities/Metrics/Storage/MetricsStorageDiagnostics.cs` only for its existing cached gauges. | ✅ | 2026-12-13 |
| TASK-021 | After TASK-020, add `tests/Common.UnitTests/Utilities/Metrics/Storage/MetricsStorageHealthTests.cs` for TEST-009 and TEST-010. Drive timeouts, admission, drain, and loss with the shared test clock and a provider stub. | ✅ | 2026-12-13 |

### Implementation Phase 5

- GOAL-005. Carry bounded reports to other nodes on existing writer and resource state updates.
- Prerequisites. Phases 2, 3, and 4.
- Exit check. TEST-011 passes for all five stores. TEST-012 passes for the protocol and TEST-013 passes for shared SQL Server and PostgreSQL stores. The schema, record stream count, and number of renewals remain unchanged.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-022 | Create `src/Common.Utilities/Metrics/Health/MetricsHealthMetadata.cs` with `WriteRun`, `WriteResource`, and `TryRead`. Add one optional `healthV1` property to existing JSON objects. Keep the root `NodeRun` fields unchanged. Run reports hold run groups, feature slots, controls, registration-only capabilities, and writer status. Resource reports hold only that resource's groups and public label. Include generation, run ID, applicable fence, report UTC, version stamps, and the producer's interval, multiplier, flush, capture, and renewal settings. Encode the evaluated state and last attempt, success, and due times per group. Serialize UTC as Unix milliseconds and durations as milliseconds. | ✅ | 2026-12-13 |
| TASK-023 | After TASK-022, cap each optional property at 16 KiB UTF-8. Also enforce `HeaderBytes + 2 × MetadataBytes <= MaximumRecordBytes` from `src/Common.Utilities/Metrics/Storage/MetricsStorageIdentity.cs` at line 139. Use deterministic key order, fixed reason codes, and at most 128 characters per public label. Omit an oversized optional report. Read missing, invalid, or newer versions as incomplete coverage. Never block a valid lease or corrupt the original metadata. | ✅ | 2026-12-13 |
| TASK-024 | After TASK-023, add optional init-only report properties to `MetricsStorageOpenRequest` in `src/Common.Utilities/Metrics/Storage/MetricsStorageModels.cs` and `MetricsResourceLeaseRequest` in `src/Common.Utilities/Metrics/Storage/MetricsStorageCoordinationModels.cs`. In `src/Common.Utilities/Metrics/Storage/MetricsStorageProtocol.cs` attach matching reports inside `OpenAsync` and `LeaseAsync` before compare-exchange. Discard old reports on clear, reacquisition, or a changed owner. Preserve manual request, completion, and expiry fields. | ✅ | 2026-12-13 |
| TASK-025 | After TASK-024, supply the registry snapshot from `MetricsStorageCoordinator.InitializeAsync` in `src/Common.Utilities/Metrics/Storage/MetricsStorageCoordinator.cs` and from `RenewAsync` in `src/Common.Utilities/Metrics/Storage/MetricsResourceCoordinator.cs`. Use existing renewals only. Start the local eligibility period when `RenewAsync` installs a new grant, and retire it on expiry or release. Clear the old grant's pending receipts on takeover. Require exact authority before attaching resource data. Do not call back into the coordinator or wait on its semaphore from the registry. Never renew a resource merely to publish health. | ✅ | 2026-12-13 |
| TASK-026 | After TASK-025, add protocol tests in `tests/Common.UnitTests/Utilities/Metrics/Storage/MetricsMultiRunProtocolTests.cs` and provider cases in `tests/Shared/Metrics/MetricsStorageProviderContractTestsBase.cs`. Implement TEST-011 and TEST-012, including compare-exchange retries and old JSON. | ✅ | 2026-12-13 |
| TASK-027 | After TASK-025, extend `tests/Infrastructure.IntegrationTests/EntityFramework/Database/Metrics/DatabaseMetricsOwnershipTests.cs` and `tests/Infrastructure.IntegrationTests/EntityFramework/Storage/Usage/StorageUsageResourceOwnershipTests.cs` for TEST-013. Verify both logical nodes and two simultaneous runs on one logical node. | ✅ | 2026-12-13 |

### Implementation Phase 6

- GOAL-006. Query health for the selected runs and all shared resources with bounded provider work.
- Prerequisites. Phase 5.
- Exit check. TEST-014 and TEST-015 pass. Reading health never calls a monitored system or fetches measurement history.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-028 | Create `src/Common.Utilities/Metrics/Health/IMetricsHealthQueryService.cs` with `ReadAsync(MetricsViewSelection selection, CancellationToken cancellationToken)` returning `Result<MetricsHealthView>`. Return run and resource reports, report times, coverage, provider scope, and generation. Implement it on `MetricsStorageQueryService` in `src/Common.Utilities/Metrics/Storage/MetricsStorageQueryService.cs` using a separate `ReadHealthAsync` method and explicit interface forwarding. Share one instance and cache with the standard query service in `src/Common.Utilities/Metrics/Storage/MetricsStorageServiceCollectionExtensions.cs`. Preserve existing custom service registrations. | ✅ | 2026-12-13 |
| TASK-029 | After TASK-028, implement `ReadHealthAsync` in `src/Common.Utilities/Metrics/Storage/MetricsStorageQueryService.cs`. Under storage admission, use provider time and read the global generation before and after the query. Use `ReadStateAsync` for an exact run and verify its node. Use `ReadStatesAsync` with `RunWriter` for a node or all nodes. Read `ResourceLease` independently with no node filter. Follow provider cursors, alternating writer and resource pages. Start with the requested run or node. Mark either unread category incomplete when the page limit is one. Enforce `NodePageSize`, `ReadPageBytes`, `QueryMaxPages`, and `CommandTimeout` across the request. Return partial coverage at a limit. No per-resource lookups. | ✅ | 2026-12-13 |
| TASK-030 | After TASK-029, reuse `CacheCatalog`, `MakeSpace`, and `Invalidate` in `src/Common.Utilities/Metrics/Storage/MetricsStorageQueryService.cs`. Bind cache entries to the selection, generation, and cache epoch. Coalesce concurrent misses. Bound entries and bytes. End validity at the earliest of cache expiry and verified lease expiry. Discard a result crossing clear. Return a timestamped stale cache or unknown coverage on failure. On storage pause bypass provider access entirely. | ✅ | 2026-12-13 |
| TASK-031 | After TASK-028, create `src/Presentation.Web/Metrics/MetricsHealthDashboardQueryService.cs`. Implement `Project` for the section 1 rules. Match each report to the enclosing generation, writer, and resource fence. Use the reporting owner's clock at capture to evaluate remote collection. Display the report timestamp. If the report age exceeds the producer's renewal interval plus capture interval and query cache duration, mark coverage unknown. Expired writer metadata identifies a historical report, never proof that the process exited. | ✅ | 2026-12-13 |
| TASK-032 | After TASK-030 and TASK-031, add `ReadAsync` in `src/Presentation.Web/Metrics/MetricsHealthDashboardQueryService.cs`. Overlay current in-memory diagnostics only for the exact local run when selected and for a verified current local resource owner. Deduplicate by resource ID. A serving process pause cannot override a remote owner's report. Include `IDatabaseMetricsCapabilities.Unavailable` and unsupported usage registrations as run diagnostics without inventing resource IDs. Keep cached remote details visibly dated during outages. Register in `src/Presentation.Web/Dashboard/ServiceCollectionExtensions.cs` beside `DatabaseMetricsDashboardQueryService`. | ✅ | 2026-12-13 |
| TASK-033 | After TASK-032, extend `MetricsDashboardQueryService.ReadAsync` in `src/Presentation.Web/Metrics/MetricsDashboardQueryService.cs` at line 64. Carry the source observation timestamps from the existing runtime snapshot, HTTP sample, and usage fields into the view. For allocation use `DataCapturedAt`, `DimensionsCapturedAt`, and `DirectoriesCapturedAt` per field. Use `PhysicalSize.CapturedAt` for the total. Use its legacy timestamp only if no component has a timestamp. Compare the displayed time to the group's cadence via `IsDisplayedValueStale`. Preserve the source timestamp through aggregation. If the time is missing, show unknown freshness. Reuse loaded data and keep observation age independent of the reported collector state. | ✅ | 2026-12-13 |
| TASK-034 | After TASK-033, add `tests/Common.UnitTests/Utilities/Metrics/Storage/MetricsHealthQueryTests.cs` and `tests/Presentation.UnitTests/Web/Metrics/MetricsHealthProjectionTests.cs` for TEST-014 and TEST-015. Assert exact provider calls for a single-page selection and unchanged counts when resource count grows within the page. | ✅ | 2026-12-13 |

### Implementation Phase 7

- GOAL-007. Show actionable health on a dedicated tab without adding status text to healthy measurement views.
- Prerequisites. Phase 6.
- Exit check. TEST-016 through TEST-018 pass for full pages, refresh fragments, and browser behavior.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-035 | Append `health` after `database` in `src/Presentation.Web/Metrics/Dashboard/DashboardEndpoints.cs` at line 33. Reuse `BuildMetricsPath`, the existing route group, and `MetricsContent?view=health`. Add the Health label and a conditional badge slot to `src/Presentation.Web/Metrics/Dashboard/Pages/Index.cshtml` in the existing nav. Preserve pinned selection, authorization, and path base. | ✅ | 2026-12-13 |
| TASK-036 | In `src/Presentation.Web/Metrics/Dashboard/Pages/DashboardMetricsViewModel.cs`, add the health projection and per-value freshness flags from TASK-033. Update `CreateModelAsync` in `src/Presentation.Web/Metrics/Dashboard/Pages/Content.cshtml` at line 417 to resolve health once per request before the database branch. Return early for Health. Skip the App overview and unrelated history. Retain the control data attributes used by Tools. Keep unrelated views usable if the health read fails. | ✅ | 2026-12-13 |
| TASK-037 | After TASK-036, create `src/Presentation.Web/Metrics/Dashboard/Pages/Health.cshtml` as a typed RazorSlice. Render the fields below with responsive tables and native `details` for groups and failure reasons. Sort active problems first, then by collector, resource, node, run, and group using ordinal keys. Render a concise empty state per section. Use UTC labels, human-readable durations and binary sizes, accessible text, and existing theme tokens. | ✅ | 2026-12-13 |
| TASK-038 | After TASK-035 and TASK-037, render the partial and a single attention flag in `src/Presentation.Web/Metrics/Dashboard/Pages/Content.cshtml`. Update `src/Presentation.Web/Metrics/Dashboard/Pages/Index.cshtml` on initial render and the existing `createRefresher.onSuccess` at line 213. Sync the badge from the accepted fragment and preserve expanded rows by stable key for the same selection. Do not start another refresh loop. Keep the existing refresh error in the header only. | ✅ | 2026-12-13 |
| TASK-039 | After TASK-038, update `src/Presentation.Web/Metrics/DatabaseMetricsDashboardQueryService.cs` and `src/Presentation.Web/Metrics/Dashboard/Pages/Database.cshtml` at line 69. Use the matching group health for warnings and the actual reading time for displayed freshness. Keep `Active` for request eligibility. Remove a healthy lease badge as a health claim. Preserve individual reasons, chart gaps, and one-click collection. Consolidate duplicate persistence warnings in `Content.cshtml` while keeping pause scope and missing data understandable. | ✅ | 2026-12-13 |
| TASK-040 | After TASK-039, add `tests/Presentation.UnitTests/Web/Metrics/MetricsHealthDashboardTests.cs` and `tests/Presentation.UnitTests/Web/Dashboard/metrics-health.test.cjs`. Extend `tests/Presentation.UnitTests/Web/Metrics/DatabaseMetricsDashboardTests.cs` for TEST-016 through TEST-018. Verify the resulting routes and interactions under a custom dashboard base. | ✅ | 2026-12-13 |

| Section | Visible information |
|---|---|
| Collection | Collector, resource, owning node and run, state, and group details. Include interval, last attempt, last success, next expected measurement, and failure reason. Distinguish the report time from measurement times. |
| Storage | Provider, node and run, state, pending records and bytes, oldest age, in-flight work, last flush, loss breakdown, failure count, last failure time, and reason. |
| Recording | Feature, node and run, last recording time, failure count, last failure time, and reason. Omit interval and due columns. |

Show one **Health** attention badge for current degraded or stale groups, an unresolved recording failure, degraded or unreachable storage, or incomplete current coverage. Make it accessible as "Health needs attention". Keep intentional pauses visible through the existing controls. Exclude historical incidents, unsupported capabilities, warmup, and idle or unconfigured features from the badge. Keep useful inline value states. Do not repeat their explanations across tabs.

### Implementation Phase 8

- GOAL-008. Publish the behavior and verify correctness, cost, and compatibility.
- Prerequisites. Phase 7.
- Exit check. All checks in section 6 pass. Record any missing fixture or skipped check explicitly and leave the affected task open.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-041 | In `docs/features-metrics.md`, add a "Metrics health" section. Explain the three sections, group schedule, threshold formula, warmup, pause, recovery, remote reporting lag, and unknown coverage. Show a fictional `AddMetrics` example using the section and fluent override. Link it from `docs/INDEX.md` and `docs/features-storage-usage.md`. Flag any affected screenshot that still shows the old tab bar. | ✅ | 2026-12-13 |
| TASK-042 | In `docs/specs/spec-common-metrics-storage.md`, document `healthV1`, its byte limit, compatibility, scope, clear behavior, and query limits. Cross-link `docs/adr/0050-node-specific-metrics.md`. Document provider limits and why a paused remote writer cannot reliably publish a new status. | ✅ | 2026-12-13 |
| TASK-043 | Extend `tests/Infrastructure.IntegrationTests/EntityFramework/Database/Metrics/DatabaseMetricsCostTests.cs`, `tests/Presentation.UnitTests/Web/Metrics/MetricsHealthDashboardTests.cs`, and `tests/Common.UnitTests/Utilities/Metrics/MetricsRecordingHealthTests.cs` for TEST-019. Compare measured-system calls with and without dashboard polling. Verify bounded state with repeated failures, selection changes, and unique tags. | ✅ | 2026-12-13 |
| TASK-044 | After TASK-041 through TASK-043, execute TEST-020. Record commands, pass and skip counts, validation results, and remaining limitations under `artifacts/metrics-health/verification.md`. Update `plan/pln-feature-metrics-health-1.md` task dates and status only for verified work. | ✅ | 2026-12-13 |

## 3. Alternatives

- **ALT-001**. A valid lease can outlive successful measurements. Use it to decide ownership and collection eligibility only.
- **ALT-002**. One timestamp per collector would let successful I/O hide overdue size measurements. Independent group deadlines retain the evidence.
- **ALT-003**. Periodic test events would alter application totals and add work to idle processes. Use actual calls to detect recording failures.
- **ALT-004**. A health history stream or dedicated table would add writes to the storage path being diagnosed. Carry the latest report in existing state metadata.
- **ALT-005**. Polling every host or probing each database from a page would tie dashboard cost to measured systems. Read bounded reports from the Metrics store and use exact local state where available.

## 4. Dependencies

- **DEP-001**. Use the repository SDK selection in `global.json`, .NET 10 projects, existing DI, `TimeProvider`, `System.Text.Json`, and `Result<T>`. No package updates.
- **DEP-002**. Reuse `INodeIdentityProvider`, `NodeRun`, `IMetricsControl`, capture and writer workers, the lease protocol, and registered storage providers. Broadcasting remains optional for distributed controls.
- **DEP-003**. Keep the existing provider scope. SQL Server and PostgreSQL support independent nodes. Use SQLite within its configured file scope. Memory and native LiteDB cover only writers sharing their supported local store.
- **DEP-004**. Use RazorSlices, the existing Dashboard plugin, `DashboardPath`, `MetricsDashboardSelection`, and `window.bdkDashboard.createRefresher`. Reuse the current test projects, xUnit, Shouldly, NSubstitute, and Node's test runner.
- **DEP-005**. Use the existing integration fixtures for SQL Server and PostgreSQL, with Docker or their configured test connections. Use disposable files for SQLite and LiteDB. Run only against test stores.

## 5. Files

All paths in section 2 are relative to the repository root. The following groups define the change boundaries.

| ID | Files and responsibility |
|---|---|
| FILE-001 | `src/Common.Utilities/Metrics/Health/` contains the new models, policy, registry, metadata codec, and health query contract. `MetricsOptions.cs`, `MetricsBuilderContext.cs`, and `MetricsControl.cs` in its parent configure thresholds and transitions. |
| FILE-002 | `src/Common.Utilities/Metrics/MetricsService.cs`, new `src/Common.Utilities/Metrics/MetricsFeatureNames.cs`, and `src/Presentation.Web/Metrics/MetricsSnapshotService.cs` share feature resolution and recording outcomes. |
| FILE-003 | `src/Infrastructure.EntityFramework/Database/Metrics/DatabaseMetricsCollectionCoordinator.cs`, new `DatabaseMetricsHealth.cs` beside it, and the background service and coordinator in `src/Application.Storage/Usage/` from TASK-009 supply scheduled resource results. |
| FILE-004 | `src/Presentation.Web/Dashboard/DashboardSystemHistory.cs`, `src/Presentation.Web/Dashboard/ServiceCollectionExtensions.cs`, and `src/Presentation.Web/Metrics/PlatformMetricsSnapshotServices.cs` supply runtime and HTTP evidence and dashboard registration. |
| FILE-005 | `src/Common.Utilities/Metrics/Storage/` holds the queue, status, coordinator, registration, protocol, state requests, resource renewal, and bounded query changes in TASK-017 through TASK-030. Preserve the existing EF and LiteDB schemas. |
| FILE-006 | `src/Presentation.Web/Metrics/MetricsHealthDashboardQueryService.cs`, `MetricsDashboardQueryService.cs`, `DatabaseMetricsDashboardQueryService.cs`, and `src/Presentation.Web/Metrics/Dashboard/` contain the projection, route, model, RazorSlices, and refresh code. |
| FILE-007 | The unit, shared contract, JavaScript, and integration test files in TASK-006, TASK-012, TASK-016, TASK-021, TASK-026, TASK-027, TASK-034, TASK-040, and TASK-043 cover the behaviors below. |
| FILE-008 | `docs/features-metrics.md`, `docs/features-storage-usage.md`, `docs/specs/spec-common-metrics-storage.md`, and `docs/INDEX.md` describe the verified behavior. |

## 6. Testing

Use Arrange, Act, Assert, and name the subject `sut`. Advance the shared clock for deadlines. Use controlled completions for concurrency. Avoid sleeps and long performance windows.

| ID | Automated acceptance check |
|---|---|
| TEST-001 | Resolve repeated `AddMetrics` and storage-first registration. Assert one registry, default 2, section override 3, fluent override 4 in either order, rejection of zero and negative values, and no overflow on extreme intervals. |
| TEST-002 | At 30 seconds with multiplier 2, verify fresh at 60 seconds and stale one tick later. At five minutes, verify the boundary at ten minutes. For displayed runtime values, verify 13 seconds with default delays. Adjust flush and cache independently. A later write cannot change observation time. Feed the policy independent sample times and a missing timestamp. |
| TEST-003 | Exercise all seven states, mixed group precedence, repeated baselines, nested scopes, clear, and owner handoff. Advance the clock during pause. Verify a fresh eligibility period and rejection of old completions. Preserve previous timestamps until clear or replacement. |
| TEST-004 | Stub a database and its instance. Read rates while sizes stop. Assert only sizes become stale and the database degrades. Fail one read, deny another, simulate disabled timing, idle latency, and lost authority. Assert per-value reasons and no fabricated zero. A queued manual request alone changes no timestamp. |
| TEST-005 | Exercise all three usage workers with deterministic startup delay and jitter. Check alias resolution, unsupported providers, empty stores, partial estimates, busy reads, timeouts, successful manual capture, and a delayed response after lease loss. Verify one health group per physical feature store. |
| TEST-006 | Run the existing timer with only runtime, only HTTP, and both services. Fail one read while the other succeeds. Verify independent status, baseline reset, no extra timer, and no new observation when a page refreshes. |
| TEST-007 | Record concurrent counters, durations, gauges, and paired work across pause and clear. Force an instrument conflict and a nonfatal listener error. Verify one failure per failed call, preserved totals, no recursive diagnostics, automatic recovery, and no expiry after a day without events. |
| TEST-008 | Complete an admitted HTTP 500 and a business failure counter. Verify two successful recording paths, no instrumentation failure, and no per-route state. Reject a duplicate receipt and one crossing a pause. |
| TEST-009 | Backdate an observation before admission. Check normal buffering, exact 20-second default delay, one tick overdue, checkpoint replacement, active retries, eviction, and an empty queue. Verify age follows admission and counts include in-flight records once. |
| TEST-010 | Fail a write, reopen successfully, fail admission, and resume. Distinguish unavailable from degraded. Drain with a new loss, then complete a clean writer cycle. Assert automatic recovery, retained last incident, no duplicate loss, and explicit clear resetting diagnostics. |
| TEST-011 | Run the common state tests against memory, SQL Server, PostgreSQL, SQLite, and LiteDB. Round-trip reports, read old `NodeRun` JSON, reject malformed or oversized reports, and preserve the original node fields, state limits, pending marker, and compare-exchange semantics. |
| TEST-012 | Advance generation during a renewal and change owners while a result is in flight. Verify the old report cannot reappear. Assert storage pause produces zero provider calls, including health, state renewals, and sweep. Resume without replaying old state. |
| TEST-013 | Two hosts share a resource. Pause node A locally while B owns it. Select A, B, an exact run, and All nodes. Verify one resource with B's evidence in each view. Repeat with concurrent runs of one node, failover, and a retained expired writer. |
| TEST-014 | Check exact-run mismatch, node filtering, short pages, byte and page limits, malformed metadata, provider timeout, cache expiry, and invalidation during clear. Assert bounded calls per page, no history reads, no per-owner queries, and explicit incomplete coverage. |
| TEST-015 | Check independently dated usage payload and allocation fields and actual runtime and HTTP times. Distinguish a fresh collection report with delayed published values from a failed collector with a healthy writer. Simulate missed remote renewals, an unreachable store, and a paused serving process viewing another node. Verify no remote health is inferred from local controls. |
| TEST-016 | Request the Health route and fragment under a custom dashboard base. Assert inherited authorization, pinned node and run, all three sections, encoded labels, readable sizes and UTC timestamps, empty states, owner details, and no confidential fields. |
| TEST-017 | Verify one badge across all Metrics tabs on failure, removal on recovery, and silence for healthy, idle, warming, historical, and capability-only states. Assert a single refresh error, preserved Tools behavior, and no healthy lease masquerading as measurement health. |
| TEST-018 | Test initial render, manual and interval refresh, selection changes during a pending request, stale responses, expanded details, and failed refresh. Check keyboard navigation and readable badge text. Check light, dark, and monochrome themes at 375 and 1280 CSS pixels with a disposable dashboard fixture. |
| TEST-019 | Record 100,000 operations with distinct tag values across a fixed feature set. Assert registry entry count stays fixed. Count reader and provider calls over identical scheduled and manual work with zero and 100 dashboard refreshes. Assert zero additional monitored reads, renewals, measurements, and health-only writes. Count bounded Metrics store reads separately. |
| TEST-020 | Run the following commands from the repository root in order. Require a successful build, nonempty discovery for each filter, zero failures, and clean whitespace. Check public XML examples, relative links, and changed screenshots. Record actual fixture availability, browser checks, skips, and results. |

```sh
dotnet build
dotnet test tests/Common.UnitTests/Common.UnitTests.csproj --no-build --filter "FullyQualifiedName~Metrics"
dotnet test tests/Application.UnitTests/Application.UnitTests.csproj --no-build --filter "FullyQualifiedName~StorageUsage"
dotnet test tests/Infrastructure.UnitTests/Infrastructure.UnitTests.csproj --no-build --filter "FullyQualifiedName~DatabaseMetrics"
dotnet test tests/Presentation.UnitTests/Presentation.UnitTests.csproj --no-build --filter "FullyQualifiedName~Metric|FullyQualifiedName~DashboardSystemHistory|FullyQualifiedName~StorageUsage"
dotnet test tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj --no-build --filter "FullyQualifiedName~MetricsStorageContractTests|FullyQualifiedName~DatabaseMetricsOwnershipTests|FullyQualifiedName~DatabaseMetricsSharedOwnershipTests|FullyQualifiedName~StorageUsageResourceOwnershipTests|FullyQualifiedName~DatabaseMetricsCostTests|FullyQualifiedName~MetricsRegistrationTests"
node --test tests/Presentation.UnitTests/Web/Dashboard/metrics-health.test.cjs tests/Presentation.UnitTests/Web/Dashboard/metrics-charts.test.cjs tests/Presentation.UnitTests/Web/Dashboard/dashboard-refresher.test.cjs
git diff --check
```

### Verification on 2026-12-13

All eight phases and 44 tasks passed their exit checks. The solution built with zero warnings and errors. The selected suites passed 435 unit tests, 103 integration tests and 31 JavaScript tests. Two opt-in memory scale profiles were skipped. The database cost checks ran through one million rows. The disposable dashboard fixture passed six Chromium checks across three themes and two viewport widths.

The local report at `artifacts/metrics-health/verification.md` lists the commands, provider fixtures, checks and limitations. The Metrics guide flags the older dashboard captures.

## 7. Risks & Assumptions

- **RISK-001**. A paused or disconnected writer cannot publish current health through its store. Keep local evidence available and date the last remote report. A lease expiry establishes lost authority only.
- **RISK-002**. Replacing pending checkpoints can hide a stalled writer. Preserve the earliest outstanding admission until the replacement settles. Keep storage failures independent of successful collector reads.
- **RISK-003**. Extra metadata can exhaust provider page budgets. Validate byte limits before writing and show partial coverage when reading. Verify existing node, resource, and on-demand queries still work.
- **RISK-004**. A late task can report against a different owner. Validate the attempt receipt at completion and the report generation and fence on publication and read.
- **RISK-005**. Instrumentation can count its own diagnostics or treat business errors as recording failures. Exclude health diagnostics and gauge polling. Count only failures in the recording path.
- **ASSUMPTION-001**. Carry the latest health report on existing state renewals. The default writer renewal is 20 seconds and resource renewal is 10 seconds. Remote visibility can lag local health. The scope excludes a separate incident history or timeline.
- **ASSUMPTION-002**. Use a positive integer multiplier, the optional `Metrics:Health` section, and a 16 KiB optional report limit. Keep diagnostics cumulative per run and clear generation. These are implementation choices for the configurable threshold and bounded reporting.
- **ASSUMPTION-003**. Successful recording means an admitted DevKit recording call completed. This cannot prove that an external exporter received it. A quiet event producer has no expected deadline.

## 8. Related Specifications / Further Reading

- [Metrics feature guide](../docs/features-metrics.md)
- [Storage usage snapshots](../docs/features-storage-usage.md)
- [Metrics storage contract](../docs/specs/spec-common-metrics-storage.md)
- [Node-specific metrics architecture](../docs/adr/0050-node-specific-metrics.md)
- [Dashboard routing and access](../docs/features-presentation-dashboard.md)
- [Database metrics implementation plan](./pln-feature-database-metrics-1.md)
- [Node-specific metrics implementation plan](./pln-feature-node-specific-metrics-1.md)
