<img class="bdk-doc-icon" src="assets/features/metrics.svg" width="32" height="32" alt="" align="right">

# Metrics

> Record devkit and application measurements through the standard .NET metrics runtime.

[TOC]

## Overview

Metrics provides one optional `IMetricsService` for counters, current values, histograms, gauges, and timed operations. The implementation writes instruments to the `bdk` .NET `Meter`, so the host can collect them with `System.Diagnostics.Metrics` listeners or OpenTelemetry.

Metrics stores aggregates and graph history in indexed memory by default. EF Core retains each process run separately, so totals and graphs survive restarts and remain available to other nodes that share the database.

The web integration tracks ASP.NET Core requests and exposes selected durable snapshots through JSON and the dashboard. They are not an OTLP or Prometheus endpoint.

## Challenges

Application features often need the same operational measurements but use different naming, timing, and failure-handling code. Direct use of `Meter` also makes each caller responsible for reusing instruments safely.

Instrumentation must not interrupt the operation that it measures. A missing listener, a failed meter factory, or a conflicting instrument definition must not fail a message handler or storage request.

Developers also need a small local view of current measurements without configuring an external collector for every development host.

## Solution

`AddMetrics(...)` registers a singleton `IMetricsService`. `MetricsService` owns or obtains the `bdk` meter, normalizes series names, reuses instruments across callers, and isolates non-fatal recording errors.

Higher-level devkit features resolve the service optionally. When metrics is not registered, those features keep working without measurements.

For web hosts, `UseRequestMetrics()` records request totals, active requests, status groups, latency, and route-level values. `AddMetricsEndpoints(...)` adds JSON snapshots for devkit, .NET runtime, and ASP.NET Core measurements.

## Key Features

- Standard .NET `Meter`, counter, up/down counter, histogram, and observable gauge instruments
- Shared meter name `bdk`
- Convenience methods for totals, failures, current values, durations, and tracked scopes
- Direct instrument methods with `MetricTag` dimensions
- Optional built-in metrics for requester, notifier, messaging, queueing, jobs, orchestrations, repositories, storage, and composition
- ASP.NET Core request and route measurements
- [Database and instance measurements](#database-metrics) from EF Core registrations
- JSON discovery and snapshot endpoints
- Dashboard projection when the devkit dashboard is enabled
- No-op behavior after disposal or when the meter is unavailable
- Optional EF Core persistence for accumulated measurements, usage snapshots, and original-resolution history
- Background flushing, indexed retention cleanup, and generation-based app-wide clear

## Architecture

The metrics feature has three layers:

1. `Metrics` defines the meter name and the series naming rules.
2. `IMetricsService` and `MetricsService` create and record instruments.
3. The Presentation.Web integration listens to measurements, tracks HTTP requests, and maps snapshot endpoints.

`AddMetrics(...)` always registers the shared service, runtime controls, and available web snapshot services. `MetricsOptions.Enabled` selects the initial collection state, so collection can be enabled later without rebuilding the host.

`AddMetricsEndpoints(...)` registers `MetricsEndpoints`. The normal `MapEndpoints()` call maps those endpoints. `UseRequestMetrics()` adds `RequestMetricsMiddleware` to collect ASP.NET Core measurements.

The snapshot services keep current aggregates and recent graph points in memory. `AddMetrics(...)` configures storage beneath those owners through `WithStorage(...)` and provider extensions. The indexed memory provider is the default. EF Core supports multiple concurrent runs in one application database. External telemetry export remains independent.

`IMetricsStorageQueryService` reads retained node/run contributions and shared resources through bounded provider queries and a short cache. Dashboard and JSON views use this query path, including views of the serving node. They do not overlay unflushed local aggregates.

## Use Cases

Use Metrics when you need to:

- compare success, failure, concurrency, and latency across devkit features;
- add a small set of application-specific measurements;
- inspect selected nodes' runtime and request measurements through JSON or the dashboard;
- export the `bdk` meter through an existing OpenTelemetry pipeline.

Use raw `System.Diagnostics.Metrics` APIs when the application needs instrument types or callbacks that `IMetricsService` does not expose. Use an external metrics backend for alerts, historical rollups, and retention beyond the configured DevKit store.

Do not put entity IDs, message IDs, file names, email addresses, or other unbounded values in metric names or tags. Each distinct value can create another time series in the collector.

## Basic Usage

The following web host records one application operation and exposes node-aware snapshot endpoints:

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddMetricsEndpoints(options => options
	.RequireAuthorization(false)); // Local development only.

var app = builder.Build();

app.UseRequestMetrics();

app.MapGet("/inventory/refresh", (IMetricsService metrics) =>
{
	using var operation = metrics.Track("jobs", "inventory_refresh");
	return Results.Ok(new { refreshed = true });
});

app.MapEndpoints();
app.Run();
```

Call the application endpoint, then read the devkit snapshot:

```powershell
Invoke-RestMethod http://localhost:5000/inventory/refresh
Invoke-RestMethod http://localhost:5000/_bdk/api/metrics/bdk
```

The first response contains `refreshed = true`. After the background flush, the second response contains `selection`, `snapshot`, and `coverage`. The snapshot has a `jobs` feature with the normalized `bdk_jobs_inventory_refresh` series.

Keep metrics endpoints authorized outside a local development environment. `MetricsEndpointsOptions` requires authorization by default.

## Registration

Register only the shared service when the host exports measurements through another pipeline:

```csharp
builder.Services.AddMetrics(options => options.Enabled());
```

Register the service and the default web endpoints together:

```csharp
builder.Services.AddMetrics(options => options
	.Enabled()
	.AddEndpoints());
```

The second form uses the default endpoint options. Call `AddMetricsEndpoints(...)` separately when you need to configure the endpoint group, authorization, or individual snapshots.

Set `.Enabled(false)` to start with collection paused. The shared service and configured endpoints remain registered so runtime controls can enable collection later. Omit DevKit metrics registration when the host does not need the feature.

## Recording measurements

All DevKit instrument names use `bdk_<feature>_<measurement>` in lower case with underscores as separators. The feature part uses the toolkit feature name:

| Feature | Instrument prefix | Example |
| --- | --- | --- |
| [BlobStorage](features-storage-blobs.md) | `bdk_blobstorage_` | `bdk_blobstorage_bytes_per_second` |
| [DocumentStorage](features-storage-documents.md) | `bdk_documentstorage_` | `bdk_documentstorage_bytes_per_second` |
| [FileStorage](features-storage-files.md) | `bdk_filestorage_` | `bdk_filestorage_bytes_per_second` |
| [StoragePermalinks](features-storage-permalinks.md) | `bdk_storagepermalinks_` | `bdk_storagepermalinks_downloads` |

`Metrics.NormalizeName(...)` applies the prefix and replaces name separators with underscores. `Metrics.Series(...)` also normalizes its family and parts. The shared recording APIs normalize names before instrument lookup, so an already prefixed name keeps one prefix and equivalent names reuse the same instrument. Direct instrument owners use canonical names too.

Both calls below return `bdk_documentstorage_bytes_per_second`:

```csharp
Metrics.NormalizeName("DocumentStorage.Bytes_Per_Second");
Metrics.Series("documentstorage", "bytes_per_second");
```

Normalization changes casing and separators. Callers supply the feature name.

Instrument names follow this rule independently of meter identities and dimension keys. Existing queries and dashboards that use the previous instrument names must use the renamed series; the toolkit emits the canonical names only.

`Track(...)` combines a total counter, a current-value up/down counter, and a duration histogram:

```csharp
public sealed class InventoryImportService(IMetricsService metrics)
{
	public async Task ImportAsync(CancellationToken cancellationToken)
	{
		using var operation = metrics.Track("inventory_import", "warehouse_a");

		try
		{
			await ImportCoreAsync(cancellationToken);
		}
		catch
		{
			metrics.IncrementFailure("inventory_import", "warehouse_a");
			throw;
		}
	}
}
```

The convenience methods use these suffixes:

- `Increment(...)` records the base series.
- `IncrementFailure(...)` adds `_failure`.
- `ChangeCurrent(...)` adds `_current`.
- `RecordDuration(...)` adds `_duration` and records milliseconds.

Use the direct methods when a stable instrument name needs bounded dimensions:

```csharp
MetricTag[] tags =
[
	new("operation", "import"),
	new("outcome", "success")
];

metrics.AddCounter("bdk_inventory_import_outcomes", tags: tags);
metrics.RecordHistogram("bdk_inventory_import_items", 25, "{item}", tags);
metrics.SetGauge("bdk_inventory_pending_items", 4);
```

The direct API also provides `AddUpDownCounter(...)`, `StartTimestamp()`, and `RecordHistogramDuration(...)`.

## Built-in feature metrics

Several devkit packages provide metrics behaviors. Register `IMetricsService`, then add the behavior through the owning feature builder:

```csharp
builder.Services.AddMetrics(options => options.Enabled());

builder.Services.AddMessaging(builder.Configuration)
	.WithBehavior<MetricsMessagePublisherBehavior>()
	.WithBehavior<MetricsMessageHandlerBehavior>();

builder.Services.AddQueueing(builder.Configuration)
	.WithBehavior<MetricsQueueEnqueuerBehavior>()
	.WithBehavior<MetricsQueueHandlerBehavior>();
```

The exact behavior registration belongs to each feature. See [Messaging](./features-messaging.md), [Queueing](./features-queueing.md), [Jobs](./features-jobs.md), [Orchestrations](./features-orchestrations.md), and [Domain Repositories](./features-domain-repositories.md).

## Integration metrics

Register DevKit Metrics with `AddMetrics(options => options.Enabled())`. Call `WithMetrics()` on each certificate, access token, or HTTP client builder that needs measurements. Secrets uses the registered `IMetricsService` directly. Collection works independently of the [Integrations dashboard](features-presentation-dashboard.md#integrations) and never loads credentials or runs a connection test.

The `bdk` meter uses the instrument names produced by `Metrics.NormalizeName`. Counters accumulate events, gauges report current counts, and duration histograms use milliseconds (`ms`). The metrics service supplies [node and run identity](#node-identity-and-ownership). Feature tags exclude registration names, keys, credential identifiers, origins, payloads, and exception text.

On the **Diagnostics** tab, activity charts show operations per second. The duration chart compares mean certificate load, token acquisition, and HTTP request times in milliseconds. Each point covers one completed second on this host.

### Certificates

If ten callers share one successful [certificate](common-utilities-certificates.md) load, the host records one load, one duration sample, and ten acquisitions. The lease count returns to zero when all ten callers dispose their leases.

| Instrument | Type | Measurement |
| --- | --- | --- |
| `bdk_certificates_registered` | Gauge | Registered names, including unused on-demand registrations. |
| `bdk_certificates_missing` | Gauge | Names whose latest source check found no certificate. |
| `bdk_certificates_failed` | Gauge | Names whose latest load or validation failed, excluding missing certificates. |
| `bdk_certificates_expiring` | Gauge | Certificates in the warning window, excluding the critical window. By default, more than 7 and at most 30 days remain. |
| `bdk_certificates_critical` | Gauge | Unexpired certificates in the critical window, 7 days or less by default. |
| `bdk_certificates_expired` | Gauge | Certificates at or past their UTC expiration. |
| `bdk_certificates_loads` | Counter | Completed source attempts by operation, source, and outcome. |
| `bdk_certificates_load_duration` | Histogram | Milliseconds per attempt, including validation, failures, and timeouts. |
| `bdk_certificates_rotations` | Counter | Replacements that activate a different certificate. An unchanged poll adds nothing. |
| `bdk_certificates_reload_recoveries` | Counter | First successful check after one or more failed reloads. |
| `bdk_certificates_acquisitions` | Counter | Caller requests by outcome, including cache hits. |
| `bdk_certificates_leases_current` | Up/down counter | Outstanding leases, including leases on retired certificates. |

Each certificate contributes to at most one expiry gauge. A failed reload can leave a usable certificate in the warning window. The failure gauge returns to zero when the last affected registration recovers.

### Access tokens

Several callers can share one [token renewal](common-utilities-access-tokens.md). A cache hit or a cancelled wait counts as a caller request without adding a source attempt.

| Instrument | Type | Measurement |
| --- | --- | --- |
| `bdk_access_tokens_requests` | Counter | Caller requests by outcome. |
| `bdk_access_tokens_acquisitions` | Counter | Completed source attempts for initial acquisition or renewal. |
| `bdk_access_tokens_acquisition_duration` | Histogram | Milliseconds per source attempt, including failures and timeouts. |
| `bdk_access_tokens_invalidations` | Counter | Cache invalidations, including those triggered by certificate rotation. |
| `bdk_access_tokens_rejections` | Counter | Explicit invalid-token rejections, distinguishing remote and simulated responses. |
| `bdk_access_tokens_retries` | Counter | Renewal retries and authenticated HTTP replays. |
| `bdk_access_tokens_recoveries` | Counter | First successful acquisition or renewal after a failure. |

### Outbound HTTP

[HTTP clients](common-utilities-http-clients.md) record each logical request once. A credential failure before dispatch can produce a failed request with zero attempts. Two simulated `503` responses followed by a real `200` produce one success, three attempts, two retries, one recovery, and zero partner failures.

| Instrument | Type | Measurement |
| --- | --- | --- |
| `bdk_httpclients_requests`, `bdk_httpclients_failures` | Counters | Completed requests and those with a final non-success outcome. |
| `bdk_httpclients_request_duration` | Histogram | Milliseconds per request, including authentication, retries, and delays. |
| `bdk_httpclients_attempts`, `bdk_httpclients_simulations` | Counters | Individual attempts and those affected by a simulation. |
| `bdk_httpclients_attempt_duration` | Histogram | Milliseconds per attempt. |
| `bdk_httpclients_partner_failures` | Counter | Failed attempts sent to the partner, excluding cancellations and synthetic failures. |
| `bdk_httpclients_timeouts`, `bdk_httpclients_network_errors`, `bdk_httpclients_throttled` | Counters | Attempt timeouts, network errors, and HTTP `429` responses. |
| `bdk_httpclients_retries`, `bdk_httpclients_authentication_replays` | Counters | Transient retries and replays after authentication, counted separately. |
| `bdk_httpclients_retry_delay` | Histogram | Total milliseconds of retry delay per retried request. |
| `bdk_httpclients_recoveries` | Counter | Successful requests that needed more than one attempt. |
| `bdk_httpclients_circuit_transitions` | Counter | Circuit breaker transitions by state. |
| `bdk_httpclients_checks` | Counter | External API checks by outcome, including blocked checks. These do not increment application traffic. |

The **HTTP Clients** tab shows the success percentage and the mean and 95th percentile durations in milliseconds. By default, the traffic window spans 15 minutes. The separate history retains the latest 50 outcomes per client. Without samples, rates and durations are unavailable.

### Secrets

The [Secrets](common-secrets.md) counter `bdk_secrets_operations` groups events by `provider`, `operation`, and `outcome`. Filter by operation before adding counts. Lookups, cache actions, writes, seeding, and encryption count operations. Retention also reports affected names and versions under `retention_names` and `retention_versions`. The [Secrets readiness check](features-presentation-dashboard.md#secrets) reports provider availability separately from key lookup failures.

The `bdk_secrets_duration` histogram records milliseconds for provider reads (`read`), retention sweeps (`retention`), application strings (`encrypt-string`, `decrypt-string`), and certificate key operations (`wrap`, `unwrap`, `rewrap`) with the same tags. A cache hit contributes no provider read time. Concurrent callers sharing one read or one unwrap contribute one duration sample. A string operation can also trigger a wrap or unwrap, so inspect the durations separately. The tags exclude purposes, key IDs, fingerprints, and payloads. The operation counter also reports `migrate-certificate` for a migration request and `migrate` for individual replacement attempts.

## Database metrics

Use **Metrics → Database** to compare database growth and I/O with the activity of the server that hosts it. A busy SQL Server process can serve multiple databases. The dashboard keeps that CPU series on the instance even when you select one database.

### Register a monitored database

Add the monitoring methods to the host's EF Core registration. Each method opts in one scope and defaults to enabled. Use either method alone, both together, or omit both to leave a context unmonitored.

```csharp
builder.Services.AddMetrics();
builder.Services.AddSqlServerDbContext<CatalogDbContext>(o => o
	.UseConnectionString(builder.Configuration.GetConnectionString("Catalog")))
	.WithHealthCheck()
	.WithDatabaseMetrics(builder.Configuration.GetSection("Catalog:DatabaseMetrics"),
		m => m.DisplayName("Product catalog"))
	.WithInstanceMetrics(builder.Configuration.GetSection("Catalog:InstanceMetrics"));
```

The same methods work on `AddPostgresDbContext<TContext>` and `AddSqliteDbContext<TContext>`. Use `WithDatabaseMetrics()` for the defaults or `WithInstanceMetrics(m => m.Enabled(false))` to disable just this instance registration in code. The monitor opens its own connections. The monitored context needs no Metrics tables or factory.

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
      "DisplayName": "Catalog server"
    }
  }
}
```

The example collects database measurements and leaves instance monitoring off. Each registration starts with defaults, binds its section, then applies explicit fluent settings. Calling `Enabled()` in the callback overrides `false` in configuration. Startup settings take effect when the host registers its services.

| Setting | Default | Effect |
|---|---|---|
| `CollectionInterval` | 30 seconds | Time between CPU and I/O reads on each resource |
| `SizeInterval` | 5 minutes | Separate database size cadence |
| `CollectionTimeout` | 3 seconds | One budget for the connection and all reads due on a resource |
| `CpuCapacityCores` | Online scheduler count | Optional SQL Server CPU limit in logical cores. Accepts positive fractional values. |
| `DisplayName` | Provider, scope and a short ID | Public label of up to 64 letters, digits, spaces, hyphens or underscores |
| `InstanceIdentity` | Engine endpoint or SQLite host | Stable alias shared by related registrations |
| `DatabaseIdentity` | Database or canonical SQLite file | Stable alias within the parent instance or host |

Two modules using different schemas in the same catalog share a single database collector. Two databases on one server can share a single instance collector. The first enabled registration for each resource on a node supplies its settings and connection. Conflicting settings produce a warning. A disabled registration cannot cancel another module's opt-in.

Use the same `InstanceIdentity("catalog-server")` on the database and instance builders when different connection aliases refer to one server. Set `DatabaseIdentity("catalog")` on database registrations when the catalog or file has multiple aliases. Use consistent values on all participating nodes. SQLite groups files by physical host independently of the configured Metrics node name. Keep credentials and paths out of public labels.

### Interpret measurements

| Provider | Database | Instance |
|---|---|---|
| SQL Server | File reads and writes in bytes/s and operations/s, mean latency by direction, data and log space | CPU utilization (%) and mean CPU cores used |
| PostgreSQL | Database file size across schemas, blocks read, buffer hits and interval block read/write time when timing is enabled | Relation I/O rates and mean latency where `pg_stat_io` and timing are available |
| SQLite | Allocated, free and occupied pages expressed in bytes for an existing file | No independent engine process |

**CPU utilization** shows how much of the SQL Server instance's available CPU the engine used across all databases. For example, 40 seconds of CPU time during 20 seconds of elapsed time means the engine used two cores on average. With four cores available, the chart shows 50%. The collector uses the actual time between readings, so a manual snapshot can use a shorter interval.

`WithInstanceMetrics()` automatically detects SQL Server CPU capacity, including in containers. Each sample reads the [online scheduler count for user queries](https://learn.microsoft.com/en-us/sql/relational-databases/system-dynamic-management-objects/sys-dm-os-schedulers-transact-sql) and process CPU time in the same query.

If a [container CPU quota](https://learn.microsoft.com/en-us/sql/linux/containers/configure?view=sql-server-ver17#cpu-limit-reporting-with-cgroup-v2) is lower than the scheduler count, automatic detection can understate utilization. Set `CpuCapacityCores` in the configuration section passed to `WithInstanceMetrics` or supply the quota in code. For example, this registration limits the calculation to 1.5 cores.

```csharp
builder.Services.AddSqlServerDbContext<CatalogDbContext>(o => o
	.UseConnectionString(builder.Configuration.GetConnectionString("Catalog")))
	.WithInstanceMetrics(m => m.CpuCapacityCores(1.5));
```

When both values are available, the collector uses the smaller of the configured limit and the online scheduler count. If SQL Server cannot report a count, the configured limit supplies the capacity. If neither is available, the dashboard shows **Unavailable** for utilization and still reports measured cores when it can read the process counters.

Update the limit on each collecting node when the quota changes. A change in effective capacity starts a new percentage baseline. Older samples without capacity leave gaps in the percentage chart.

PostgreSQL core statistics expose no engine CPU counter. SQLite runs inside the application process. Background readers never infer CPU from query duration or the application host's processor count.

Compare throughput with latency over the same period. Each rate uses the elapsed time between comparable observations. Mean latency divides the change in I/O time by the change in operation count. Idle periods can show zero throughput with no latency point. Operating system caches can serve engine reads.

- **SQL Server** uses [file statistics](https://learn.microsoft.com/en-us/sql/relational-databases/system-dynamic-management-objects/sys-dm-io-virtual-file-stats-transact-sql), [engine CPU](https://learn.microsoft.com/en-us/sql/relational-databases/system-dynamic-management-objects/sys-dm-os-sys-info-transact-sql) and database metadata. Check `VIEW SERVER PERFORMANCE STATE` on SQL Server 2022 and later or `VIEW SERVER STATE` on older versions when a DMV reports denied access. Data-file occupancy and usable log space come from separate engine counters.
- **PostgreSQL** exposes cluster I/O from [version 16](https://www.postgresql.org/docs/16/monitoring-stats.html#MONITORING-PG-STAT-IO-VIEW). Check [I/O timing](https://www.postgresql.org/docs/current/runtime-config-statistics.html#GUC-TRACK-IO-TIMING) when timing values are unavailable. [Database size](https://www.postgresql.org/docs/current/functions-admin.html#FUNCTIONS-ADMIN-DBSIZE) excludes cluster WAL. Size reads traverse file metadata, so increase `SizeInterval` for databases with many segments.
- **SQLite** uses [page counts](https://www.sqlite.org/pragma.html). Occupied bytes include partly filled pages. They exclude separate WAL files. A busy database can miss a sample. The reader opens the existing file read-only and never requests a checkpoint.

### Collect and refresh

1. Select **Metrics → Database** and choose a database or instance. Shared measurements appear once across node and run selections.
2. Choose **Tools → Collect snapshot** to queue the selected database and its enabled instance. An instance selection requests only that engine. The request includes database sizes even between scheduled size reads.
3. Refresh manually or wait for automatic refresh. Allow time for lease renewal, measurement, the Metrics flush and the query cache. Refresh itself reads retained observations.

The first rate read establishes a baseline. A restart, pause, counter reset or new lease starts another baseline and leaves a gap. Size values keep their original timestamps between reads. An unavailable value identifies a missing capability, permission or setting. On a transient error, a previous successful value can remain visible as stale. The collector never installs extensions or changes engine statistics settings.

The [runtime controls](#runtime-controls) apply to scheduled and manual work. Pausing storage also suspends shared collectors. Sampling and **Collect snapshot** work without Jobs or Broadcasting. To use the dashboard's application-wide pause and resume commands, add `WithBroadcastingControls()` inside `AddMetrics`. When the Metrics provider supports shared coordination, configure a [shared Broadcasting registry](features-broadcasting.md) and wait for node registration before issuing commands.

With a [durable store](#durable-storage), history survives restarts and inactive resources remain selectable until retention expires. Only an eligible collector can accept a new request. Shared nodes coordinate through provider leases. In-memory leases apply only to the current process.

The monitored database and the Metrics store can be different. When both use the same database, engine counters include writes from Metrics itself. See the [instrument catalog](specs/spec-application-metrics-api.md#database-gauges) for names and units.

## Durable storage

`AddMetrics`, `AddDashboard`, and storage usage registration ensure one storage core. In-memory retention remains the default. Configure storage and select its provider inside `AddMetrics`, using the same builder for all metrics settings.

### EF Core

The EF provider supports SQL Server, PostgreSQL, and SQLite through a host-owned context:

```csharp
services.AddDbContext<LedgerDbContext>(options =>
	options.UseSqlServer(configuration.GetConnectionString("Ledger")));

services.AddMetrics(o => o
	.Enabled()
	.WithStorage(configuration.GetSection("Metrics:Storage"),
		storage => storage.Retention(TimeSpan.FromDays(7)))
	.WithEntityFramework<LedgerDbContext>());

public sealed class LedgerDbContext(DbContextOptions<LedgerDbContext> options)
	: DbContext(options), IMetricsContext
{
	public DbSet<MetricsRecordEntity> MetricsRecords => this.Set<MetricsRecordEntity>();

	public DbSet<MetricsStateEntity> MetricsState => this.Set<MetricsStateEntity>();
}
```

All metrics mappings are annotations on the entities. The two sets discover `__Metrics_Records` and `__Metrics_State`; no metrics `OnModelCreating` call is required. Add the tables through the host's schema-creation or migration workflow. Keep both tables across restarts. The state table contains the global clear boundary, independent writer rows, and shared-resource leases.

Keep database planner statistics current after bulk imports. Metrics workers leave that database maintenance to the host.

SQLite persistence does not enable SQLite aggregate usage collection. Collection capabilities remain those of the source feature.

### Configuration and failure behavior

```json
{
  "Metrics": {
    "Storage": {
      "Enabled": true,
      "FlushInterval": "00:00:10",
      "Retention": "7.00:00:00",
      "SweepInterval": "00:05:00"
    }
  }
}
```

Configuration applies defaults, appsettings, then explicit fluent values. Settings freeze when persistence starts. See the [complete options and schema](specs/spec-common-metrics-storage.md#defaults-and-limits).

A background writer groups completed observations into bounded batches. History sources check acknowledged timestamps before projecting or encoding points, while keeping their retained chart data available for display. Flushing does not reduce one-second chart resolution or change usage collection cadence. Recording paths perform no metrics database I/O. Reads hide expired observations immediately, and a background worker removes expired or cleared rows in indexed batches. None of these workers depends on Jobs.

A new run starts its own counters. Durable queries combine the latest retained contribution from each selected run without importing old values into new recording accumulators. CPU, memory, uptime, active requests, and current work remain separate per run. Usage fields retain their original observation times and quality. A cumulative checkpoint can include contributions older than its own seven-day lifetime; retention expires observations rather than turning a cumulative counter into a rolling total.

A healthy-backend crash can lose the latest unflushed data. During longer outages, bounded buffering drops the oldest pending measurements to preserve recent ones. `MetricsStorageCoordinator.GetStatus()` exposes recovery state, charged ownership, loss, and safe failure reasons without database work. Live `bdk_metrics_storage_*` gauges expose cached queue and loss counters. The [Health tab](#metrics-health) also evaluates age and unresolved failures.

Each app owns its database. SQL Server and PostgreSQL support shared coordination and reads across nodes. SQLite retains its metrics persistence contract and its engine write limits. The in-memory provider coordinates records within one process.

## Node identity and ownership

Metrics and Profiling share `INodeIdentityProvider.GetCurrent()`. Its cached `NodeRun` contains a logical `NodeId`, a full GUID `RunId`, host/display names, PID, actual process-start UTC, and application version. Either feature works independently.

```csharp
services.AddNodeIdentity(configuration.GetSection("NodeIdentity"), node =>
    node.NodeId("ledger_worker_a"));
services.AddMetrics(metrics => metrics
    .WithStorage(configuration.GetSection("Metrics:Storage"))
    .WithEntityFramework<LedgerDbContext>()
    .WithBroadcastingControls());
```

Omit the override to use the normalized machine name. Normalization uses invariant lowercase ASCII letters and digits, collapsed underscores, and no leading or trailing underscore. Empty results and values longer than 128 characters are invalid. The descriptor freezes when first resolved. `RunId` changes on process restart; concurrent processes can intentionally share one `NodeId`. [Presentation Logging](features-presentation-logging.md#node-and-run-correlation) attaches this same identity as `NodeId` and `RunId` event properties for node/time correlation.

The Metrics dashboard defaults to the current logical node across retained runs. Select a Run for one execution, or **All nodes**. URLs pin the explicit selection across tabs and refreshes, including requests handled by another node. Retained metadata keeps historical runs selectable. Measurement age does not establish process liveness.

The .NET and ASP.NET charts use the Metrics page filters. [Feature diagnostics](features-presentation-dashboard.md#metric-charts) use the same node catalog. **More nodes** loads another page of retained runs and adds any new nodes to the list. Each metric has one legend entry and a consistent color across runs. The chart draws each run separately so restarts leave gaps and concurrent processes keep their own values.

| Value | Owner and combination |
| --- | --- |
| Operation counts, HTTP totals, transferred bytes | Node/run. Sum each latest run contribution once. |
| Duration | Combine sum and count for weighted mean; take the largest maximum. |
| CPU, memory, active work | Node/run. Show independent values and traces. |
| Stored inventory, original/stored payload, DB allocation | Shared resource. Include its latest observation once in every selection. |
| Compression ratio | Divide selected stored bytes by original bytes. Unknown input stays unavailable. |
| Local disk | Node/run unless explicitly declared shared. |

Every shared application resource is visible, even when only another node has that feature configured. Resource identity hashes the resolved provider/catalog/table layout and supports explicit physical-store aliases. It never contains connection secrets. Eligible background collectors use renewable, fenced leases; denied nodes skip measurement. Takeover rejects the old collector's delayed publication.

Custom metrics use current-run ownership by default. To export a cached shared value, register an explicit resource gauge:

```csharp
var resourceId = MetricsStorageIdentity.Hash("warehouse_a", "inventory");
using var registration = metrics.RegisterResourceGauge(
    resources, "bdk_inventory_stored_bytes", resourceId, "inventory",
    () => [new MetricGaugeMeasurement(cachedStoredBytes)], "By");
```

`resources` is the registered `MetricsResourceCoordinator`. Registration performs no I/O. The existing background worker acquires authority, and only its owner exports the gauge with resource tags. The callback must read bounded cached state and perform no I/O.

Selected views use `IMetricsStorageQueryService`, including views of the serving node. Publication lag includes the flush interval, query cache, and page refresh. Partial coverage and stale or missing measurements remain explicit. A storage pause permits cached stale views only; an uncached selection is unavailable.

## Runtime controls

`IMetricsService` also implements `IMetricsControl`. Both resolve the same process-wide state. Collection and storage can be controlled independently:

```csharp
metrics.Disable(MetricsActivity.Collection);
metrics.Enable(MetricsActivity.Collection);
metrics.Disable(MetricsActivity.Storage);
metrics.Enable(MetricsActivity.Storage);
```

Omit the argument to control both activities. `MetricsOptions.Enabled` and `Metrics:Storage:Enabled` supply their initial states. Runtime changes last until the process exits and do not rewrite configuration.

Use a temporary scope around critical application work. Disposal releases the pause even when that work throws:

```csharp
using (await metrics.SuspendAsync(cancellationToken: cancellationToken))
{
    await invoiceImporter.ImportAsync(cancellationToken);
}
```

`SuspendAsync` stops new admissions and waits for admitted background collection and provider operations to finish before returning. It does not cancel those operations. `Suspend` returns immediately and lets admitted work finish. Both accept an optional `MetricsActivity` argument. Scopes are process-wide, support nesting and overlapping callers, and may be disposed in any order. Enabling an activity cannot override an active scope. A manual disable remains effective after scopes end. Cancelling the asynchronous wait releases that wait's temporary pause.

Pausing collection stops DevKit recordings, runtime sampling, diagnostic chart accumulation, and document, blob, and file usage measurements. Existing aggregates and history remain readable. Paused intervals appear as chart gaps; resumed rates start a new baseline. Up/down counters remain live so paired current-work updates cannot leave stale or negative counts when they cross a pause. Tracked operations and HTTP requests already running still release their active counts, but their duration crossing a pause is omitted. HTTP measurement time excludes pauses. Observable gauge callbacks are skipped until collection resumes.

Pausing storage stops provider reads, writes, restoration, retention sweeping, and clear. Node-local collection can continue in bounded caches. Shared-resource collectors suspend measurement and export while their lease storage is paused. Pending batches remain queued; resuming storage can persist observations still retained locally under valid ownership. A storage pause is not a permanent exclusion of node-local measurements collected during that pause. To suppress both measurement and provider work, pause both activities. Retention and cache limits still apply.

Custom collectors consult `IMetricsControl` and use `TryBeginOperation` around background work if they need to participate in asynchronous suspension. Independently configured OpenTelemetry instrumentation and exporters retain their own lifecycle.

## Metrics health

Open **Metrics → Health** when a chart stops updating. The Health badge calls out a current failure, an overdue measurement, or an incomplete view. Expand a row to see the owner, UTC times, and reason.

| Section | What to check |
| --- | --- |
| **Collection** | Compare each group's last attempt, last success, and next scheduled measurement. A database can keep reporting I/O while its size query fails. |
| **Storage** | Check the oldest pending record, the last flush, and recent losses. Pending counts and bytes already include work in flight. |
| **Recording** | Check when a feature last recorded an event and whether recording failed. A failed order can produce a successful recording. A quiet feature has no deadline. |

### Collection deadlines

Each group has its own schedule. Dashboard refreshes read the results without starting another measurement.

| Group | Owner | Default interval |
| --- | --- | --- |
| .NET runtime and HTTP samples | Process run, each group independently | 1 second |
| Database and instance rates | Database or instance | 30 seconds, set by `CollectionInterval` |
| Database sizes | Database | 5 minutes, set by `SizeInterval` |
| Document, blob, and file usage | Physical store, separately for each feature | 30 seconds, set by `StorageUsageCollectionOptions.Interval` |

A group starts **Warming up** when it becomes eligible. Its first rate sample establishes a baseline. A successful read, including an idle interval, makes the group **Healthy**. A failed read makes it **Degraded** and keeps the previous value's timestamp.

A group becomes **Stale** when time since its last success exceeds `interval × StaleIntervalMultiplier`. Before the first success, time starts when collection becomes eligible. A retry or another baseline cannot extend the deadline. The default multiplier is 2. At 60 seconds a 30-second group is still within its deadline. If one expected group is stale and another is fresh, the collector shows **Degraded**.

The age of a displayed value includes an allowance for storage and caching. Its limit is `interval × multiplier + FlushInterval + QueryCacheDuration`. With defaults, a one-second sample can be 13 seconds old. A field without an observation time has unknown freshness.

Set a positive integer in `Metrics:Health` and pass that section to `WithHealth`. The invoice service below allows one extra interval in its load test environment. An explicit fluent value wins regardless of call order.

```json
{
  "Metrics": {
    "Health": { "StaleIntervalMultiplier": 2 }
  }
}
```

```csharp
builder.Services.AddMetrics(metrics =>
{
	metrics.WithHealth(builder.Configuration.GetSection("Metrics:Health"));
	if (builder.Environment.IsEnvironment("InvoiceLoadTest"))
	{
		metrics.StaleIntervalMultiplier(3);
	}
});
```

### Delays and recovery

A **Paused** collector starts a fresh deadline when it resumes. A shared collector needs both collection and storage enabled. An **Unavailable** group has no accessible measurements. For example, a provider can lack an engine CPU counter. These groups, warmup, and intentional pauses do not trigger the badge by themselves.

The writer measures age from queue admission. A backlog older than twice the flush interval, a failed operation, or new loss makes it **Degraded**. If admission fails without a usable session, it shows **Unavailable**. A successful reopen cannot resolve a failed write. The retry must succeed. Loss clears after a clean drain, or a clean writer cycle if the queue was already empty. Incident counts and times remain visible until clear or the end of that run.

### Remote reports

The selected node or run limits process activity. Each shared resource appears once, with its own collector node and run. The serving process can show live local details. Other owners publish their latest status during renewal, normally every 20 seconds for writers and 10 seconds for resources. **Reported** gives the time the owner captured its status.

Missing, outdated, or unverifiable reports give **Unknown** coverage. For example, a writer that pauses storage cannot publish its pause. An expired lease identifies an **Inactive** owner. Its historical report cannot tell you whether the process exited. See the [health report contract](specs/spec-common-metrics-storage.md#health-reports) for limits and cache behavior.

## Dashboard guide

Open Metrics at `/_bdk/dashboard/metrics` with both metrics and the [Dashboard](features-presentation-dashboard.md) enabled. Registering the dashboard alone does not start metric collection. Feature metrics require their recording behaviors; HTTP route measurements require `UseRequestMetrics()`.

The App tab summarizes devkit feature successes, failures, current work and duration series. It lists the busiest and slowest recorded series beside the feature overview.

The [Database tab](#database-metrics) shows shared database and instance measurements. Use its selector and **Tools → Collect snapshot** to request a fresh reading.

The .NET tab charts CPU usage and memory over time, including working set, private memory, managed memory, and the GC heap. The tables below retain current GC, thread-pool, and process values. The ASP.NET tab charts started, completed, and failed request rates, plus interval and lifetime mean latency. Failed requests count HTTP 5xx responses.

Both tabs reuse the System diagnostics sampler. It collects one sample per second, even while pages are closed. Queries read retained points through bounded provider seeks and a short cache. Traces remain separate by run and collection epoch. Downtime and missing one-second observations create gaps. Request rates use deltas over actual elapsed time; restart, pause, and clear reset their baseline. Refresh never collects feature data or forces a flush.

Duration histograms recorded in seconds, milliseconds, microseconds or nanoseconds are normalized to milliseconds in snapshot `Durations` and latency highlights. Other histograms retain their original units in snapshot `Histograms` and the App tab's Other measurements table. A transfer-rate histogram such as bytes per second is not a latency measurement. Discovery descriptors retain each histogram's unit and distinguish `duration` from `histogram`.

[![Metrics App tab with feature counters, current work and recorded duration series](assets/dashboard/04-metrics-metrics.png)](assets/dashboard/04-metrics-metrics.png)

Select Routes to compare request counts, failures and average latency per HTTP method and route. These are aggregate measurements. Use [Request Profiling](features-profiling.md#dashboard) when you need one execution's segment breakdown.

[![Metrics Routes tab with HTTP request counts and average route latency](assets/dashboard/metrics/routes.png)](assets/dashboard/metrics/routes.png)

Drag across a [chart](features-presentation-dashboard.md#metric-charts) to zoom in, either on the page or in the expanded view. Double-click to show the full range again, including any newer samples.

The toolbar supports manual and interval refresh. The refresh interval is remembered in browser storage, and a refresh preserves the active tab and chart zoom.

Every Metrics tab exposes **Tools > Pause/Resume collection** and **Pause/Resume storage** for all active application processes. Configure `WithBroadcastingControls()` to enable these commands. Each command targets an active Broadcast registration snapshot and returns per-process delivery results. Acceptance confirms queue admission. Handlers apply the switches asynchronously; refresh the view to observe the applied state. Acceptance does not confirm that admitted work has drained. Partial delivery is explicit. Global overrides are transient; new processes use their startup settings. Local code disables and suspension scopes remain effective after a global resume.

Choose **Tools > Clear all application metrics** to clear every node, run, shared resource, and history in the application provider. Node/run filters never limit this action. After confirmation, the provider commits a durable generation fence before Broadcasting cache resets. A missed notification cannot let an old writer restore cleared data; reconciliation also resets its accumulators and queue. Clear preserves all pause overrides and scopes. Resume storage before clearing.

The in-memory provider clears only its local store. The dashboard rejects a global clear across processes that use separate stores.

Active-work counters and live gauges retain their current values. Requests already in progress remain counted until they finish. Runtime values continue to be sampled from each process and its CLR, then published in the background. Usage gauges reflect the cleared cache until the next scheduled or on-demand collection publishes a measurement. External exporters keep their own data.

The action uses `POST /_bdk/dashboard/metrics/clear` under the configured dashboard path and its authorization rules. It requires the same-origin `X-Requested-With: fetch` action header. Runtime switches use `POST /_bdk/dashboard/metrics/control/{activity}/{enabled}` with `collection`, `storage`, or `all`, and `true` or `false`. They inherit the same authorization and action-header checks. The regular metrics HTTP API remains read-only. Custom App or ASP.NET snapshot services implement `IMetricsStorageSource` to export and reset their local recording state. Durable query projections must not import retained runs into those recording accumulators. A failed or uncertain provider clear returns an unavailable result rather than reporting memory-only success.

## HTTP endpoints

The default group path is `/_bdk/api/metrics`. It requires authorization and maps these routes:

- `GET /_bdk/api/metrics` returns links to the enabled snapshots.
- `GET /_bdk/api/metrics/bdk` returns measurements from the `bdk` meter.
- `GET /_bdk/api/metrics/overview` returns the dashboard-oriented summary.
- `GET /_bdk/api/metrics/dotnet` returns process, GC, memory, and thread-pool values.
- `GET /_bdk/api/metrics/aspnet` returns aggregate HTTP request values.
- `GET /_bdk/api/metrics/aspnet/routes` returns route-level HTTP values.

The devkit snapshot groups known devkit series prefixes such as `bdk_requester_`, `bdk_messaging_`, `bdk_jobs_`, and `bdk_broadcasting_`. The four storage prefixes listed above map to the matching feature names, such as `bdk_blobstorage_` to `blobstorage`. A custom series with another prefix still reaches .NET listeners and OpenTelemetry, but the devkit JSON snapshot does not include it.

Configure the endpoint set with `MetricsEndpointsOptionsBuilder`:

```csharp
builder.Services.AddMetricsEndpoints(options => options
	.EnableApp()
	.EnableOverview()
	.EnableDotNet()
	.EnableAspNet()
	.RequireAuthorization());
```

Call `UseRequestMetrics()` before the endpoints that you want to measure. Set `RouteMetricsEnabled` to `false`, or omit the middleware, when the host must expose snapshots without collecting request measurements.

## OpenTelemetry export

Subscribe to the `bdk` meter in the host's OpenTelemetry configuration:

```csharp
builder.Services.AddOpenTelemetry()
	.WithMetrics(metrics => metrics
		.AddMeter("bdk")
		.AddRuntimeInstrumentation()
		.AddAspNetCoreInstrumentation());
```

Add the required exporter in the host. The devkit does not select an exporter or collector endpoint.

## Investigate a spike

Suppose an order service slowed down at 09:30 UTC. Open **Metrics → .NET** and choose `worker_a`. In **History**, select **Last hour**. You can also choose 15 minutes, 6 hours, 24 hours, or 7 days. Process charts start at 15 minutes. Database and storage Usage start at 6 hours.

1. Drag over the spike on the page or in the expanded chart. Zoom changes the view without fetching new data. Double-click to reset the zoom.
2. To query a shorter interval, choose **Custom UTC**, enter both bounds, and select **Apply**. A shorter interval can reveal samples hidden by a long-range summary.
3. Copy the page URL to share the applied interval. For example, `?nodeId=worker_a&fromUtc=2026-12-10T09:30:45.123Z&toUtc=2026-12-10T09:35:45.123Z` includes the start and excludes the end.
4. Open **Routes** and select a route to see overlapping HTTP captures when **Profiling → Requests** is available. **Back to metrics** restores the interval.
5. Check **Database** for resource activity at the same time. A database has a shared identity. Its collector may run on another node. The selected application node only scopes the process evidence.

### Read the evidence

| Interval | Interior chart observations |
| --- | --- |
| Up to 15 minutes | Raw samples |
| Over 15 minutes through 6 hours | First, minimum, maximum and last observations per minute |
| Over 6 hours through 7 days | The same observations per 15 minutes |

A summary preserves the actual time of an extreme. A point between two observations cannot be inferred. Gaps can indicate a restart, paused collection or unavailable measurements. **Partial history** means some requested data could not be represented within the available retention or read budget. Narrow the interval and check Health. **Stale history** identifies previously loaded evidence. Empty intervals do not establish that the measured value was zero.

App and Routes show cumulative totals for retained runs. The interval applies to route links and time series. Current gauges, latest storage inventory, manual collection and application-wide controls retain their usual scope. Clearing metrics still affects the application. An incident link does not retain evidence beyond its expiry.

See [the history decision](adr/0051-metrics-history-windows.md), [indexed log filters](features-presentation-logging.md#indexed-incident-filters) and [profiling incidents](features-profiling.md#investigate-a-metrics-interval).

## Related documentation

- [Common Utilities](./common-utilities.md) contains the low-level metrics API reference.
- [Presentation Endpoints](./features-presentation-endpoints.md) explains endpoint discovery and mapping.
- [Presentation Dashboard](./features-presentation-dashboard.md) explains dashboard registration and authorization.
- [Profiling](./features-profiling.md) covers bounded diagnostic snapshots rather than continuous operational measurements.

## Observable gauges and storage usage

`IMetricsService.RegisterObservableGauge` publishes tagged double-valued observations from a callback and returns an `IDisposable` registration. Dispose it to disable the observer. Callback or enumeration failures produce no observations. Conflicting definitions follow the metrics service's best-effort behavior. Existing `SetGauge(string, long)` preserves integer precision.

```csharp
using var registration = metrics.RegisterObservableGauge(
    "bdk_archive_compression_ratio",
    () => [new MetricGaugeMeasurement(0.25, [new("quality", "estimated")])]);
```

[Storage usage snapshots](features-storage-usage.md) export gauges under the corresponding feature prefix:

- `bdk_blobstorage_usage_*` records item counts, original and stored payload bytes, compression, physical allocation, and snapshot age.
- `bdk_documentstorage_usage_*` records the same measurements for documents.
- `bdk_filestorage_usage_*` records file and directory counts, payload bytes, physical allocation, and snapshot age.

Background services collect the snapshots. Gauge callbacks read cached observations without querying storage providers. Exports cover feature totals, registered clients, registered document types, and registered file locations. Physical allocation exports feature summaries only. The App snapshot uses feature totals so registered scopes do not duplicate them. The internal App listener discovers usage instruments but leaves their callbacks to external telemetry listeners; the dashboard reads the separately persisted typed snapshots.

Unknown measurements are absent. Containers remain in typed snapshots, and file exports contain no file or folder paths or compression ratios. Usage snapshots and their typed histories participate in the selected metrics storage provider. They remain independent of optional `IMetricsService` export. The recording service itself continues to emit .NET instruments; background storage owns persistence.
