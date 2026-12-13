---
goal: 'Collect database and instance metrics through EF Core registrations and display their history in the Metrics dashboard'
version: '1.0'
date_created: '2026-12-13'
last_updated: '2026-12-13'
owner: 'bITdevKit maintainers'
status: 'Completed'
tags: ['feature', 'metrics', 'database', 'entity-framework', 'dashboard']
---

# Introduction

![Status: Completed](https://img.shields.io/badge/status-Completed-brightgreen)

Add a **Database** tab to Metrics so an operator can compare database I/O and growth with engine CPU and I/O over the same time range. Opt in on each EF Core registration. For example, two modules using different schemas in `Catalog` and a third using `Orders` on the same SQL Server should produce two database histories and one instance history. Selecting `Catalog` shows its own measurements alongside that single instance history.

## 1. Requirements & Constraints

- **REQ-001**: Expose independent `WithDatabaseMetrics` and `WithInstanceMetrics` methods on the SQL Server, PostgreSQL and SQLite registration chains. Each opts in only its own scope. Support database-only, instance-only, both and neither.
- **REQ-002**: Resolve each physical resource once per host. The first enabled registration for each resource supplies settings and the connection. Ignore disabled registrations. Share matching registrations silently. Warn once per conflicting resource on that host and keep the first settings. A later instance opt-in can establish an instance even if the database already has a collector.
- **REQ-003**: Coordinate eligible hosts through the configured Metrics store. Use separate renewable leases for a database and its instance. A new owner uses its own settings. Preserve collector node and run for provenance. A shared resource appears once for any node or run selection.
- **REQ-004**: Collect CPU, I/O and sizes where available. Always identify scope, units, measurement time and capability. Keep query tracing, deadlocks, transactions, table estimates and new engine extensions outside this feature.
- **REQ-005**: Schedule rates and sizes independently. Collect sizes on first admission and on demand. Establish a rate baseline on first admission. Allow one in-flight operation per resource, including connection disposal. A slow database must leave other resources eligible.
- **REQ-006**: Apply the existing Metrics startup switches, dashboard controls, broadcasting when configured, local overrides and nested suspension scopes. Disabling collection blocks scheduled and manual measurements while retained history stays readable. Pausing storage suspends shared collection, lease work and export. Serve only cached stale selections during a storage pause.
- **REQ-007**: Retain typed observations and resource descriptors across restarts with a durable provider. Keep inactive resources selectable until their observations expire or are cleared. Use existing retention, sweep, query budgets and clear generation. Preserve the current process-local limits of memory storage.
- **REQ-008**: Add a routed Database view with a resource selector, current values, timestamps and history. Selecting a database shows its related instance separately. Selecting an instance shows only that instance. Group SQLite files by host. Never sum overlapping scopes.
- **REQ-009**: **Tools → Collect snapshot** queues the selected active database and its enabled, eligible instance, or just the selected instance. Include all supported groups, even sizes that are not due. Repeated clicks coalesce. Manual and interval refresh read the eventual publication. Inactive selections cannot trigger work.
- **SEC-001**: Keep credentials, connection strings, usernames, SQL text, server addresses and full file paths out of identifiers exposed to callers, telemetry, stored descriptors, URLs, logs and errors. Persist opaque keys and sanitized display labels. Use fixed queries and provider parameters. Do not modify monitored objects, privileges or statistics settings.
- **SEC-002**: Apply dashboard authorization, the existing same-origin action check and POST semantics. Resolve targets from a validated resource ID and the server-side relationship. Never accept a connection, query, instance override or list of targets from HTTP.
- **CON-001**: Use independently owned background connections. No monitoring SQL from startup registration, application requests, dashboard actions, refreshes or Meter callbacks. Reads and marker writes to the Metrics store remain permitted under its controls, including when both contexts use the same physical database.
- **CON-002**: Read engine counters and metadata only. Avoid application table and index scans, per-table queries, long lock waits, busy retries beyond the deadline and catch-up bursts. Bound command count independently of application row count. File and segment counts can still affect cost.
- **CON-003**: Reuse `__Metrics_Records` and `__Metrics_State` without schema changes. The monitored context can differ from the storage context and needs no metrics sets. Keep the existing two annotated sets on `IMetricsDbContext`. Require neither Jobs nor Broadcasting for collection.
- **PAT-001**: Keep shared payloads and store contracts in Common, EF registration and native readers in Infrastructure, and dashboard code in Presentation. Use the existing `BackgroundWorkerService`, `IMetricsControl`, `MetricsResourceCoordinator` and `IMetricsStorageQueryService`.
- **GUD-001**: Follow repository C# conventions, public type and XML example requirements. Use `TimeProvider`, cancellation tokens, structured warnings, bounded reason codes and existing `Result<T>` conventions. Use fictional names and routes in published documentation.

### Registration contract

The following example shows the two independent scopes. The methods return the same provider builder, so creator and outbox methods remain chainable. Calling either method without arguments enables its scope with defaults. Support an action alone or an `IConfiguration` section with an optional action.

```csharp
services.AddSqlServerDbContext<CatalogDbContext>(o => o
        .UseConnectionString(connectionString)
        .UseLogger())
    .WithDbContextFactory()
    .WithHealthCheck()
    .WithDatabaseMetrics(configuration.GetSection("Catalog:DatabaseMetrics"),
        m => m.SizeInterval(TimeSpan.FromMinutes(5)))
    .WithInstanceMetrics(configuration.GetSection("Catalog:InstanceMetrics"));
```

```json
{
  "Catalog": {
    "DatabaseMetrics": {
      "Enabled": true,
      "CollectionInterval": "00:00:30",
      "SizeInterval": "00:05:00",
      "CollectionTimeout": "00:00:03"
    },
    "InstanceMetrics": {
      "Enabled": false,
      "CollectionInterval": "00:00:30",
      "CollectionTimeout": "00:00:03"
    }
  }
}
```

Apply defaults, bind the supplied section, then apply only explicit fluent assignments. In this example the instance stays disabled. `Enabled(false)` disables a registration in code. The Metrics runtime controls can suspend any enabled resource. They cannot create an opt-in. Read module settings during registration.

| Option and fluent method | Default | Scope and validation |
|---|---|---|
| `Enabled(bool)` | `true` when called | Both. Omitting the extension leaves its scope unregistered. |
| `CollectionInterval(TimeSpan)` | 30 seconds | Both. CPU and I/O cadence for supported groups. |
| `SizeInterval(TimeSpan)` | 5 minutes | Database. Instance size is outside the initial catalog. |
| `CollectionTimeout(TimeSpan)` | 3 seconds | Both. One total budget per resource attempt, including opening, capability checks and all due reads. |
| `DatabaseIdentity(string)` | Derived database key | Database. Explicit stable database alias within an instance or SQLite host. |
| `InstanceIdentity(string)` | Derived endpoint or SQLite host key | Both. Use the same override across alias registrations and nodes to link databases to their instance. SQLite uses this as the host override. |
| `DisplayName(string)` | Provider, scope and first 12 hex digits of ID | Both. Optional public label of 1–64 letters, digits, spaces, hyphens or underscores. Disambiguate duplicates with the ID suffix. |

Validate enabled durations as positive, finite, representable timer spans. Trim identity overrides, reject blank values and values longer than 128 characters, and compare them case-sensitively. Use the provider's effective builder connection after host resolution. Normalize server protocol, host, port and named instance without folding distinct catalog names. Exclude credentials, module, schema, search path, context type and logical node. Require an explicit alias when the effective target is ambiguous. Surface `identity-unresolved` without starting a speculative collector.

Derive opaque IDs with `MetricsStorageIdentity.Hash` over separate components. Use `database_metrics`, provider and `instance` plus the endpoint identity for the parent key. Use `database_metrics`, provider and `database` plus the parent key and catalog identity for each child. Use `sqlserver`, `postgres` and `sqlite` as provider codes. For SQLite use a normalized physical host name independent of `NodeId` and a canonical absolute file path with platform-aware comparison. The host key groups files only. It never creates a SQLite server. Keep disabled or unsupported instance configurations from suppressing database monitoring.

### Measurement contract

Use one storage source `database_metrics` and feature `database`. The public instrument prefix is `bdk_database_` for a database and `bdk_database_instance_` for an instance. Append the suffixes below. Register a fixed catalog of double observable gauges. Keep raw counters in the local sampler. Store byte counts as checked 64-bit integers until export and calculate rates from deltas before converting to double.

| Provider and owner | Native source | Suffixes and meaning |
|---|---|---|
| SQL Server database | [File I/O counters](https://learn.microsoft.com/en-us/sql/relational-databases/system-dynamic-management-objects/sys-dm-io-virtual-file-stats-transact-sql) with `DB_ID(), NULL` | `read_bytes_per_second`, `write_bytes_per_second`, `read_operations_per_second`, `write_operations_per_second`, `read_latency_ms`, `write_latency_ms` across the database files. Sum matched counter deltas by direction before division. |
| SQL Server database | [Database files](https://learn.microsoft.com/en-us/sql/relational-databases/system-catalog-views/sys-database-files-transact-sql), [FILEPROPERTY](https://learn.microsoft.com/en-us/sql/t-sql/functions/fileproperty-transact-sql) and [log space](https://learn.microsoft.com/en-us/sql/relational-databases/system-dynamic-management-objects/sys-dm-db-log-space-usage-transact-sql) | `data_allocated_bytes`, `data_used_bytes`, `data_free_bytes` for ROWS files from pages × 8192 and `SpaceUsed`. `log_allocated_bytes` from LOG files. `log_used_bytes` and `log_free_bytes` use the log DMV's occupied and total bytes. Keep files and usable log space distinct. A missing used-page count invalidates the dependent totals. |
| SQL Server instance | [Engine process counters](https://learn.microsoft.com/en-us/sql/relational-databases/system-dynamic-management-objects/sys-dm-os-sys-info-transact-sql) | `cpu_time_ms` is the interval delta of `process_user_time_ms` plus `process_kernel_time_ms`. `cpu_cores` divides that delta by elapsed milliseconds. Check `sqlserver_start_time`. Never attribute engine CPU to a database. |
| PostgreSQL database | [Database statistics](https://www.postgresql.org/docs/16/monitoring-stats.html#MONITORING-PG-STAT-DATABASE-VIEW) for `current_database()` | `blocks_read_per_second` and `buffer_hits_per_second` from `blks_read` and `blks_hit`. `block_read_time_ms` and `block_write_time_ms` are interval totals from `blk_read_time` and `blk_write_time` when [I/O timing](https://www.postgresql.org/docs/current/runtime-config-statistics.html#GUC-TRACK-IO-TIMING) is enabled. No per-operation latency without matching operation counts. |
| PostgreSQL database | [Database size](https://www.postgresql.org/docs/current/functions-admin.html#FUNCTIONS-ADMIN-DBSIZE) | `size_bytes` from `pg_database_size(current_database())` across schemas. Exclude cluster-wide WAL. The [implementation](https://doxygen.postgresql.org/dbsize_8c_source.html) walks filesystem metadata. Run on the size cadence. |
| PostgreSQL instance | [PostgreSQL 16 I/O](https://www.postgresql.org/docs/16/monitoring-stats.html#MONITORING-PG-STAT-IO-VIEW), [17 I/O](https://www.postgresql.org/docs/17/monitoring-stats.html#MONITORING-PG-STAT-IO-VIEW) and [18 I/O](https://www.postgresql.org/docs/18/monitoring-stats.html#MONITORING-PG-STAT-IO-VIEW) | Use the six I/O suffixes in the SQL Server database row with the instance prefix. Aggregate `pg_stat_io` relation and temporary relation rows across the cluster. Detect `op_bytes` times counts or native `read_bytes` and `write_bytes` per row. Exclude WAL and unsupported operations. Require timing and matching operation populations for latency. A missing view or all-null inputs mean unavailable. |
| SQLite database | [Page pragmas](https://www.sqlite.org/pragma.html) for `main` | `page_allocated_bytes`, `page_free_bytes` and `page_occupied_bytes` equal `page_size` times `page_count`, `freelist_count` and their difference, respectively. These describe database pages. Avoid claims about logical payload or physical database plus WAL length. |

Show growth using the original size points. Label engine I/O accurately because the OS can satisfy reads from cache. PostgreSQL core CPU, SQLite engine CPU, SQLite database-wide I/O and an independent SQLite instance are unavailable. A SQLite instance-only opt-in yields an explanatory capability state without an instance lease or periodic connection. Do not use query duration, application CPU or fresh connection counters as substitutes. Publish CPU percentage only when a reliable engine capacity is known. The initial catalog uses core equivalents.

| Condition | Required result |
|---|---|
| Success | Use UTC observation time and actual monotonic elapsed time. Divide byte and operation deltas by elapsed seconds. Divide elapsed I/O milliseconds by matching operations per direction for mean latency. An idle interval can have zero throughput and a gap in latency. |
| Baseline or reset | Emit a rate gap on first sample, counter decrease, nonpositive elapsed time, reset marker change, changed file or participant set, failover, pause, lost authority or clear. Resume on the next comparable pair. Never subtract counters from different owners or process runs. |
| Unsupported, denied or disabled | Mark only dependent values unavailable with `unsupported`, `permission-denied` or `statistics-disabled`. Keep other groups. Do not export placeholder zeros, grant privileges, change server settings or install extensions. |
| Timeout, busy or transient fault | Keep each last good value and original timestamp, mark it stale with `timeout`, `busy` or `read-failed` and leave a history gap. With no prior value show unavailable. Retry at the next due interval or explicit request. Rebaseline failed rate groups. |
| Group not due | Leave the checkpoint value and its timestamp unchanged. Omit the group from that history point. A skipped size read produces neither a new size point nor a gap. |
| Paused, inactive or expired | Show control state separately from metric capability. Use active leases to establish eligibility and retained checkpoints for discovery. A missing collector leaves retained history inactive. Expired and cleared observations disappear through normal provider rules. |

## 2. Implementation Steps

Paths are relative to the repository root. Line anchors refer to revision `96857886a`. New symbols and filenames below define proposed implementation choices. Phases depend only on their listed goals. Tasks within each phase may run in parallel except where an explicit predecessor is given. Run builds and tests sequentially in this worktree. Record a check mark and ISO completion date only after the task's verification passes.

### Implementation Phase 1

- GOAL-001: Define the typed observations, configuration and resource identity contracts.
- Dependencies are limited to the existing repository.
- Completion requires TEST-001 and TEST-002 to pass for all three provider codes with zero connections opened.

| Task | Description | Completed | Date | Verification | Verification |
|------|-------------|-----------|------|--------------|--------------|
| TASK-001 | In `src/Common.Utilities/Metrics/Database/DatabaseMetricsModels.cs` add `DatabaseMetricsDescriptor`, `DatabaseMetricValue` and `DatabaseMetricsSnapshot`. Store payload version 1, provider, scope, resource ID, parent/group ID, sanitized label, expected intervals, attempted groups, UTC attempt time and per-field value, observed time, state and reason. Keep lease secrets out of payloads. | ✅ | 2026-12-13 | Descriptor round trips and redaction, TEST-001–002 |
| TASK-002 | In `src/Common.Utilities/Metrics/Database/DatabaseMetricCatalog.cs` implement `GetDefinitions` and `TryResolve` from the measurement table. Assign units `By`, `By/s`, `{operation}/s`, `{block}/s`, `ms` and `{core}`. Include provider, scope, group, supported fields and display labels. Reject nonfinite or negative measurements. | ✅ | 2026-12-13 | Catalog suffix and unit assertions, TEST-001 |
| TASK-003 | In `src/Infrastructure.EntityFramework/Database/Metrics/DatabaseMetricsOptions.cs` and `DatabaseMetricsOptionsBuilder.cs` implement the two scopes, section binding, fluent methods and `Validate` from the registration contract. Use a separate instance builder without database-only methods. Freeze the effective settings before deduplication. | ✅ | 2026-12-13 | Fluent precedence and validation, TEST-001 |
| TASK-004 | After TASK-001 and TASK-003, implement `DatabaseMetricsIdentity.Resolve` and `DatabaseMetricsRegistry` in `src/Infrastructure.EntityFramework/Database/Metrics/DatabaseMetricsIdentity.cs` and `DatabaseMetricsRegistry.cs`. Hash provider-normalized components, link parent IDs independently of registration order, resolve enabled duplicates per scope and emit one redacted warning for conflicting settings. Retain private connection factories separately from descriptors. | ✅ | 2026-12-13 | Duplicate physical targets, aliases and warnings, TEST-002 |
| TASK-005 | After TASK-001 and TASK-002, define `IDatabaseMetricsReader.ReadAsync`, `DatabaseMetricsReadRequest` and `DatabaseMetricsReadResult` in `src/Infrastructure.EntityFramework/Database/Metrics/IDatabaseMetricsReader.cs`. Pass the due groups, remaining budget and cancellation token. Return independent group results, raw cumulative values, participant keys, reset markers and timing availability. | ✅ | 2026-12-13 | Reader group and deadline fixtures, TEST-005–008 |
| TASK-006 | After TASK-004 and TASK-005, add `DatabaseMetricsContractTests` in `tests/Infrastructure.UnitTests/EntityFramework/Database/Metrics/DatabaseMetricsContractTests.cs`. Exercise `Register`, `Resolve`, `Validate` and `GetDefinitions` against TEST-001 and TEST-002, including serialized redaction checks. | ✅ | 2026-12-13 | DatabaseMetricsContractTests |

### Implementation Phase 2

- GOAL-002: Add exact shared-resource reads and requests without changing feature-wide storage usage behavior.
- Dependencies are limited to the current Metrics storage contracts. This phase can proceed alongside GOAL-001.
- Completion requires TEST-003 and TEST-004 to pass, including the existing document, blob and file behavior.

| Task | Description | Completed | Date | Verification | Verification |
|------|-------------|-----------|------|--------------|--------------|
| TASK-007 | In `src/Common.Utilities/Metrics/Storage/IMetricsStorageQueryService.cs` extend `MetricsStorageReadQuery` with an optional exact shared-resource filter. In `MetricsStorageQueryService.cs` update `ValidateAndKey` and `ReadCoreAsync` to validate, deduplicate and sort keys, bind them to the cache and enforce `QueryMaxSeries`. Use existing `MetricsCheckpointQuery.ResourceId` and exact stream history seeks. An empty explicit filter selects nothing. Preserve the unfiltered path. | ✅ | 2026-12-13 | ReadAsync_DatabaseAndParent_SeeksOnlyExactSharedStreams |
| TASK-008 | After TASK-007, add bounded `ReadResourcesAsync` discovery in `src/Common.Utilities/Metrics/Storage/IMetricsStorageQueryService.cs` and `MetricsStorageQueryService.cs`. Page shared checkpoints by source independently of histories, joining lease state by feature and opaque key. Use the store clock, current generation, cursor binding, cache invalidation, pause behavior, command deadline, page and byte limits. Distinguish incomplete discovery from confirmed inactivity. | ✅ | 2026-12-13 | DatabaseMetricsQueryTests paging, pause and expiry |
| TASK-009 | In `src/Common.Utilities/Metrics/Storage/MetricsStorageCoordinationModels.cs` and `MetricsStorageProtocol.cs` extend `MetricsResourceCollectionRequest` and `RequestCollectionAsync` for optional exact-target eligibility. Validate feature, resource ID, generation and unexpired ownership at each compare-exchange attempt before coalescing a marker. Retain the existing finite request lifetime and legacy request behavior. | ✅ | 2026-12-13 | MetricsResourceCoordinatorTests request expiry and wrong feature |
| TASK-010 | After TASK-009, extend `OnRequested`, `CanRequestAsync`, `RenewAsync` and `RequestCollectionAsync` in `src/Common.Utilities/Metrics/Storage/MetricsResourceCoordinator.cs` with resource-specific dispatch. Seek targeted state directly. Send only the matching resource to the callback, retry queue refusal before expiry, and report accepted and rejected targets separately. Retain feature-wide overloads. | ✅ | 2026-12-13 | Targeted callback and admission cases in TEST-004 |
| TASK-011 | After TASK-008 and TASK-010, extend `tests/Common.UnitTests/Utilities/Metrics/Storage/MetricsResourceCoordinatorTests.cs` and add `DatabaseMetricsQueryTests.cs` beside it. Use a provider spy and controlled clock to verify TEST-003 and TEST-004, including marker expiry, unrelated resources and cache isolation. | ✅ | 2026-12-13 | Common metrics suite in common.trx |

### Implementation Phase 3

- GOAL-003: Implement metadata readers and counter calculations for all three database engines.
- Depends on GOAL-001.
- Completion requires TEST-005 through TEST-008. Record provider versions, per-group command counts and observed capability states.

| Task | Description | Completed | Date | Verification | Verification |
|------|-------------|-----------|------|--------------|--------------|
| TASK-012 | In `src/Infrastructure.EntityFramework/Database/Metrics/DatabaseMetricsCalculator.cs` implement `Calculate` and `Reset`. Keep one previous comparable observation per resource and group. Compare reset markers and participants before summing deltas, apply the measurement formulas and invalidate only affected fields. Add deterministic arithmetic cases in `tests/Infrastructure.UnitTests/EntityFramework/Database/Metrics/DatabaseMetricsCalculatorTests.cs`. | ✅ | 2026-12-13 | DatabaseMetricsCalculatorTests |
| TASK-013 | In `src/Infrastructure.EntityFramework/Database/Metrics/DatabaseMetricsReadScope.cs` implement `OpenAsync` and `ExecuteGroupAsync`. Suppress ambient enlistment, use an independently disposed native connection, calculate the remaining total deadline before every step, propagate cancellation, cap positive command timeouts, and map errors to safe group reasons. Run independent reads outside a transaction that could abort remaining groups. | ✅ | 2026-12-13 | OpenAsync_ExpiredSizeBudget_PreservesRatesAndSuppressesEnlistment |
| TASK-014 | After TASK-013, add `src/Infrastructure.EntityFramework.SqlServer/Database/Metrics/SqlServerDatabaseMetricsReader.cs`. Implement `ResolveIdentity` with `SqlConnectionStringBuilder` and `ReadAsync` with the SQL Server rows above. Separate instance CPU, database file I/O, data allocation and log occupancy permission boundaries. Track file identity and reset markers, widen page arithmetic, apply a short lock timeout bounded by remaining budget and restore the original session setting before pooling. | ✅ | 2026-12-13 | SQL Server 2022 native reader and restricted login, TEST-006 |
| TASK-015 | After TASK-013, add `src/Infrastructure.EntityFramework.Postgres/Database/Metrics/PostgresDatabaseMetricsReader.cs`. Implement `ResolveIdentity` with `NpgsqlConnectionStringBuilder` and `ReadAsync` with the PostgreSQL rows above. Qualify `pg_catalog` objects, inspect version and columns before selecting either I/O shape, check `track_io_timing`, `stats_reset` and postmaster start. Restrict size work to due calls. Isolate timeouts and restore session settings. | ✅ | 2026-12-13 | PostgreSQL 16 and 18 plus 17 row fixture, TEST-007 |
| TASK-016 | After TASK-013, add `src/Infrastructure.EntityFramework.Sqlite/Database/Metrics/SqliteDatabaseMetricsReader.cs`. Implement `ResolveIdentity` with `SqliteConnectionStringBuilder` and `ReadAsync` using a read-only existing file and the three `main` pragmas. Skip unsupported in-memory, temporary and missing targets without creating a file. Bound synchronous work and busy waits, reject inconsistent page counts and discard late results. Avoid `dbstat`, checkpoint operations and polling unsupported groups. | ✅ | 2026-12-13 | Read-only SQLite file, busy writer and memory cases, TEST-008 |
| TASK-017 | After TASK-012 and TASK-014 through TASK-016, add `tests/Infrastructure.IntegrationTests/EntityFramework/Database/Metrics/DatabaseMetricsReaderTests.cs`. Exercise `ReadAsync` and `Calculate` against disposable SQL Server, PostgreSQL and SQLite targets per TEST-005 through TEST-008, with restricted logins and controlled busy cases. | ✅ | 2026-12-13 | DatabaseMetricsReaderTests and cost.json |

### Implementation Phase 4

- GOAL-004: Run scheduled and on-demand sampling under Metrics controls and publish fenced observations.
- Depends on GOAL-002 and GOAL-003.
- Completion requires TEST-009 through TEST-011. Each completed attempt under a valid lease produces one logical sample, with at most one checkpoint update and one history entry.

| Task | Description | Completed | Date | Verification | Verification |
|------|-------------|-----------|------|--------------|--------------|
| TASK-018 | In `src/Infrastructure.EntityFramework/Database/Metrics/DatabaseMetricsSnapshotService.cs` implement `Publish`, `Capture`, `CompleteCapture`, `Restore` and `Reset` via `IMetricsStorageSource`. Use one stable stream per resource and `MetricsOwner.ForResource`. Store a latest checkpoint and sparse history per attempt using `MetricsStorageObservation`. Keep last-good timestamps, cap pending points by `HistoryPoints` and advance export watermarks only through the existing capture protocol. Restore only into detached read projections. | ✅ | 2026-12-13 | Capture_LimitsPendingHistoryAndExpiresOldPoints |
| TASK-019 | After TASK-018, implement `CollectAsync` in `src/Infrastructure.EntityFramework/Database/Metrics/DatabaseMetricsCollectionCoordinator.cs`. Acquire separate collection and storage operation admissions, then obtain `MetricsResourceAuthority` before any native work. Capture token, fence, generation, request ID and collection version at admission. Revalidate before publishing and drop obsolete results. Attach captured authority to observations. Only a fenced store write may acknowledge a matching request. | ✅ | 2026-12-13 | Clear_RejectsLateCompletion and shared ownership cases |
| TASK-020 | After TASK-019, implement `ExecuteIterationAsync` and `RequestCollection` in `src/Infrastructure.EntityFramework/Database/Metrics/DatabaseMetricsCollectionService.cs` using `BackgroundWorkerService`. Register resources and callbacks with the existing lease coordinator. Use the existing capture tick as the scheduler resolution, independent due times and a bounded queue with one pending entry per registered resource. Prioritize requests and skip missed ticks. Keep native work outside the lease renewal loop. | ✅ | 2026-12-13 | Collect_SchedulesRateAndSizeIndependently and browser publication |
| TASK-021 | After TASK-020, handle lifecycle transitions in `src/Infrastructure.EntityFramework/Database/Metrics/DatabaseMetricsCollectionCoordinator.cs` and `DatabaseMetricsCollectionService.cs`. Reset baselines on control transitions, lease changes and clear. Respect async suspension drain and cancellation. Keep per-key exclusion until native work actually exits. If a request arrives during a scheduled read, queue a fresh attempt and acknowledge the request only from that later attempt. | ✅ | 2026-12-13 | Pause_DrainsAndRebaselines and request during a read |
| TASK-022 | After TASK-018, implement `Observe` and `Dispose` in `src/Infrastructure.EntityFramework/Database/Metrics/DatabaseMetricsPublisher.cs`. Register each instrument once with `IMetricsService.RegisterObservableGauge` when available. Export only fresh cached values belonging to current authority. Supply `resource_id` and existing authority tags, provider and scope. Suppress node/run ownership and omit unavailable, stale and baseline-only values. | ✅ | 2026-12-13 | Gauges_OnlyExportFreshOwnedValues |
| TASK-023 | In `src/Presentation.Web/Metrics/MetricsSnapshotService.cs` extend the listener exclusion at `InstrumentPublished` near line 157 and the measurement guard to recognize the fixed database catalog. Keep external gauges available. Prevent a second copy in `app_metrics` or a node-local App total. | ✅ | 2026-12-13 | Capture_DatabaseGauges_PollsOnlyFromExternalListener |
| TASK-024 | After TASK-021 through TASK-023, implement TEST-009 through TEST-011 in `tests/Infrastructure.UnitTests/EntityFramework/Database/Metrics/DatabaseMetricsCollectionTests.cs` and `tests/Presentation.UnitTests/Web/Metrics/DatabaseMetricsPublisherTests.cs`. Use fake readers, a controllable clock, a blocked read and fenced in-memory writes in Infrastructure. In Presentation use a real Meter listener and synthetic catalog gauges to verify the App exclusion. | ✅ | 2026-12-13 | DatabaseMetricsCollectionTests and DatabaseMetricsPublisherTests |

### Implementation Phase 5

- GOAL-005: Connect the collectors to each existing provider builder and verify module composition.
- Depends on GOAL-004.
- Completion requires TEST-012 to pass with either registration order, including a storage context different from the monitored context.

| Task | Description | Completed | Date | Verification | Verification |
|------|-------------|-----------|------|--------------|--------------|
| TASK-025 | In `src/Infrastructure.EntityFramework/Database/Metrics/DatabaseMetricsRegistration.cs` implement `Register` for one enabled descriptor. Use `AddMetricsStorageSource("database_metrics", ...)` and singleton registration guards for the registry, coordinator, worker, publisher and snapshot owner. Preserve any configured Metrics provider, options and controls. Resolve optional `IMetricsService` at runtime. Skip all worker setup when no effective resource requires reads. | ✅ | 2026-12-13 | Modules_DeduplicatePhysicalStores in both registration orders |
| TASK-026 | After TASK-025, add `WithDatabaseMetrics<TContext>` and `WithInstanceMetrics<TContext>` to `src/Infrastructure.EntityFramework.SqlServer/DbContextBuilderContextExtensions.cs`, `src/Infrastructure.EntityFramework.Postgres/DbContextBuilderContextExtensions.cs` and `src/Infrastructure.EntityFramework.Sqlite/DbContextBuilderContextExtensions.cs`. Delegate the overloads to `Register` with each provider's reader and resolved `ConnectionString`. Return the original concrete builder instance. Do not require a registered EF factory. | ✅ | 2026-12-13 | ProviderBuilders_ShareWithoutFactories and InstanceOnly_RequiresNoDatabaseOptIn |
| TASK-027 | After TASK-026, add `tests/Infrastructure.UnitTests/EntityFramework/Database/Metrics/DatabaseMetricsRegistrationTests.cs`. Compile each overload, exercise `AddMetrics` before and after the provider registration and check TEST-012. Resolve the coordinator without opening monitored connections or resolving a scoped application context from the root provider. | ✅ | 2026-12-13 | DatabaseMetricsRegistrationTests |
| TASK-028 | After TASK-026, demonstrate the sibling calls in `examples/WeatherFiesta/WeatherFiesta.Presentation.Web.Server/Modules/Core/CoreModule.cs`, `Register` near line 108, directly after `WithHealthCheck`. Bind `DatabaseMetrics` and `InstanceMetrics` from separate root sections. Set both disabled in `examples/WeatherFiesta/WeatherFiesta.Presentation.Web.Server/appsettings.json` and enable both in its `appsettings.Development.json`. Preserve `DeleteOnStartup(false)`, the existing storage provider and outbox chain. | ✅ | 2026-12-13 | Core module composition in build.log and settings checks |

### Implementation Phase 6

- GOAL-006: Display selected database and instance measurements through one routed dashboard view.
- Depends on GOAL-002 and GOAL-004. The view must work on a dashboard host without a local EF registration.
- Completion requires TEST-013 through TEST-015. A single database selection reads at most two history streams and issues zero monitoring commands.

| Task | Description | Completed | Date | Verification | Verification |
|------|-------------|-----------|------|--------------|--------------|
| TASK-029 | Add `src/Presentation.Web/Metrics/DatabaseMetricsDashboardQueryService.cs` and register it in `src/Presentation.Web/Dashboard/ServiceCollectionExtensions.cs` alongside `MetricsDashboardQueryService`. Implement `ReadCatalogAsync` and `ReadSelectionAsync` using phase 2 reads. Validate payload version, IDs, provider, parent and scope. Group retained resources, order by label then ID, prefer an active database for the initial selection and preserve valid inactive deep links. Never substitute another target for a supplied invalid ID. | ✅ | 2026-12-13 | DatabaseMetricsDashboardTests discovery and paging |
| TASK-030 | After TASK-029, implement `BuildSeries` in `src/Presentation.Web/Metrics/DatabaseMetricsDashboardQueryService.cs`. Keep one point per attempted field and UTC sample time. Render explicit nulls at failures, baseline resets and discontinuities. Show current checkpoint values separately. Align chart ranges across both scopes without interpolating missed samples. Report stale cache, partial coverage and missing capabilities. | ✅ | 2026-12-13 | BuildSeries_SparseAttempts_PreservesRealPointsAndGaps |
| TASK-031 | After TASK-029, extend `Views` and `Map` in `src/Presentation.Web/Metrics/Dashboard/DashboardEndpoints.cs` near lines 33 and 54 with `database`, a paged `database/resources` GET and a `database/collect` POST under the configured Metrics path. Validate `resourceId`, call `IsActionRequest` on POST and resolve eligible targets server-side. Return 202 with queued and rejected counts, 400 for malformed IDs, 403 for failed action checks, 404 for unknown targets, 409 for paused or inactive targets and 503 for store failure. | ✅ | 2026-12-13 | Custom route, authorization and exact POST cases |
| TASK-032 | After TASK-030 and TASK-031, add the Database label, grouped resource selector and **Tools → Collect snapshot** in `src/Presentation.Web/Metrics/Dashboard/Pages/Index.cshtml`. Keep navigation, selectors and controls outside the refreshed fragment. Include `resourceId` with pinned node and run parameters in navigation and refresh URLs. Use `DashboardPath.Combine`, existing action headers and the shared refresher. Disable submission while pending or ineligible. A queued receipt must never imply a completed sample. | ✅ | 2026-12-13 | Keyboard selection, manual request and mobile layout in browser verification |
| TASK-033 | After TASK-030, extend `DashboardMetricsViewModel.cs` and `Content.cshtml` in `src/Presentation.Web/Metrics/Dashboard/Pages/`. In `CreateModelAsync` branch early for Database, retaining controls and coverage without loading unrelated app histories. Render a new `Database.cshtml` partial in the same directory with separately labeled scopes, provider, current values, units, observed times and concise reasons for missing values. Provide explicit empty and inactive states. | ✅ | 2026-12-13 | Database fragment and paused store cases in presentation.trx |
| TASK-034 | After TASK-032 and TASK-033, extend the existing chart lifecycle in `src/Presentation.Web/Metrics/Dashboard/Pages/Index.cshtml`. Read typed data from the refreshed fragment, reuse dashboard theme and stable chart hosts, set `connectgaps: false` and pair throughput and latency on aligned axes with separate units. Handle selection changes, cancellation, stale responses, resize, hidden tabs and disposal through the existing single refresh cycle. | ✅ | 2026-12-13 | Chart lifecycle tests and browser automatic refresh |
| TASK-035 | After TASK-034, add `tests/Presentation.UnitTests/Web/Metrics/DatabaseMetricsDashboardTests.cs` and extend `tests/Presentation.UnitTests/Web/Dashboard/metrics-charts.test.cjs`. Exercise `Map`, `ReadSelectionAsync`, `BuildSeries`, selector persistence, action admission and chart lifecycle against TEST-013 through TEST-015. | ✅ | 2026-12-13 | Dashboard tests in presentation.trx and js.log |

### Implementation Phase 7

- GOAL-007: Prove ownership, durability and bounded collection costs, and document operation and limitations.
- Depends on GOAL-005 and GOAL-006.
- Completion requires TEST-001 through TEST-018 with artifacts from the same implementation revision. Record blockers and skipped cases as unverified. Keep affected tasks open until their criteria pass.

| Task | Description | Completed | Date | Verification | Verification |
|------|-------------|-----------|------|--------------|--------------|
| TASK-036 | Add `tests/Infrastructure.IntegrationTests/EntityFramework/Database/Metrics/DatabaseMetricsOwnershipTests.cs`. Run `CollectAsync`, `ReadAsync`, `RequestCollectionAsync`, `ClearAsync` and `SweepAsync` on isolated stores per TEST-016. Include two independent service providers, asymmetric registrations, forced takeover and delayed stale publication. | ✅ | 2026-12-13 | Shared and local ownership fixtures in integration.trx |
| TASK-037 | Add `tests/Infrastructure.IntegrationTests/EntityFramework/Database/Metrics/DatabaseMetricsCostTests.cs`. Instrument `ReadAsync` and the monitoring connection factory per TEST-017. Record command counts, timings, SQL shapes, lock waits and supported groups by engine and dataset in `artifacts/database-metrics/verification/cost.json`. Keep all data synthetic. | ✅ | 2026-12-13 | Empty and million-row plans, timings and contention in cost.json |
| TASK-038 | Update `docs/features-metrics.md` and `docs/features-presentation-dashboard.md` with the fictional registration example, independent configuration, provider matrix, monitoring permissions, resource selector, **Collect snapshot**, scope labels, control effects, retention and troubleshooting. Link the Database section from `docs/INDEX.md` and clarify the distinct SQLite feature estimates in `docs/features-storage-usage.md`. | ✅ | 2026-12-13 | Metrics, Dashboard and Storage Usage guides with local link checks |
| TASK-039 | Update `docs/specs/spec-common-metrics-storage.md` with the `database_metrics` payload, exact-target query and marker rules. Update `docs/specs/spec-application-metrics-api.md` with the gauge catalog, scope, units, timing and gaps. Describe dashboard actions as dashboard routes. Document local coordination limits, failover cadence and the separation between monitoring and metrics storage. | ✅ | 2026-12-13 | Storage contract and public instrument specifications with local link checks |
| TASK-040 | After TASK-036 through TASK-039, run the section 6 commands in order, verify TEST-018 and save results in `artifacts/database-metrics/verification/summary.md`. Update `plan/pln-feature-database-metrics-1.md` with per-task evidence and dates. Set both the plan status and badge to Completed only when all phase criteria pass. | ✅ | 2026-12-13 | Section 6 results and verification/summary.md |

## 3. Alternatives

- **ALT-001**: Per-context polling multiplies work for modules sharing a database and counts the same instance CPU several times.
- **ALT-002**: Nesting instance monitoring inside database monitoring prevents independent instance-only registrations.
- **ALT-003**: Monitoring during page refresh makes database load depend on the number of open browsers and misses intervals when nobody watches.
- **ALT-004**: A separate metrics schema or scheduler duplicates ownership, retention and pause logic. The existing provider contract already supports exact resource and stream seeks.
- **ALT-005**: Estimating unavailable CPU from elapsed query time or inferring disk traffic from cache misses would mislead operators diagnosing pressure.

## 4. Dependencies

- **DEP-001**: Use `global.json`, `Directory.Build.props` and `Directory.Packages.props` for the repository SDK, .NET target and existing EF Core, SqlClient, Npgsql and Microsoft.Data.Sqlite packages. Add no production package.
- **DEP-002**: Use the existing Metrics control, storage and lease services. Shared ownership spans the nodes coordinated by one store. Exercise remote ownership with SQL Server and PostgreSQL. Preserve the advertised provider capabilities for SQLite, native LiteDB and memory.
- **DEP-003**: Use the existing RazorSlices dashboard, Plotly assets, shared refresher, xUnit, Shouldly, NSubstitute and Node test runner. Real server integration tests need Docker and the repository Testcontainers fixtures. SQLite tests use isolated temporary files.
- **DEP-004**: The monitoring account needs connection access and whatever inspection privileges its engine grants for each counter. Test limited permissions. A privileged account is never a prerequisite for host startup.

## 5. Files

All filenames in a row are relative to its directory. Task rows give the owning symbols and changes.

- **FILE-001**: Add `DatabaseMetricsModels.cs` and `DatabaseMetricCatalog.cs` in `src/Common.Utilities/Metrics/Database/`.
- **FILE-002**: Update `IMetricsStorageQueryService.cs`, `MetricsStorageQueryService.cs`, `MetricsStorageCoordinationModels.cs`, `MetricsStorageProtocol.cs` and `MetricsResourceCoordinator.cs` in `src/Common.Utilities/Metrics/Storage/`.
- **FILE-003**: In `src/Infrastructure.EntityFramework/Database/Metrics/` add `DatabaseMetricsOptions.cs`, `DatabaseMetricsOptionsBuilder.cs`, `DatabaseMetricsIdentity.cs`, `DatabaseMetricsRegistry.cs`, `DatabaseMetricsRegistration.cs`, `IDatabaseMetricsReader.cs`, `DatabaseMetricsReadScope.cs` and `DatabaseMetricsCalculator.cs`.
- **FILE-004**: In `src/Infrastructure.EntityFramework/Database/Metrics/` add `DatabaseMetricsSnapshotService.cs`, `DatabaseMetricsCollectionCoordinator.cs`, `DatabaseMetricsCollectionService.cs` and `DatabaseMetricsPublisher.cs`.
- **FILE-005**: Update `DbContextBuilderContextExtensions.cs` in `src/Infrastructure.EntityFramework.SqlServer/`, `src/Infrastructure.EntityFramework.Postgres/` and `src/Infrastructure.EntityFramework.Sqlite/`. Add the respective `SqlServerDatabaseMetricsReader.cs`, `PostgresDatabaseMetricsReader.cs` and `SqliteDatabaseMetricsReader.cs` in each project's `Database/Metrics/`.
- **FILE-006**: Update `src/Presentation.Web/Dashboard/ServiceCollectionExtensions.cs`. In `src/Presentation.Web/Metrics/` update `MetricsSnapshotService.cs` and `Dashboard/DashboardEndpoints.cs`. Add `DatabaseMetricsDashboardQueryService.cs`.
- **FILE-007**: In `src/Presentation.Web/Metrics/Dashboard/Pages/` update `Index.cshtml`, `Content.cshtml` and `DashboardMetricsViewModel.cs`. Add `Database.cshtml`.
- **FILE-008**: Update `Modules/Core/CoreModule.cs`, `appsettings.json` and `appsettings.Development.json` in `examples/WeatherFiesta/WeatherFiesta.Presentation.Web.Server/`.
- **FILE-009**: In `tests/Common.UnitTests/Utilities/Metrics/Storage/` update `MetricsResourceCoordinatorTests.cs` and add `DatabaseMetricsQueryTests.cs`. In `tests/Infrastructure.UnitTests/EntityFramework/Database/Metrics/` add the contract, calculator, collection and registration files from TASK-006, TASK-012, TASK-024 and TASK-027.
- **FILE-010**: Add `DatabaseMetricsReaderTests.cs`, `DatabaseMetricsOwnershipTests.cs` and `DatabaseMetricsCostTests.cs` in `tests/Infrastructure.IntegrationTests/EntityFramework/Database/Metrics/`.
- **FILE-011**: In `tests/Presentation.UnitTests/Web/` add `Metrics/DatabaseMetricsPublisherTests.cs` and `Metrics/DatabaseMetricsDashboardTests.cs`. Update `Dashboard/metrics-charts.test.cjs`.
- **FILE-012**: In `docs/` update `INDEX.md`, `features-metrics.md`, `features-presentation-dashboard.md`, `features-storage-usage.md`, `specs/spec-common-metrics-storage.md` and `specs/spec-application-metrics-api.md`.

## 6. Testing

- **TEST-001**: Verify defaults, code-only and section-only settings, explicit fluent precedence, invalid intervals, timeout, labels and alias validation. Snapshot the catalog names and units. Assert every instrument matches `^bdk_database_[a-z0-9_]+$` and contains no per-resource identifier.
- **TEST-002**: Register two schemas in one database, another database on that instance and an independent endpoint. Expect three databases and two instances. Repeat with aliases, different credentials, disabled-first and conflicting settings. Verify one warning per conflict, no warning for matching settings and no secret in logs, keys or descriptors. Test same SQLite path with different hosts and logical nodes.
- **TEST-003**: With three databases and two instances, discover all five using paged checkpoints. Select one database with its parent and assert only two exact history seeks, no unrelated observations and no JSON filtering. Exercise malformed cursors, omitted and empty filters, different cache keys, limited page budgets, storage pause, expiry and clear.
- **TEST-004**: Request one shared resource twice before publication. Verify one pending marker and a callback for only that owner. Reject wrong features, stale generations, expired leases and late acknowledgements. Verify failure of one target leaves the other eligible and that existing feature-wide request tests pass.
- **TEST-005**: Feed two observations 20 seconds apart with deltas of 40,000 CPU ms, 2,000 bytes, 10 operations and 50 ms I/O time. Expect 2 cores, 100 bytes/s, 0.5 operations/s and 5 ms mean latency. Verify weighted file totals, zero operations, nulls, overflow, disabled timing, decreasing counters, changed participant sets and reset markers.
- **TEST-006**: On disposable SQL Server 2022 compare allocations and I/O inputs with independent metadata reads. Verify instance-only CPU and partial coverage when DMV permissions are denied. Induce metadata contention and check short wait, restored session settings and later recovery.
- **TEST-007**: Run PostgreSQL 16 and 18 containers for the two I/O shapes. Verify a PostgreSQL 17 row fixture, absent-view fallback, per-database isolation, cluster-wide relation I/O, timing off and on in isolated fixtures, null operations and size cadence. Check that the reader never changes engine statistics settings.
- **TEST-008**: On temporary SQLite files compare page formulas with independent pragmas before and after freeing pages. Exercise a busy writer, missing file, in-memory target, instance-only opt-in and recovery. Verify no file creation, forced checkpoint, invented I/O or overlapping read after a deadline.
- **TEST-009**: Advance a fake clock from first admission to 30 seconds and 5 minutes. With no failures or requests, expect one initial baseline, ten subsequent rate reads and two size reads on a capable database. Trigger a manual sample between ticks and require one extra size read with no duplicate scheduled work or fabricated size timestamp.
- **TEST-010**: Disable at startup, enable, suspend locally, pause through existing dashboard control propagation, resume and clear during a blocked read. Verify zero new native opens while disabled, async suspension drain, fresh baselines after interruption, rejected delayed publications and preserved history except after clear.
- **TEST-011**: Observe a live owner, non-owner and former owner through a Meter listener. Assert one external series per available instrument and resource, no node/run attribution, no App copy, no callback I/O and no samples after disposal. Verify loss, expiry and retention limits in the existing capture queue.
- **TEST-012**: Compose all three builders without arguments, with sections and with actions. Check database-only, instance-only, both and neither, repeated calls, late opt-in and existing health, SQL Server factory, creator and outbox chaining. Assert one worker and source per eligible host, unchanged store selection and no monitoring dependency on `IMetricsDbContext`.
- **TEST-013**: Request the Database route and fragment under a custom dashboard base. Validate empty, waiting, active, inactive, paused, partial, denied, stale and expired selections, remote-only registration, identical labels, two databases with one instance, SQLite grouping and node/run navigation. Confirm zero monitor calls for GETs.
- **TEST-014**: POST with missing action header, invalid ID, unknown target, inactive target, disabled collection, paused storage and a failed store. Verify phase 6 responses. With a valid selection verify 202, the exact marker set and zero synchronous measurements. Advance worker, flush and refresh. Check new values appear only after publication.
- **TEST-015**: Simulate manual and automatic refresh, changed selection during a pending response, tab navigation, hidden documents, failed fetch and theme change. Verify one refresh owner, matching UTC ranges, separate units, null gaps, sparse size points, stable chart hosts and preserved selections.
- **TEST-016**: With shared SQL Server and PostgreSQL Metrics stores run two hosts against one resource. Verify exactly one active reader, remote request delivery, takeover with a new rate baseline, unchanged shared history after restart, stale-fence rejection and removal of inactive entries after retention. Repeat capture, targeted selection, clear and expiry with EF SQLite, native LiteDB and memory within their supported scopes. Test both a shared physical target and separate monitored and storage databases.
- **TEST-017**: Compare empty and 1,000,000-row fixtures using the same schema and due groups. Seed outside timing. For each engine capture one warm-up, three rate-only and three full attempts where supported. Require unchanged monitoring command counts for a fixed capability set, zero application table or index reads by monitoring statements, no overlapping native attempts and no unbounded lock retries. Inspect query text and plans where supported. Record PostgreSQL file counts and duration separately. Report genuine timeouts and gaps. Do not rerun unrelated long storage latency profiles.
- **TEST-018**: Run the commands below from the repository root in order. Verify nonempty test discovery, no unexpected skips or failures, no new warnings, valid guide links, documented public APIs and clean changed-file whitespace. Check a browser against a disposable configured host for responsive layout, keyboard access, refresh, request publication and retained history after restart. Keep screenshots and evidence outside `docs/` unless using a fictional fixture.

```sh
dotnet build
dotnet test tests/Common.UnitTests/Common.UnitTests.csproj --no-build --filter "FullyQualifiedName~Metrics"
dotnet test tests/Infrastructure.UnitTests/Infrastructure.UnitTests.csproj --no-build --filter "FullyQualifiedName~DatabaseMetrics"
dotnet test tests/Presentation.UnitTests/Presentation.UnitTests.csproj --no-build --filter "FullyQualifiedName~Metrics"
dotnet test tests/Infrastructure.IntegrationTests/Infrastructure.IntegrationTests.csproj --no-build --filter "FullyQualifiedName~DatabaseMetrics|FullyQualifiedName~MetricsStorageContractTests|FullyQualifiedName~MetricsRegistrationTests"
node --test tests/Presentation.UnitTests/Web/Dashboard/metrics-charts.test.cjs
git diff --check
```

## 7. Risks & Assumptions

- **RISK-001**: Different aliases, cluster listeners, paths and container hostnames can split one resource or join different resources. Use matching explicit identities across affected registrations and verify the resulting catalog before interpreting charts.
- **RISK-002**: PostgreSQL size reads scale with filesystem entries. A busy engine can exceed the remaining budget. Prioritize rate reads, keep earlier successful groups and display stale sizes with their observation times.
- **RISK-003**: SQLite executes [ADO.NET async calls synchronously](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/async) and can [retry busy commands](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/database-errors). A deadline bounds admission and result acceptance. A native call can unwind later. Keep the concurrency slot until disposal.
- **RISK-004**: Collecting and persisting into the same database contributes I/O to its engine counters. Describe that scope in the guide. Never subtract estimated monitoring traffic.
- **RISK-005**: An expired lease can allow takeover while a former owner unwinds. Fencing prevents delayed writes. A partitioned dashboard may have stale eligibility, so the server validates each marker again at publication.
- **ASSUMPTION-001**: The two `With` method names, independent switches, 30-second rate cadence, 5-minute size cadence and 3-second total deadline are agreed. The remaining option names, instrument suffixes, label rules, route names and development-only example configuration are implementation choices in this plan.
- **ASSUMPTION-002**: The first release uses SQL Server process core equivalents. It omits a CPU percentage without a verified capacity denominator. PostgreSQL core statistics and SQLite remain useful with partial capability.
- **ASSUMPTION-003**: Each Metrics store belongs to one application. Cross-node settings follow its active collector. Configuration changes take effect on host registration. Runtime Metrics controls remain independent of configuration files.

## 8. Related Specifications / Further Reading

- [Metrics guide](../docs/features-metrics.md), [Metrics API](../docs/specs/spec-application-metrics-api.md) and [Metrics storage contract](../docs/specs/spec-common-metrics-storage.md)
- [Durable metrics storage](../docs/adr/0049-durable-metrics-storage.md) and [Node-specific metrics](../docs/adr/0050-node-specific-metrics.md)
- [Storage usage snapshots](../docs/features-storage-usage.md) and [Dashboard conventions](../docs/features-presentation-dashboard.md)
- [Clean architecture](../docs/adr/0001-clean-onion-architecture.md) and [Modular monoliths](../docs/adr/0003-modular-monolith-architecture.md)
- [SQL Server file counters and permission requirements](https://learn.microsoft.com/en-us/sql/relational-databases/system-dynamic-management-objects/sys-dm-io-virtual-file-stats-transact-sql), [PostgreSQL statistics](https://www.postgresql.org/docs/current/monitoring-stats.html) and [SQLite pragma reference](https://www.sqlite.org/pragma.html)
