---
goal: 'Implement durable multi-type notifications with a shared outbox, SMTP delivery, and operator visibility'
version: '1.0'
date_created: '2026-03-26'
last_updated: '2026-12-01'
owner: 'bITdevKit maintainers'
status: 'Completed'
tags: ['feature', 'notifications', 'outbox', 'smtp', 'dashboard']
---

# Introduction

![Status: Completed](https://img.shields.io/badge/status-Completed-green)

Implement the agreed [Notifications specification](../docs/specs/spec-application-notifications.md) as one breaking feature change. Application owns admission, routing and worker orchestration. Infrastructure owns EF Core and LiteDB storage. Presentation owns the operator API and dashboard. Execute the tasks by their stated dependencies. Run project-level checks as targets become buildable and evaluate all phase checks at the integrated gate after TASK-011 updates the consumers.

## 1. Requirements & Constraints

- **REQ-001**: Expose `INotificationService<TMessage>.QueueAsync(TMessage message, NotificationQueueOptions options = null, CancellationToken cancellationToken = default)`, `GetStatusAsync(Guid messageId, CancellationToken cancellationToken = default)` and `CancelAsync(Guid messageId, CancellationToken cancellationToken = default)`. Return `Task<Result<NotificationReceipt>>`, `Task<Result<NotificationStatus>>` and `Task<Result>` respectively. Use `NotFoundError` when the ID is absent or belongs to a different message type. Submit one notification per call. Keep preferences and suppression in the caller, recurring schedules in Jobs, and templating in Application.Templating.
- **REQ-002**: Normalize supplied `NotBeforeUtc` and `ExpiresAtUtc` to UTC. Reject a deadline at or before `NotBeforeUtc` when both are supplied. Without a future `NotBeforeUtc`, make the item eligible at admission. Return `NotificationReceipt(MessageId, QueuedAtUtc)` after the payload and metadata commit independently of the caller's business transaction. Caller cancellation applies during admission. Preserve a confirmed receipt if signaling fails or the caller cancels afterward.
- **REQ-003**: Use a globally unique notification ID in each store. Preserve a supplied ID or generate one when omitted. While its row is retained, a repeat with the same type and equal submission content returns the original receipt. A different type or content returns `ConflictError`. Include the supplied schedule and deadline in the comparison. Compare stable serialized caller input and binary content, excluding generated values, host defaults, credentials and worker metadata. Recheck atomically on insert, including concurrent submissions and archived rows.
- **REQ-004**: Register one active `INotificationTransport<TMessage>` per type using a stable key and current payload version. Reject duplicate keys or CLR type registrations and missing transport or durable store registrations. Persist the destination in the payload. Resolve the current transport settings and credentials at delivery. Registering another type requires only its .NET message model, transport and registration. The initialized schema, worker and query models support it.
- **REQ-005**: Use one `INotificationOutboxStore` contract and schema per configured store. In EF Core, store metadata, the serialized payload and ordered binary parts on one row and project metadata for operational reads. In LiteDB, store metadata, payload and binary parts in separate collections under the same ID. Store the type key, payload version, submission fingerprint, queued time, deadline, next attempt time, state, claim token, lease deadline, attempt start, counters, completion time, archive time and safe outcome. Dashboard reads project metadata. Decode payloads only after the worker claims supported key/version pairs or during an authorized content request.
- **REQ-006**: Select bounded due batches in a single FIFO order by queued time and ID across supported types. On-demand signals request an ordinary sweep. Claim only when ready to deliver, using a fresh token and an atomic eligibility check. Condition renewal, attempt start and completion on the token and lease deadline. Keep transactions outside transport calls. Use database UTC for EF Core and the store's `TimeProvider` for LiteDB.
- **REQ-007**: Use one hosted `NotificationOutboxService` per host. Use the same delivery operation for interval and on-demand work. Immediate mode uses the bounded DevKit background work queue as a post-commit wake-up with configurable capacity and a default of 32 pending wake-ups. A full or unavailable wake-up queue leaves the durable item for periodic processing. Startup maintenance is opt-in. It uses the configured retention policy and gates wake-ups until it completes. Record processing outcomes, including failed queries and mixed batches, for the Services view.
- **REQ-008**: Execute one transport attempt per claim. Schedule only retryable failures, plus unknown outcomes with provider-scoped deduplication, through the shared retry policy. Base defaults are three total attempts, a 30-second per-attempt timeout, 30-second exponential retry base, 30-second sweep interval, five-minute lease and 100-row sweep limit. Expose host overrides. First and second retry delays are 30 and 60 seconds with defaults. Renew at one-third of the lease duration. Retain exhausted, permanent, partial and unresolved unknown outcomes for operator review. Persist an attempt start before calling the adapter. Recover a lease that expired before attempt start as pending. Treat a lease that expired after attempt start as unknown.
- **REQ-009**: Resolve the complete transition set defined below. Recheck token, deadline and eligibility at mutation. At or after `ExpiresAtUtc`, prevent new attempts and expire pending rows even during backoff. Preserve a result from an attempt that already started and retain partial or unknown outcomes for review. Keep an unsupported type/version visible and durable and exclude it from claim selection. Record a safe permanent failure for an unreadable payload with a supported version.
- **REQ-010**: Auto-archive eligible completed rows after a configured age from completion. Retain their outcome, receipt, metadata and payload. Make automatic purge opt-in with a separate age from archive time. Purge metadata and payload together. Keep pending, retryable, leased and unresolved rows available. Run bounded retention periodically and during optional startup cleanup.
- **REQ-011**: Provide `EmailMessage.Create()`, appendable To/Cc/Bcc, sender, reply-to, subject, headers, priority, optional notification ID, independent text and HTML bodies, `AddAttachment` and `AddInlineResource`. Build detached collections. Assign a stable Internet Message-ID at admission, persist it and set it on each MIME rebuild. Use MimeKit multipart alternatives when both bodies are present and `LinkedResources` for unique inline content IDs. Apply the same defaults and validation to builder and initializer submissions.
- **REQ-012**: Use MailKit request outcomes and an exclusive SMTP session per attempt. Default to required STARTTLS. Support implicit TLS and explicit plaintext development or trusted relay settings. Use certificate validation and support unauthenticated, password and host-provided OAuth2 authentication. Allow a configured envelope sender independent of visible From. Preserve confirmed acceptance across disconnect failure. Report partial acceptance with counts and prevent whole-message retry. Report relay handoff as acceptance. Delivery-status report collection is outside the agreed feature.
- **REQ-013**: Provide operator search, counts, detail, retry, resolution, archive and purge plus an opt-in, read-only Notifications dashboard. Use an opaque cursor over queued time and ID for bounded refresh and continuation. Filter by type, status, date range and archive state. Bound summary substring search by its date filter and use `ResultPaged<T>` for explicit searches with exact totals. Return safe summaries, status, attempt counts, timestamps and lease information. Include accepted and rejected counts for partial SMTP results.
- **REQ-014**: Apply the new API and outbox schema as a breaking change. Initialize a fresh EF Core `__Notifications_Outbox` table or LiteDB collections at cutover. Document optional draining of retained pending mail and backup of old history. Update all current registrations, handlers, fixtures and docs. Supply SMTP and fake SMTP. Demonstrate extension with test-only non-email types.
- **SEC-001**: Use a configured authenticated notification operator policy for every dashboard route, fragment and management action. Dashboard models omit recipients, bodies, attachments, raw provider errors and credentials. Protect any explicit content route separately. Transport logs and admission/delivery auditing exclude message content and secrets. Operator-action auditing is optional.
- **CON-001**: Use repo-resolved SDK and centrally pinned packages. Apply repository visibility and XML documentation rules with examples. Keep top-level build and test commands sequential. Reuse typed Results, DevKit serialization, `BackgroundWorkerService`, auditing, cursor patterns and dashboard components. Use xUnit, Shouldly and deterministic test interleaving.

- **CON-002**: Declare all notification EF Core mappings with annotations on the entity types and properties. Follow the existing notification and domain-event outbox entities. Use `[Table]`, `[Index]` with `nameof`, `[Key]`, `[ForeignKey]`, `[Required]`, `[MaxLength]` and `[ConcurrencyCheck]` as applicable. Register the annotated entities through the host context DbSets. Keep `OnModelCreating`, fluent mapping classes and migration generation out of this change.

Use the following state rules for `NotificationOutboxStore` mutations:

- **STATE-001**: Admit as `Pending` with `NextAttemptAtUtc` at the later of queue time and `NotBeforeUtc`. A claim sets `Leased`, a unique token and a deadline. Record attempt start under the current token after checking `ExpiresAtUtc`. Increment lifetime and current-cycle attempt counts at that write.
- **STATE-002**: Confirmed acceptance completes as `Accepted`. Confirmed partial acceptance completes as `PartiallyAccepted` with counts. Permanent or exhausted retryable failure becomes `Failed`. A retryable outcome with budget becomes `Pending` with updated `NextAttemptAtUtc`. Clear the lease on each committed outcome and retain the original disposition for review. Record any adapter-provided deduplication scope with the attempt start. For an unknown outcome, schedule a retry only if the adapter confirms deduplication against that scope, the budget remains, and the deadline permits another attempt. Recheck that scope before the retry starts to account for transport changes. With missing or incompatible scope, store `Unknown`.
- **STATE-003**: An expired lease without attempt start returns to `Pending` if within the delivery deadline and becomes `Expired` otherwise. An expired lease with attempt start follows the unknown-outcome rule. An expiry sweep transitions overdue pending rows to `Expired` without acquiring a transport lease.
- **STATE-004**: `CancelAsync` changes `Pending` to `Canceled` and returns success if already canceled. Other existing states return `ConflictError`. Explicit operator retry can requeue `Failed` or `Unknown` with time remaining and no live lease. Reset the retry-cycle counter and retain the lifetime count. Explain possible duplicate delivery for a manual retry of an unknown outcome.
- **STATE-005**: `ResolveAsync(id, disposition)` accepts `ConfirmedAccepted` or `ClosedWithoutResend` for a held `Failed`, `Unknown` or `PartiallyAccepted` item. Record the disposition, preserve the original outcome and set completion time. A resolution never enqueues delivery. Archive accepted, canceled, expired and resolved rows. Purge archived rows only. Include timestamps at the matching write and return a conflict on changed state.

## 2. Implementation Steps

### Implementation Phase 1

- GOAL-001. Define the typed application boundary, delivery protocol and state rules.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-001 | In `src/Application.Notifications/INotificationService.cs`, define the three REQ-001 methods. Add `NotificationQueueOptions.cs` and `Models/NotificationReceipt.cs`, `Models/NotificationStatus.cs`, and `Models/NotificationDeliveryState.cs`. Add `INotificationTransport.cs` with `SendAsync(TMessage message, NotificationDeliveryContext context, CancellationToken cancellationToken)` returning a typed `NotificationDeliveryOutcome` with disposition, safe failure category and optional accepted/rejected counts. Include the stable ID and attempt number in the context. | Yes | 2026-12-01 |
| TASK-002 | Depends on TASK-001. Define `src/Application.Notifications/Provider/INotificationOutboxStore.cs` around `AdmitAsync`, `GetStatusAsync`, `SelectDueAsync`, `TryClaimAsync`, `LoadPayloadAsync`, `TryStartAttemptAsync`, `RenewAsync`, `CompleteAsync`, `RecoverExpiredClaimsAsync`, `ExpireAsync`, `CancelAsync`, `RetryAsync`, `ResolveAsync`, `ArchiveAsync`, `PurgeAsync`, `SearchAsync` and `GetStatsAsync`. Add `Outbox/NotificationOutboxRecord.cs` and `Outbox/NotificationOutboxPolicy.cs` for the shared records and transition rules. Define batched maintenance shapes that return counts and use a caller-supplied bound. | Yes | 2026-12-01 |
| TASK-003 | Depends on TASK-002. In `src/Application.Notifications/Builder/NotificationServiceBuilder.cs` and `Builder/ServiceCollectionExtensions.cs`, implement `AddNotifications` and `AddTransport<TMessage,TTransport>`. Use a `NotificationTypeRegistry` keyed by type and persisted key/version, a shared `NotificationService<TMessage>` for admission, status and cancellation, and validated `NotificationServiceOptions` for timeouts, retries and retention. Use DevKit serialization and persist the fingerprint before generated defaults change the snapshot. Record admission and delivery audit metadata through existing behaviors. | Yes | 2026-12-01 |

Phase check. Application contract tests cover unique type bindings, admission validation, typed status and cancellation results, and one attempt per policy decision. A scripted transport receives no calls during queue admission.

### Implementation Phase 2

- GOAL-002. Provide the same durable store semantics on EF Core and LiteDB.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-004 | Depends on TASK-002 and TASK-003. In `src/Infrastructure.EntityFramework/Notifications/`, expose one `NotificationOutboxEntity` through `INotificationOutboxContext` and use `EntityFrameworkNotificationOutboxStore.cs`. Embed the payload and packed binary parts on the entity using the `NotificationOutboxContent` complex type. Declare the primary key and FIFO, lease deadline and history indexes with entity annotations per CON-002. Use UTC scalar timestamps that translate on SQL Server, PostgreSQL and SQLite. Obtain UTC from the database for lease-sensitive predicates and use conditional affected-row checks. Implement every store operation, including inserting the metadata and content in one row, handling duplicates after an insert collision and projecting only metadata for operational reads. Wire `WithEntityFrameworkOutbox<TContext>` in `NotificationOutboxRegistrationExtensions.cs`. | Yes | 2026-12-01 |
| TASK-005 | Depends on TASK-002 and TASK-003. In `src/Infrastructure.LiteDB/Notifications/`, add `LiteDbNotificationOutboxStore.cs`, reshape `LiteDbNotificationRecord.cs` to hold common metadata and register separate payload and binary collections within the same database in `LiteDbNotificationBuilderExtensions.cs`. Initialize native due, expired-lease and history indexes during setup. Use `LiteDbFeatureDatabase.ExecuteAsync` for atomic mutations and bounded native filtering before materialization. Implement every store operation with the same result and transition semantics. Wire `WithLiteDbOutbox`. | Yes | 2026-12-01 |

Phase check. Both providers pass the same contract tests for retained duplicate IDs, type/version filtering, cancellation races, token fencing, scheduled work, expiration, archive, purge, counts and cursor paging.

### Implementation Phase 3

- GOAL-003. Deliver all message types through the shared worker and implement SMTP transport.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-006 | Depends on TASK-003 through TASK-005. Replace `src/Application.Notifications/Outbox/OutboxNotificationEmailService.cs` with `NotificationOutboxService.cs`. Register the hosted instance and its wake API with `AddBackgroundWorker<TWorker,TApi>`. Implement startup retention, periodic and on-demand sweeps, bounded recovery and expiry scans, just-in-time claims, lease renewal, one adapter invocation and typed batch results. Isolate attempts in fresh scopes. Remove old email workers, wake queues and the public send options after consumers move. | Yes | 2026-12-01 |
| TASK-007 | Depends on TASK-001 and TASK-003. Update `src/Application.Notifications/EmailNotificationMessage.cs`, add `EmailMessageBuilder.cs`, and replace `NotificationEmailService.cs` with `SmtpNotificationTransport.cs`. Add `AddEmail` in `Builder/ServiceCollectionExtensions.cs` using the common transport registration. Compose MIME with `BodyBuilder.TextBody`, `HtmlBody`, `LinkedResources` and attachments. Use the persisted Internet Message-ID and protect structured fields from overrides through custom headers. Validate the envelope after applying sender defaults at admission. | Yes | 2026-12-01 |
| TASK-008 | Depends on TASK-007. In `src/Application.Notifications/SmtpSettings.cs`, implement explicit required STARTTLS, implicit TLS and explicit plaintext. Keep certificate validation and remove the certificate-skip flag. Add a host access-token provider for OAuth2 and support password and unauthenticated modes. Set the optional SMTP envelope sender through MailKit `SmtpSendRequest`, consume `SendResult`, classify definite SMTP rejections and preserve confirmed acceptance through disconnect. Update `FakeSmtpClient.cs` to exercise the same outcomes. | Yes | 2026-12-01 |

Phase check. One hosted service handles a mixed backlog after restart. Exactly one registered adapter handles each claim. MIME and scripted SMTP tests cover multipart structure, TLS configuration, OAuth2, envelope sender, stable IDs and partial or unknown outcomes.

### Implementation Phase 4

- GOAL-004. Expose the operational API and read-only dashboard, and migrate repository consumers.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-009 | Depends on TASK-004 and TASK-005. In `src/Presentation.Web.Notifications/`, replace `NotificationEmailEndpoints.cs` and its options/models with `NotificationOutboxEndpoints.cs` and shared projections under `Models/`. Use `/_bdk/api/notifications` for search, `/stats`, `/{id:guid}`, `/{id:guid}/retry`, `/{id:guid}/resolve`, `/{id:guid}/archive` and bounded purge. Wire `AddNotificationOutboxEndpoints` in `ServiceCollectionExtensions.cs`. Apply the configured operator policy and map Results to HTTP problem details. Use the same store operations in both providers. | Yes | 2026-12-01 |
| TASK-010 | Depends on TASK-009. In `src/Presentation.Web.Notifications/Dashboard/`, add `DashboardEndpoints.cs`, `DashboardPageProvider.cs` and RazorSlice pages `Pages/Index.cshtml` and `Pages/Data.cshtml`. Update `Presentation.Web.Notifications.csproj` to compile RazorSlices using `src/Presentation.Web.Queueing/Presentation.Web.Queueing.csproj` as the reference. Map `/notifications`, `/notifications/data` and `/notifications/{id:guid}` in the dashboard group. Follow the Queueing dashboard pattern for refresh, filters and bounded continuation. Use metadata-only projections, explicitly apply the operator policy to each route, and expose distinct empty, unavailable and error states. | Yes | 2026-12-01 |
| TASK-011 | Depends on TASK-004, TASK-006, TASK-008 and TASK-009. Update the existing DoFiesta Notifications registration, `CoreDbContext`, affected callers and integration fixtures to the new contracts. Exercise the annotated notification tables through the sample's existing `EnsureCreated` path. Replace obsolete email-only tests and remove old registrations, context, store, endpoint and worker types, including `src/Infrastructure.LiteDB/Notifications/LiteDbNotificationEmailOutboxWorker.cs`, after checking their references. | Yes | 2026-12-01 |

Phase check. The solution builds with updated hosts. Authorized dashboard users can browse mixed types with bounded paging. Unauthorized users receive the configured challenge or forbid result and no payload bytes or recipient fields are returned.

### Implementation Phase 5

- GOAL-005. Verify the complete behavior, benchmark EF Core and document setup and cutover.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-012 | Depends on TASK-006, TASK-008, TASK-010 and TASK-011. Implement TEST-001 through TEST-005 and the EF Core benchmark in `benchmarks/Application.Benchmarks/NotificationOutboxQualification.cs`. Add a `--notification-outbox-qualification` entry in `benchmarks/Application.Benchmarks/Program.cs`. Use SQL Server and the repository's existing Testcontainers fixture conventions. Run TEST-006 followed by TEST-007 and capture the benchmark evidence and environment in the execution handoff. | Yes | 2026-12-01 |
| TASK-013 | Depends on TASK-011 and TASK-012. Update `docs/features-notifications.md` and the Notifications section of `docs/features-infrastructure-litedb.md`. Describe startup, fluent construction, custom transport registration, scheduling and status, limits, authorization, retention and fresh-schema cutover. Verify the fictional quickstart registrations through host tests. | Yes | 2026-12-01 |

Phase check. Required behavioral suites and the EF Core qualification pass. Published examples match the implemented API. Execution evidence identifies any unavailable environment explicitly.

## 3. Alternatives

- **ALT-001**: Use the existing Queueing broker end to end. Its single-consumer and renewable-lease patterns guide this work. The notification worker owns delivery-specific outcomes and the metadata-only history required by the operator view.
- **ALT-002**: Create a store and worker per message type. The stable type key and version allow one indexed outbox for all registered types.
- **ALT-003**: Send inline or retry inside SMTP. The agreed outbox commits every submission and owns the retry budget. This keeps ambiguous and partial transport outcomes visible for recovery.

## 4. Dependencies

- **DEP-001**: `.NET` SDK from `global.json`, MailKit/MimeKit and EF Core/LiteDB packages from `Directory.Packages.props`.
- **DEP-002**: `src/Common.Utilities/Hosting/BackgroundWorkerService.cs`, `BackgroundWorkerServiceCollectionExtensions.cs` and `BackgroundWorkerService.WorkQueue.cs` provide hosting, wake admission and work history.
- **DEP-003**: EF Core `ExecuteUpdateAsync`, explicit transactions and LiteDB `src/Infrastructure.LiteDB/Durable/LiteDbFeatureDatabase.cs` provide conditional persistence and native transactions. Use existing SQL Server Testcontainers conventions for integration and qualification.
- **DEP-004**: DevKit Results, serialization, auditing, endpoint mappings and dashboard RazorSlice helpers provide cross-cutting behavior.

## 5. Files

- **FILE-001**: `src/Application.Notifications/` owns the typed API, options, registry, builder, transport, outbox records and worker files named in TASK-001 through TASK-008.
- **FILE-002**: `src/Infrastructure.EntityFramework/Notifications/` and `src/Infrastructure.LiteDB/Notifications/` own schema, storage, registration, claim and query paths.
- **FILE-003**: `src/Presentation.Web.Notifications/` owns operational endpoints, query projections and dashboard pages.
- **FILE-004**: `examples/DoFiesta/DoFiesta.Presentation.Web.Server/Program.cs`, `examples/DoFiesta/DoFiesta.Infrastructure/Modules/Core/EntityFramework/CoreDbContext.cs` and the Notifications callers in `examples/DoFiesta/DoFiesta.Application/Modules/Core/`.
- **FILE-005**: `tests/Application.UnitTests/Notifications/`, `tests/Infrastructure.UnitTests/Notifications/`, `tests/Infrastructure.IntegrationTests/LiteDB/Durable/`, `tests/Infrastructure.IntegrationTests/EntityFramework/`, `tests/Presentation.UnitTests/Web/Notifications/` and `benchmarks/Application.Benchmarks/`.
- **FILE-006**: `docs/features-notifications.md` and `docs/features-infrastructure-litedb.md`.

## 6. Testing

- **TEST-001**: Add `NotificationServiceTests` and `NotificationTypeRegistryTests` in Application.UnitTests for typed API, defaults, unsupported registrations, commit-before-receipt, cancellation around commit, duplicate identity and wake-up failure. Check same-ID resubmission returns the original receipt on both providers, including contention and after archiving.
- **TEST-002**: Run common provider contract cases against relational EF Core and LiteDB. Verify EF Core builds one outbox table with the primary key, concurrency token and indexes from the annotated entity. Check that metadata queries omit content columns and that binary parts round-trip in order. Exercise restart with queued email and then registered print against the same schema, unsupported keys and versions, malformed supported payloads, future due time, expiry, cancellation racing a claim, token loss and recovery before and after attempt start.
- **TEST-003**: Add `NotificationOutboxWorkerTests` for interval and on-demand FIFO, startup retention ordering, bounded wake queue, retry delays and budget, unknown outcome handling, guarded operator transitions and archiving before opt-in purge. Use a controllable clock and synchronization barriers.
- **TEST-004**: Extend existing SMTP and fake-SMTP tests to assert MIME trees, To/Cc/Bcc and Reply-To mapping, stable Internet Message-ID, inline resources, explicit TLS and certificate behavior, OAuth2, envelope sender, all/partial/no acceptance and post-acceptance disconnect failure. Verify addresses and authentication data are absent from operational projections.
- **TEST-005**: Update endpoint and RazorSlice tests for policy enforcement, metadata-only responses, result mapping and stable type-filtered cursor navigation. Exercise empty, unavailable and faulted reads. Verify partial accepted/rejected counts without addresses.
- **TEST-006**: Run `dotnet restore bITdevKit.slnx` followed by `dotnet build bITdevKit.slnx --no-restore`. Run the notification-filtered Application.UnitTests, Infrastructure.UnitTests, Infrastructure.IntegrationTests and Presentation.UnitTests projects sequentially. Run the existing `OutboxHostingTests`, `OperationalSearchSqliteTests` and `LiteDbDeliveryRegressionTests` along with the updated Application.IntegrationTests SMTP fixtures when their external prerequisites are available.
- **TEST-007**: Run `dotnet run -c Release --project benchmarks/Application.Benchmarks -- --notification-outbox-qualification`. Seed 1,000 queued messages across email, test SMS and test print plus 100,000 retained records. Run two workers, scripted transports, an overlapping retention pass and cursor reads, with delayed retries and expired leases in the seed. Verify one winner per claim, stale-token rejection, restart recovery and bounded metadata reads. Record database plans and calls, claim latency and drain rate. Run LiteDB correctness suites on a single process per file.

## 7. Risks & Assumptions

- **RISK-001**: The process can lose the response to a transport call. The claim start record and provider-scoped deduplication determine recovery. An Internet Message-ID is a correlation identifier.
- **RISK-002**: FIFO orders eligible selection. Concurrent delivery completion can occur in a different order. Check scan plans under mixed type/version registrations, delayed retries and large history.
- **RISK-003**: Large payloads may dominate store writes or provider limits. Keep payload I/O off list and claim queries and exercise attached content in correctness and load tests.
- **RISK-004**: An unavailable type/version holds old work. Explicit registry lookup and metadata visibility preserve the row until a capable worker can handle it.
- **ASSUMPTION-001**: STATE-004 and STATE-005 choose concrete operator transitions where the spec leaves the details open. A manual retry of an unknown outcome is an explicit operator action, with possible duplicate delivery. Whole-message retry of partial acceptance is prohibited.
- **ASSUMPTION-002**: REQ-008 chooses initial timeout, batch, interval, lease and backoff defaults for a repeatable starting configuration. Archive age comes from the host configuration. Opt-in purge uses a separate host-configured age.
- **ASSUMPTION-003**: SQL Server is the EF Core benchmark engine. PostgreSQL and SQLite still require portable store queries. Use the repository SDK, installed providers and fixture prerequisites when establishing evidence.

## Verification results

### Original outbox schema

- The solution restored and built using the repository SDK. The final build skipped regeneration of the sample OpenAPI assets.
- The focused runs passed 38 tests, including the shared SQLite and LiteDB outbox cases, hosted worker timeouts and lease renewal, scripted SMTP, authorization, and audit handoff.
- The Release SQL Server qualification used two hosted workers and a fresh database on a local SQL Server 2022 instance. It drained 1,000 email, print, and SMS notifications with 100,000 retained rows in 28.29 seconds, or 35.3 notifications per second. It tracked 1,089 attempts and rejected an obsolete lease token. The run issued 12,900 SQL commands during the drain. Database reads measured 5.25 ms at p95 and conditional updates measured 16.23 ms at p95.
- The SQL Server FIFO query plan used the due-time index `IX_NotificationOutbox_ArchivedAt_State_NextAttemptAt` before sorting eligible rows. The benchmark writes that plan to `BenchmarkDotNet.Artifacts/notification-outbox-fifo.sqlplan`. LiteDB was verified through correctness tests.

### Embedded content in one EF Core table

- All 14 shared outbox integration tests passed. The SQLite schema test verified the embedded complex type, ordered binary parts and metadata-only SQL projections. The sample infrastructure and Release benchmark builds passed.
- The Release SQL Server qualification drained 1,000 notifications with 100,000 retained rows in 29.01 seconds using two workers. It tracked 1,085 attempts and issued 11,754 SQL commands during the drain.

## 8. Related Specifications / Further Reading

- [Notifications modernization specification](../docs/specs/spec-application-notifications.md)
- [Current Notifications guide](../docs/features-notifications.md)
- [Background workers](../docs/common-utilities.md#background-workers)
- [DevKit Queueing](../docs/features-queueing.md)
- [LiteDB provider guide](../docs/features-infrastructure-litedb.md)
- [EF Core conditional updates](https://learn.microsoft.com/en-us/ef/core/saving/execute-insert-update-delete#concurrency-control-and-rows-affected)
- [MailKit SMTP send requests](https://mimekit.net/docs/html/T_MailKit_Net_Smtp_SmtpSendRequest.htm)
