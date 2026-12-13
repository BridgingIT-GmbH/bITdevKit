---
created: 2026-05-25
updated: 2026-12-12
version: 2
status: implemented
---

# Design Specification: Application Metrics Feature and Metrics API

> This design document specifies the complete devkit metrics feature. It covers metric creation across application features through optional behaviors and the existing global orchestration behavior pipeline, read-only HTTP endpoints in `Presentation.Web` for dashboard-oriented durable metric consumption, and an operations page in a fictional ledger application that consumes those APIs for node-specific dashboards.

[TOC]

## 1. Introduction

DevKit records operation counts, traffic, current work, and durations across application features. Node and process-run identity separate concurrent producers. A configured provider retains observations for dashboard queries, while resource ownership prevents duplicate shared inventory.

This specification defines one complete metrics feature with three capability areas:

- runtime metric creation across devkit features
- durable metrics views through read-only endpoints in `Presentation.Web`
- a application operations page that visualizes those metrics through polling dashboards

The feature is intended to remain lightweight, additive, and aligned with the existing behavior-based composition style used across the devkit.

---

## 2. Goals

### 2.1 Consistent runtime telemetry across devkit features

The feature shall provide a coherent metrics model across:

- `Application.Messaging`
- requester
- notifier
- `Application.Queueing`
- `Application.JobScheduling`
- `Application.Orchestrations`
- domain event creation

### 2.2 Preserve backward compatibility

Existing metric names and the existing meter identity shall remain valid. New metrics must be additive.

### 2.3 Keep metric creation opt-in where behaviors are used

Requester, notifier, queueing, job scheduling, and orchestration metrics shall be enabled through explicit behavior registration so that adopters can choose the telemetry surface they want.

### 2.4 Make metrics useful for real dashboards

The metric model shall support:

- retained totals
- failure totals
- latency visualization
- top-N charts
- polling-based time series

without requiring persistent metric storage inside the application.

### 2.5 Fit the existing architecture

The implementation shall reuse:

- behavior pipelines
- builder registration patterns
- `System.Diagnostics.Metrics`
- existing `Presentation.Web` endpoint conventions

### 2.6 Support application-internal dashboards without replacing standard observability

The devkit metrics API shall complement, not replace:

- OpenTelemetry exporters
- vendor monitoring backends
- platform-native runtime instrumentation

---

## 3. Non-goals

### 3.1 No replacement of external telemetry platforms

Optional app-owned storage preserves the existing accumulated measurements and graph history. It does not provide cluster-wide analytics or replace an external telemetry platform. The durable contract is specified in [Metrics storage](spec-common-metrics-storage.md).

### 3.2 Controlled low-cardinality tags

Feature telemetry may use stable, low-cardinality tags such as operation, provider, store, outcome, and status. Paths, payload values, identifiers with unbounded cardinality, and sensitive values must not be emitted. Existing name-encoded metric families remain supported.

### 3.3 Application-scoped node views

Recording belongs to the current process run. Shared EF providers support retained cross-node queries for the same application database. The API selects logical NodeId, optional exact RunId, or All nodes and includes every shared application resource once. Tenancy, external telemetry backends, and historical rollups remain outside scope.

### 3.4 No replacement of persisted operational query models

The metrics API shall not replace durable feature-specific operational endpoints such as orchestration query and metrics endpoints that are backed by persisted state.

### 3.5 No raw meter dump endpoint

The metrics API shall expose curated, dashboard-friendly metrics. It shall not expose an unfiltered dump of every instrument in the process.

### 3.6 No new web package for metrics

The metrics API shall be implemented inside the existing `src/Presentation.Web` project under a dedicated `Metrics/` folder.

---

## 4. Capability areas

The complete metrics feature has three connected capability areas:

- runtime metric creation through built-in optional behaviors and execution hooks
- durable metrics views through read-only endpoints in `src/Presentation.Web/Metrics`
- a application operations page that consumes those endpoints as a reference dashboard implementation

These capability areas are specified together because they depend on each other conceptually:

- emitted metrics define what the API can expose
- the API defines what dashboards can poll
- the application operations page validates that the overall contract is useful in a real application

---

## 5. Compatibility baseline

The existing baseline must remain intact.

### 5.1 Meter identity

The meter name remains:

- `"bdk"`

### 5.2 Existing metric families

The existing messaging and domain event families use these canonical instrument names:

- `bdk_messaging_publish`
- `bdk_messaging_publish_{message}`
- `bdk_messaging_publish_failure`
- `bdk_messaging_publish_{message}_failure`
- `bdk_messaging_handle`
- `bdk_messaging_handle_{message}`
- `bdk_messaging_handle_failure`
- `bdk_messaging_handle_{message}_failure`
- `bdk_domainevents_create`
- `bdk_domainevents_create_{event}`

---

## 6. Core design principles

### 6.1 Metrics are additive

New metrics must not invalidate or rename existing metrics.

### 6.2 Emission stays close to execution

Metrics should be emitted by the same pipeline or runtime surface that owns the relevant execution step:

- publisher behavior for publish dispatch
- handler behavior for handler execution
- enqueuer behavior for enqueue dispatch
- queue handler behavior for queue handling
- orchestration activity behavior for orchestration activity execution

### 6.3 Counters and durations are both first-class

Counts alone are not sufficient for useful dashboards. The design therefore includes both:

- cumulative counters
- duration histograms

where the underlying execution flow naturally supports them.

### 6.4 Failures must reflect meaningful failures

Where a feature uses the devkit `Result` pattern, failure metrics should count both:

- thrown exceptions
- returned failed results

Where a feature does not use `Result`, failure metrics are exception-based.

### 6.5 Snapshot accumulation periods

Each run accumulates counters and histograms independently until clear. Durable queries sum the latest retained additive contribution from every selected run once, and combine duration sum/count/max. Non-additive runtime and active-work values remain separate per run. No startup hydration imports old counters into the new process.

Runtime and HTTP charts read bounded background history sampled once per second. Dashboard polling reads that history without appending observations.

### 6.6 Metric names must be stable and normalized

Dynamic metric name fragments must be transformed into a stable lower-case representation. The implementation shall not rely on raw CLR names that include unstable punctuation or generic formatting artifacts.

Every emitted DevKit instrument name shall follow `bdk_<feature>_<measurement>` with underscores as separators and no dots. The storage feature names are `documentstorage`, `blobstorage`, `filestorage`, and `storagepermalinks`. The shared service normalizes names before instrument reuse, and direct instrument owners supply the same canonical names.

### 6.7 The API is read-only

The metrics API introduces no write, reset, archive, or mutation endpoints.

Dashboard maintenance uses `POST /_bdk/dashboard/metrics/clear`, beneath the configured dashboard group and its authorization rules. The action requires the same-origin `X-Requested-With: fetch` header. It advances the selected provider generation and clears every registered aggregate, diagnostic history, and typed storage usage source, including pending writes and recent caches. Collection continues with existing instruments and preserves live gauges and requests in progress. Custom snapshot sources support clearing through `IClearableMetricsSnapshotService`.

---

## 7. Metrics creation architecture

### 7.1 Feature coverage

This specification covers metric emission for:

- existing messaging publish and handle behaviors
- existing repository domain event metrics behavior
- requester send and handler execution
- notifier publish and handler execution
- queueing enqueue and handler execution
- job scheduling execution
- orchestration activity execution

### 7.2 Shared metrics abstraction

Runtime behaviors and feature components shall depend on the optionally registered `IMetricsService`. Direct `IMeterFactory`, `Meter`, and concrete instrument ownership is confined to `MetricsService`.

`IMetricsService` is responsible for:

- best-effort exception isolation
- instrument creation and reuse
- counters, up/down counters, gauges, and histograms
- low-cardinality tags
- duration recording

The shared `Metrics` helper remains responsible for:

- metric family construction
- lower-case normalization
- stable type-name formatting
- orchestration activity name formatting

Applications enable emission once:

```csharp
services.AddMetrics(options => options.Enabled());
```

When `IMetricsService` is not registered, optional metric behaviors and runtime hooks remain operational no-ops.

`Enabled(false)` selects an initially paused collection state while retaining services for runtime activation. `IMetricsService` implements `IMetricsControl` with independent collection and storage flags, nested disposable pauses, and an asynchronous pause that waits for admitted background work. The Metrics Tools menu exposes both switches across all tabs. See the [runtime storage contract](spec-common-metrics-storage.md#runtime-collection-and-storage-state).

Naming responsibilities include:

- normalize `CustomerCreatedNotification` -> `customercreatednotification`
- normalize closed generic names into stable readable tokens
- prevent ad hoc string concatenation across behaviors

### 7.3 Metric kinds

The metrics feature uses:

- `Counter<long>` for cumulative totals
- `UpDownCounter<long>` for current values
- `ObservableGauge<long>` for absolute live values
- `Histogram<long>` for integral samples such as bytes and chunks
- `Histogram<double>` for durations and ratios

Duration values shall use milliseconds as the unit.

### 7.4 Cancellation semantics

If a pipeline is never entered because cancellation is already requested before execution starts, no metrics are emitted for that operation.

If execution begins and then ends in cancellation, the operation counts as a failure only when the feature’s observable result is a failed `Result` or an exception path that the runtime treats as failure.

### 7.5 Requester and notifier behaviors

#### 7.5.1 Requester metrics behavior

Add:

- `MetricsRequestBehavior<TRequest, TResponse>`

This behavior is registered through the existing requester behavior model and only processes request flows.

It shall emit:

- send metrics for dispatch-level attempts
- handle metrics for actual handler execution
- failure metrics for thrown exceptions and failed `Result` responses
- duration histograms for send and handle

The explicit `bdk_requester_handle_*` family is required even though requester resolves a single logical handler. This keeps the metric model consistent with other features and avoids special-casing requester in dashboards.

#### 7.5.2 Notifier metrics behaviors

Add:

- `MetricsNotificationBehavior<TRequest, TResponse>`
- `MetricsNotificationHandlerBehavior<TRequest, TResponse>`

The notification-level behavior emits publish metrics once per notification dispatch.

The handler-specific behavior emits handler metrics once per handler execution.

The handler-specific behavior shall return `true` from `IsHandlerSpecific()`.

Failure semantics:

- publish failure counts a failed overall notification publish result or thrown exception
- handler failure counts a failed handler result or thrown exception

This distinction is important because notifier can execute multiple handlers in sequential, concurrent, or fire-and-forget modes.

### 7.6 Queueing behaviors

Add:

- `MetricsQueueEnqueuerBehavior`
- `MetricsQueueHandlerBehavior`

These are registered through the existing queueing `.WithBehavior(...)` surface.

Queueing metrics are scoped to:

- enqueue dispatch
- actual queue handler execution

Queue lifecycle states such as pending, waiting for handler, dead-lettered, archived, paused, or lease-held are not created by these behaviors. Those states remain the responsibility of queue provider query services and operational endpoints.

### 7.7 Job scheduling behavior

Add:

- `MetricsJobSchedulingBehavior`

This behavior is registered through the existing job scheduling `.WithBehavior(...)` surface and wraps actual job execution through `IJobSchedulingBehavior`.

It shall emit:

- job execution attempt counters
- job execution failure counters
- job execution duration histograms

Because job scheduling executes concrete jobs through a behavior pipeline, the metrics behavior should measure actual wrapped job execution rather than registration or scheduling operations.

Failure semantics:

- failed `Result` values count as failures when a job models an expected unsuccessful outcome through the devkit result pattern
- thrown exceptions count as failures for unexpected technical failures

Recommended metric scope:

- global job scheduling families
- job-specific families based on the job type or configured job name

### 7.8 Orchestration activity behavior pipeline

`Application.Orchestrations` now provides a global activity behavior pipeline similar in intent to the behavior pipelines used in other features.

The implemented orchestration behavior surface includes:

- `OrchestrationDelegate`
- `IOrchestrationBehavior`
- `OrchestrationBehaviorBase`
- `OrchestrationActivityExecutionContext`

And builder registration on `OrchestrationBuilderContext`:

- `.WithBehavior<TBehavior>()`
- `.WithBehavior(Func<IServiceProvider, IOrchestrationBehavior>)`
- `.WithBehavior(IOrchestrationBehavior)`

The orchestration runtime resolves and applies registered behaviors around:

- normal state activities
- signal-triggered activities
- compensation activities

The orchestration behavior pipeline does not wrap:

- query endpoints
- administration endpoints
- persisted metrics queries
- definition diagram generation

Behavior registration is global for the orchestration runtime in the current application. Behaviors are not registered per orchestration type.

The current implementation also includes built-in example behaviors:

- `DummyOrchestrationBehavior`
- `ChaosExceptionOrchestrationBehavior`

`ChaosExceptionOrchestrationBehavior` remains globally registered like any other orchestration behavior, but it only injects failures for orchestration types that explicitly implement `IChaosExceptionOrchestration`.

The orchestration test harness also supports `.WithBehavior(...)`, so orchestration metrics behavior can be unit tested through the same registration model used at runtime.

#### 7.8.1 Orchestration execution context

`OrchestrationActivityExecutionContext` provides the information needed for metrics and future cross-cutting behaviors, including:

- orchestration instance id
- orchestration name
- current state name
- current activity name
- activity kind
  - normal
  - signal
  - compensation
- current attempt number
- correlation id if available
- runtime `IServiceProvider`
- access to the typed orchestration context through a non-generic object reference

#### 7.8.2 Orchestration metrics behavior

Add on top of the existing orchestration behavior pipeline:

- `MetricsOrchestrationBehavior`

This behavior emits:

- activity execution attempt counters
- activity execution failure counters
- activity duration histograms

Retries count as separate execution attempts.

Compensations count as their own executions.

To keep cardinality manageable, activity metrics use:

- orchestration name
- configured activity name

They shall not include state name in the metric family.

### 7.9 Metric catalog

#### 7.9.1 Existing metrics retained

| Feature | Metric family |
| --- | --- |
| Messaging publish | `bdk_messaging_publish*` |
| Messaging handle | `bdk_messaging_handle*` |
| Domain events | `bdk_domainevents_create*` |

#### 7.9.2 New counters

#### Requester counters

- `bdk_requester_send`
- `bdk_requester_send_{request}`
- `bdk_requester_send_failure`
- `bdk_requester_send_{request}_failure`
- `bdk_requester_handle`
- `bdk_requester_handle_{request}`
- `bdk_requester_handle_failure`
- `bdk_requester_handle_{request}_failure`

#### Notifier counters

- `bdk_notifier_publish`
- `bdk_notifier_publish_{notification}`
- `bdk_notifier_publish_failure`
- `bdk_notifier_publish_{notification}_failure`
- `bdk_notifier_handle`
- `bdk_notifier_handle_{notification}`
- `bdk_notifier_handle_failure`
- `bdk_notifier_handle_{notification}_failure`

#### Queueing counters

- `bdk_queueing_enqueue`
- `bdk_queueing_enqueue_{message}`
- `bdk_queueing_enqueue_failure`
- `bdk_queueing_enqueue_{message}_failure`
- `bdk_queueing_handle`
- `bdk_queueing_handle_{message}`
- `bdk_queueing_handle_failure`
- `bdk_queueing_handle_{message}_failure`

#### Job scheduling counters

- `bdk_jobscheduling_execute`
- `bdk_jobscheduling_execute_{job}`
- `bdk_jobscheduling_execute_failure`
- `bdk_jobscheduling_execute_{job}_failure`

#### Orchestration counters

- `bdk_orchestrations_activity_execute`
- `bdk_orchestrations_activity_execute_{orchestration}_{activity}`
- `bdk_orchestrations_activity_execute_failure`
- `bdk_orchestrations_activity_execute_{orchestration}_{activity}_failure`

#### 7.9.3 New duration metrics

The following histogram families shall be added with unit `ms`.

#### Requester duration metrics

- `bdk_requester_send_duration`
- `bdk_requester_send_{request}_duration`
- `bdk_requester_handle_duration`
- `bdk_requester_handle_{request}_duration`

#### Notifier duration metrics

- `bdk_notifier_publish_duration`
- `bdk_notifier_publish_{notification}_duration`
- `bdk_notifier_handle_duration`
- `bdk_notifier_handle_{notification}_duration`

#### Queueing duration metrics

- `bdk_queueing_enqueue_duration`
- `bdk_queueing_enqueue_{message}_duration`
- `bdk_queueing_handle_duration`
- `bdk_queueing_handle_{message}_duration`

#### Job scheduling duration metrics

- `bdk_jobscheduling_execute_duration`
- `bdk_jobscheduling_execute_{job}_duration`

#### Orchestration duration metrics

- `bdk_orchestrations_activity_execute_duration`
- `bdk_orchestrations_activity_execute_{orchestration}_{activity}_duration`

#### 7.9.4 Metric semantics by feature

#### Requester metric semantics

- `send` counts one dispatch attempt per `IRequester.SendAsync(...)` call
- `handle` counts one actual request handler execution
- `failure` counts failed `Result` values and thrown exceptions

#### Notifier metric semantics

- `publish` counts one notification dispatch attempt per `INotifier.PublishAsync(...)` call
- `handle` counts one handler execution per notification handler
- `publish_failure` counts a failed overall publish result or thrown exception
- `handle_failure` counts a failed handler result or thrown exception

#### Queueing metric semantics

- `enqueue` counts one enqueue attempt per broker enqueue operation
- `handle` counts one queue handler execution attempt
- `failure` is exception-based because queue handlers do not return `Result`

#### Job scheduling metric semantics

- `execute` counts one actual job execution attempt through the behavior pipeline
- `failure` counts failed `Result` values and thrown exceptions where the job surface provides them
- retries count as separate execution attempts when retry behavior re-invokes the job

#### Orchestration metric semantics

- `execute` counts one activity attempt each time the runtime invokes an activity
- `failure` counts activity attempts that end in runtime failure handling
- retries and compensations are separate attempts

### 7.10 Registration model

#### 7.10.1 Requester and notifier

Use the existing shared requester/notifier behavior registration style.

Examples:

```csharp
services.AddRequester()
    .WithBehavior(typeof(MetricsRequestBehavior<,>));

services.AddNotifier()
    .WithBehavior(typeof(MetricsNotificationBehavior<,>))
    .WithBehavior(typeof(MetricsNotificationHandlerBehavior<,>));
```

#### 7.10.2 Queueing

Use the existing queueing behavior registration style.

Example:

```csharp
services.AddQueueing()
    .WithBehavior<MetricsQueueEnqueuerBehavior>()
    .WithBehavior<MetricsQueueHandlerBehavior>();
```

#### 7.10.3 Job scheduling

Use the existing job scheduling behavior registration style.

Example:

```csharp
services.AddJobScheduling()
    .WithBehavior<MetricsJobSchedulingBehavior>();
```

#### 7.10.4 Orchestrations

Use the implemented orchestration behavior registration directly on the orchestration builder.

Example:

```csharp
services.AddOrchestrations()
    .WithBehavior<MetricsOrchestrationBehavior>();
```

This registration applies to all orchestrations in the application.

### 7.11 Documentation impact

This specification should update:

- `docs/features-requester-notifier.md`
- `docs/features-queueing.md`
- `docs/features-jobscheduling.md`
- `docs/features-orchestrations.md`

The docs must show:

- how to enable the metrics behaviors
- which metric families are emitted
- what counts as a failure
- how orchestration activity metrics differ from persisted orchestration metrics

### 7.12 Acceptance criteria

1. When requester metrics behavior is registered and a request succeeds, then `bdk_requester_send*` and `bdk_requester_handle*` counters increase.
2. When requester handling returns a failed `Result`, then the corresponding `bdk_requester_*_failure` counters increase.
3. When notifier metrics behaviors are registered and a notification is published to multiple handlers, then `bdk_notifier_publish*` increases once and `bdk_notifier_handle*` increases once per handler execution.
4. When a notifier handler returns a failed `Result`, then `bdk_notifier_handle_failure*` increases.
5. When queueing metrics behaviors are registered and a message is enqueued and processed successfully, then enqueue and handle counters increase.
6. When a queue handler throws, then `bdk_queueing_handle_failure*` increases.
7. When job scheduling metrics behavior is registered and a job executes, then `bdk_jobscheduling_execute*` counters increase and duration histograms record execution time.
8. When a job returns a failed `Result` or throws, then `bdk_jobscheduling_execute_failure*` increases.
9. When orchestration metrics behavior is registered, then normal, signal, and compensation activities emit execution metrics.
10. When an orchestration activity retries, then each retry attempt increases the execution counter.
11. When duration metrics are enabled by the registered behaviors, then the corresponding histograms record values in milliseconds.
12. Messaging and domain event instruments use the canonical `bdk_messages_*`, `bdk_messaging_*`, and `bdk_domainevents_*` names.

---

## 8. Metrics API

The metrics feature adds an application-internal metrics API for dashboards.

This API is intentionally:

- read-only
- polling-friendly
- owned by the current application, with optional durable accumulated state
- curated rather than raw

The metrics API is implemented inside:

- `src/Presentation.Web/Metrics`

No separate `Presentation.Web.Metrics` project or package is introduced.

### 8.1 Endpoint families

The metrics API uses one route group:

- `/_bdk/api/metrics`

With tag:

- `_bdk_.Metrics`

The metrics API exposes separate endpoint families for:

- devkit business/runtime metrics
- general .NET runtime metrics
- general ASP.NET Core metrics

### 8.2 Endpoint surface

#### 8.2.1 Discovery endpoint

- `GET /_bdk/api/metrics`

Returns links or route values for:

- `bdk`
- `dotnet`
- `aspnet`
- `overview`

#### 8.2.2 Devkit metrics endpoint

- `GET /_bdk/api/metrics/bdk`

Returns the latest retained additive contributions and owner-specific current values from the `bdk` meter.

#### 8.2.3 .NET runtime metrics endpoint

- `GET /_bdk/api/metrics/dotnet`

Returns curated process and CLR runtime snapshots separately for each selected run.

#### 8.2.4 ASP.NET Core metrics endpoint

- `GET /_bdk/api/metrics/aspnet`

Returns additive HTTP totals and weighted latency, with current work and rates separate by run.

#### 8.2.5 Dashboard overview endpoint

- `GET /_bdk/api/metrics/overview`

Returns a dashboard projection of the selected App aggregates, including feature summaries, throughput, failures, and duration highlights.

The overview endpoint is a convenience read model. It does not replace the separate source endpoints.

### 8.3 Refresh contract

Every snapshot response contains `selection`, `snapshot`, and `coverage`. The selection pins a logical node, optional exact run, or All nodes. Coverage reports the clear generation, query time, completeness, stale state, missing sources, provider capabilities, examined headers, bytes, pages, and continuation tokens.

Clients refresh persisted views at a configurable interval. A refresh reads bounded provider queries or their short cache; it never creates measurements or forces publication. Observation timestamps belong to the producing run or resource. Repeated refreshes may return the same observation while the background flush is pending.

The built-in charts read retained original-resolution history. Custom clients can retain a bounded window, but must deduplicate observation timestamps and reset rate baselines at a run, collection epoch, or clear boundary.

### 8.4 `bdk` metrics snapshot service

The implementation shall introduce:

- `IBdkMetricsSnapshotService`
- `BdkMetricsSnapshotService`

This service listens to the `"bdk"` meter and tracks current cumulative values in-process.

The endpoint groups emitted metrics by feature prefix:

- `bdk_messages_` and `bdk_messaging_` -> `messaging`
- `bdk_domainevents_` -> `domain`
- `bdk_requester_` -> `requester`
- `bdk_notifier_` -> `notifier`
- `bdk_queueing_` -> `queueing`
- `bdk_repositories_` -> `repositories`
- `bdk_activeentity_` -> `activeentity`
- `bdk_jobscheduling_` -> `jobscheduling`
- `bdk_jobs_` -> `jobs`
- `bdk_orchestrations_` -> `orchestrations`
- `bdk_composition_` -> `composition`
- `bdk_blobstorage_` -> `blobstorage`
- `bdk_filestorage_` -> `filestorage`
- `bdk_documentstorage_` -> `documentstorage`
- `bdk_storagepermalinks_` -> `storagepermalinks`

The background capture worker collects observable instruments. Dashboard and REST reads project retained observations without invoking the listener. Observable gauges represent the latest observed value and must not be accumulated across successive snapshot reads.

#### 8.4.1 `bdk` response shape

The `bdk` snapshot should expose:

- snapshot metadata
- feature groups
- raw cumulative values
- selected computed summaries

Recommended computed summaries:

- total successes by feature
- total failures by feature
- top failing series
- busiest series
- latency highlights based on duration histograms

### 8.5 `.NET` runtime metrics snapshot service

The implementation shall introduce:

- `IDotNetMetricsSnapshotService`
- `DotNetMetricsSnapshotService`

This service exposes curated process and CLR runtime values suitable for dashboards.

Recommended fields:

- process working set
- private bytes
- managed heap size
- GC collection counts by generation
- thread pool worker thread count
- pending work item count where available
- CPU usage percentage derived from sampled process time deltas
- allocation rate where available

The service may combine:

- built-in runtime meters
- direct runtime APIs

when that produces a clearer and more stable dashboard contract.

### 8.6 `ASP.NET Core` metrics snapshot service

The implementation shall introduce:

- `IAspNetMetricsSnapshotService`
- `AspNetMetricsSnapshotService`

This service exposes curated HTTP/server telemetry sourced from built-in ASP.NET Core and Kestrel instrumentation.

Recommended fields:

- total request count
- failed request count where derivable
- active requests where available
- request duration aggregates
- current connection count where available

The endpoint must remain curated. If a metric is not consistently available in the supported runtime setup, it should be omitted rather than synthesized unreliably.

### 8.7 Overview endpoint contract

The overview endpoint exists to support a single dashboard landing page.

It should combine:

- key devkit throughput totals
- failure hot spots
- slowest current latency families
- per-owner current values

Recommended overview sections:

- summary cards
- top failures
- top throughput
- latency cards
- runtime health
- HTTP health

### 8.8 Endpoint implementation inside `Presentation.Web`

The implementation shall add a `Metrics/` folder in `src/Presentation.Web` containing:

- `MetricsEndpoints`
- `MetricsEndpointsOptions`
- `MetricsEndpointsOptionsBuilder`
- `ServiceCollectionExtensions`
- response models
- snapshot services

Registration should follow the same conventions as existing web endpoint features.

Recommended registration style:

```csharp
services.AddMetricsEndpoints(options => options
    .GroupPath("/_bdk/api/metrics")
    .GroupTag("_bdk/metrics"));
```

### 8.9 Security and exposure

The metrics endpoints are read-only, but they still expose operational data and should support the same authorization conventions as other system endpoints.

The options model should allow:

- enabling or disabling the endpoint group
- changing the route group path
- requiring authorization

The default exposure should be conservative and match existing system endpoint expectations.

### 8.10 Acceptance criteria

1. When metrics endpoints are registered, then `/_bdk/api/metrics` returns discovery links for `bdk`, `dotnet`, `aspnet`, and `overview`.
2. When `GET /_bdk/api/metrics/bdk` is called, then it returns selected retained devkit contributions grouped by feature.
3. When `GET /_bdk/api/metrics/dotnet` is called, then it returns curated runtime/process values without exposing raw instrument internals.
4. When `GET /_bdk/api/metrics/aspnet` is called after HTTP traffic occurs, then request-oriented counters increase accordingly.
5. When `GET /_bdk/api/metrics/overview` is called, then it returns a projection of the selected App aggregates.
6. When a dashboard polls these endpoints over time, then it reads retained history with original timestamps and explicit gaps.
7. When the process restarts, then the response metadata allows clients to detect a new series origin.

---

### Database gauges

The [database collector](../features-metrics.md#database-metrics) publishes observable gauges on the `bdk` meter. Prefix database suffixes with `bdk_database_` and instance suffixes with `bdk_database_instance_`. For example, `bdk_database_read_bytes_per_second` measures one SQL Server database and `bdk_database_instance_read_bytes_per_second` measures PostgreSQL relation reads across the cluster.

| Suffixes | Unit | Provider and scope |
|---|---|---|
| `cpu_utilization_percent` | % | SQL Server instance CPU cores used as a percentage of effective capacity |
| `cpu_time_ms` | ms per interval | SQL Server instance user plus kernel CPU |
| `cpu_cores` | cores | SQL Server instance CPU time divided by measured elapsed time |
| `read_bytes_per_second`, `write_bytes_per_second` | By/s | SQL Server database files or PostgreSQL instance relations |
| `read_operations_per_second`, `write_operations_per_second` | operations/s | Same I/O scopes |
| `read_latency_ms`, `write_latency_ms` | ms per operation | Same I/O scopes with matching timing and operation counters |
| `data_allocated_bytes`, `data_used_bytes`, `data_free_bytes` | By | SQL Server database data files |
| `log_allocated_bytes`, `log_used_bytes`, `log_free_bytes` | By | SQL Server database log files and usable log space |
| `blocks_read_per_second`, `buffer_hits_per_second` | blocks/s | PostgreSQL database block reads and cache hits |
| `block_read_time_ms`, `block_write_time_ms` | ms per interval | PostgreSQL database when timing is available |
| `size_bytes` | By | PostgreSQL database file size |
| `page_allocated_bytes`, `page_free_bytes`, `page_occupied_bytes` | By | SQLite database pages |

The Database dashboard charts `cpu_utilization_percent` and `cpu_cores`. The collector keeps `cpu_time_ms` in history and exports it as a gauge. Each percentage stores its effective `CpuCapacityCores` in the snapshot. The value is `min(100, 100 × cpu_cores / CpuCapacityCores)`.

Each SQL Server instance sample counts `VISIBLE ONLINE` schedulers in `sys.dm_os_schedulers`, including in containers. The effective capacity is the lower of the positive scheduler count and the optional `CpuCapacityCores` limit. If only one value is available, the collector uses it. If both are missing, it omits the percentage from the gauges. A capacity change requires two readings at the new capacity before the percentage resumes. See [CPU capacity settings](../features-metrics.md#interpret-measurements) for container quotas.

Callbacks read the current owner's cache only. Tags include `provider`, `scope_kind`, `resource_id`, `resource_lease_token`, `resource_lease_fence` and `metrics_generation`. Resource ownership suppresses the process's `node_id` and `run_id` tags on these observations. The App listener excludes these instruments to avoid recording the same series twice.

Only available, fresh values are exported. First observations, counter resets, lost authority and control transitions require a new baseline. A zero operation delta gives zero throughput and a gap in mean latency. The default CPU and I/O interval is 30 seconds. Database sizes default to five minutes. Each resource has a three-second collection budget by default.

The Database dashboard uses its own authorized routes under the configured Metrics dashboard path. `GET database/resources` pages descriptors. `POST database/collect` accepts one opaque resource ID and requires the dashboard action header. HTTP 202 acknowledges queue admission. The worker publishes the result later. Existing application metrics JSON endpoints retain their previous scope.

## 9. application operations page

The metrics feature includes a real application-facing operations experience that consumes the metrics endpoints.

A fictional ledger application illustrates the operations page. Its purpose is twofold:

- provide an operations dashboard for the sample app
- serve as the canonical reference implementation for how an application should consume the metrics API

### 9.1 Scope

The application operations page lives in the application UI layer and does not introduce new metric sources. It consumes:

- `/_bdk/api/metrics/overview`
- `/_bdk/api/metrics/bdk`
- `/_bdk/api/metrics/dotnet`
- `/_bdk/api/metrics/aspnet`

It is responsible for:

- choosing polling intervals
- rendering bounded retained history with original timestamps
- preserving explicit node and run selection
- keeping rate calculations within run and collection boundaries
- presenting cards, charts, and rankings in an operator-friendly layout

It is not responsible for:

- emitting new server-side metrics
- implementing its own metrics provider
- introducing a second metrics API

### 9.2 UX goals

The application operations page should make the metrics immediately understandable to developers and operators.

It should support:

- fast visual identification of failures
- quick reading of current throughput
- trend visibility over the current browser session
- a clear distinction between business/runtime metrics and platform health

### 9.3 Page structure

The page should be structured into clear sections.

Recommended sections:

- overview cards
- devkit activity
- latency charts
- runtime health
- HTTP/server health
- top failures
- top throughput

### 9.4 Overview cards

The top section should present high-signal summary cards, for example:

- total messaging activity
- total requester activity
- total notifier activity
- total queueing activity
- total job scheduling activity
- total orchestration activity
- total failures
- current requests served
- process uptime

These cards should be sourced primarily from the `overview` endpoint.

### 9.5 Charts and refresh behavior

Charts refresh bounded retained history at the selected interval. Keep the explicit Node/Run selection in every request. Separate non-additive series by run and shared-resource series by resource. Display partial coverage when page, byte, time, or series limits are reached.

### 9.6 Derived metrics

Additive totals combine the latest retained contribution from each selected run once. Duration means combine sums and counts. Ratios derive from compatible totals. Rates use compatible observations within one run and collection epoch, with a new baseline after a pause or clear. Missing values remain unavailable.

### 9.7 Restart and gap handling

The page must handle:

- application restarts
- missed polling intervals
- temporarily unavailable metrics endpoints

Expected behavior:

- restart detection resets rate baselines and preserves restored retained history
- transient polling failures do not wipe the whole dashboard
- the UI shows stale or delayed data state clearly when polling is interrupted

### 9.8 Separation of concerns

The application operations page should keep the metric families visually separated:

- devkit business/runtime metrics from `/bdk`
- process/runtime health from `/dotnet`
- HTTP/server health from `/aspnet`

The page may unify them in the overall layout, but it should not blur their meaning.

### 9.9 Acceptance criteria

1. When the application operations page loads, then it retrieves the overview snapshot and renders summary cards.
2. When polling continues successfully, then charts append new points without requiring a full page reload.
3. When `processStartedAtUtc` changes, then the UI starts a new chart series instead of continuing the old one.
4. When the metrics API is briefly unavailable, then the page keeps existing chart history and shows that live updates are temporarily stale.
5. When business/runtime failures increase, then the operations page surfaces them prominently in failure-focused cards or charts.
6. When runtime or HTTP pressure increases, then the platform sections reflect that change independently from devkit feature throughput.

---

## 10. Testing strategy

### 10.1 Metrics creation tests

Add unit and integration tests that verify:

- requester send, handle, failure, and duration metrics
- notifier publish, handler, failure, and duration metrics across sequential and concurrent execution modes
- queueing enqueue, handle, failure, and duration metrics
- job scheduling execute, failure, retry, and duration metrics
- orchestration behavior registration and activity metric emission for normal, signal, retry, and compensation flows
- backward compatibility of existing messaging and domain event metrics

Recommended metric verification mechanism:

- `MeterListener`

### 10.2 Metrics API tests

Add endpoint and snapshot service tests that verify:

- metric listener subscription and aggregation
- snapshot metadata population
- feature grouping of `bdk` metrics
- endpoint registration in `Presentation.Web`
- authorization behavior
- response shape stability
- `.NET` and `ASP.NET Core` snapshots changing in response to real workload

### 10.3 application operations page tests

Add UI and integration tests that verify:

- the application operations page loads and requests the metrics endpoints
- polling appends new points over time
- restart metadata resets derivative baselines while restored points retain their original timestamps
- temporary endpoint failures show a degraded live-state indication without breaking the page
- overview cards, feature charts, and platform charts render from realistic seeded snapshots

---

## 11. Documentation and examples

The feature should be documented as one complete capability with three connected areas: metric creation, metrics API exposure, and dashboard consumption.

### 11.1 Metrics creation docs

Update feature docs to explain:

- which metrics are emitted
- how to register the optional behaviors
- what counts as a failure
- what durations represent

### 11.2 Metrics API docs

Document:

- route structure
- endpoint purposes
- polling contract
- restart semantics
- separation between `bdk`, `.NET`, and `ASP.NET` metrics

### 11.3 application operations page docs and example application

Document the application operations page as:

- the reference consumer of the metrics API
- an example of client-side polling and chart assembly
- a practical guide for applications that want to build their own operations dashboards

Documentation examples and captures use a fictional ledger domain.

### 11.4 Example applications

At least one example application should demonstrate:

- registration of the new metrics behaviors
- OpenTelemetry metric export
- metrics endpoint registration in `Presentation.Web`
- dashboard consumption in an application

---

## 12. Out of scope for this specification revision

The following items are intentionally left out of the initial design:

- arbitrary query language over metrics
- tag-based filtering and grouping
- alert rule management
- Prometheus-specific endpoint design
- correlation joins between live runtime metrics and persisted business query data

---

## 13. Final decision summary

This specification establishes:

- behavior-driven metric creation for messaging, requester, notifier, queueing, job scheduling, and orchestrations
- read-only metrics endpoints inside `Presentation.Web`
- a application operations page as the reference dashboard consumer
- no new metrics web package
- separate endpoints for `bdk`, `.NET`, and `ASP.NET Core`
- provider-backed original-resolution history through bounded queries and a short cache
- explicit `bdk_requester_handle_*` support
- additive duration metrics to make dashboards materially more useful

The standard .NET Meter export and provider-backed dashboard views share the same recorded observations.

## Durable storage

[Metrics storage version 2](spec-common-metrics-storage.md) defines provider contracts beneath collection and aggregation. The in-memory default, EF SQL Server/PostgreSQL/SQLite implementation, and separate native LiteDB implementation share the same logical behavior. EF entities carry their own annotations, and the context interface requires two explicit sets without a metrics `OnModelCreating` call.

Default flush is ten seconds, retention is seven days from original observation, and indexed cleanup runs every five minutes. Preserve one-second graph samples and usage collection cadence. The existing pages query retained run contributions and original history through bounded provider seeks and a short cache. Process statistics and active work remain per-run observations.

## Node-aware durable API

The shared NodeRun descriptor supplies normalized logical NodeId, full process RunId, and bounded operational metadata. Metrics and Profiling resolve one descriptor; either feature works independently. There is no compatibility conversion for the preceding identity or metrics schema.

Snapshot responses contain `selection`, `snapshot`, and `coverage`. Filters use `nodeId`, optional full 32-character `runId`, or `allNodes=true`. Default selection resolves the serving logical node once; dashboard URLs then preserve it across tabs, refresh, and load-balanced requests. Exact-run membership is validated before measurement seeks.

App and HTTP additive totals use latest per-run checkpoints. Duration averages use sum/count, and maxima use maximum. Runtime snapshots and request concurrency are returned per run. Shared inventory and database allocation use resource ownership and appear once in every selection, even when only another node configured the resource. Unknown and incomplete inputs remain explicit.

All selected views, including local views, use bounded indexed queries. Refresh never collects feature tables, forces a flush, or overlays unflushed local totals. Original one-second points remain separate by run and pause epoch. Storage pause serves only previously cached stale selections or an unavailable response.

Dashboard switches require optional `WithBroadcastingControls()`. Commands target a fixed active registration snapshot and return per-process delivery outcomes. Global overrides are transient; new runs use startup settings. Code disables and scopes remain local and cannot be lifted by global resume. Control delivery does not require metrics-provider I/O.

Clear commits the application-wide generation fence before Broadcasting local resets. Every node, run, resource, and history is included regardless of current filters. A writer that missed notification resets before acknowledging the new generation. Clear preserves pause state and refuses storage-paused mutation. Existing authorization, same-origin validation, and action-header checks apply to every control POST.

## Dashboard history selection

Unqualified history requests keep the legacy response. A chart may specify `range=15m`, `1h`, `6h`, `24h` or `7d`, or supply `fromUtc` and `toUtc` together. `DashboardIncidentRange.Parse` rejects duplicate selectors, mixed forms, invalid precision, inverted ranges and durations longer than a week. UTC form fields and ISO timestamps with offsets normalize to millisecond UTC. Rolling requests end at the current whole second.

Use `nodeId` and an optional 32-digit hexadecimal `runId`, or `allNodes=true`. The response distinguishes independent owners. In a windowed chart, `ownerSeries[].fields` maps instrument names to arrays of `[unixMilliseconds, value]` pairs. A null value breaks the line. Time axes can differ between fields. The `coverage` object describes the resolved interval, resolution, last observation, stream counts, reasons, staleness and `complete`, `partial` or `empty` coverage. A paused store can only reuse the matching cached selection. Current checkpoints describe present state even when history is pinned.

An investigation URL always pins both bounds. Its origin is an allowlisted dashboard key. The server reconstructs the path from the registered page. The client cannot supply an arbitrary return URL. Existing dashboard authorization applies on each request.
