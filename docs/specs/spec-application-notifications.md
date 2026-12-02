---
created: 2026-12-01
status: draft
---

# Notifications modernization

Persist every notification before delivery. Mail, Teams, SMS and other message types share one outbox, worker and operator view, with one configured transport per type. Applications supply message content. Template rendering belongs to the [Application.Templating design](spec-application-templating.md).

Ship this as a breaking change. Adopt the new application and operational contracts and a fresh notification outbox schema together.

## Before the modernization

- The first notifications commit, `ae903d910`, introduced a generic `INotificationService<TMessage>` and registered a service only for the email type. The original `INotificationMessage` required only an ID, but `AddNotificationService<TMessage>` binds SMTP options and registers a service only when `TMessage` is `EmailMessage`. An application can implement and register its own closed service, with its own transport and queueing. [Message contract](../../src/Application.Notifications/INotificationMessage.cs)
- `INotificationService<EmailMessage>.SendAsync` changes behavior with host configuration. It sends directly without an outbox, queues by default with one, and can persist and send inline with `SendImmediately`. `QueueAsync` logs a warning and returns success when the outbox is missing. Both methods return `Result`.
- The built-in in-memory, EF Core and LiteDB stores accept `EmailMessage`. EF Core and LiteDB implement `INotificationEmailOutboxService`, whose search method already returns `ResultPaged<NotificationEmailInfo>`. The web package exposes email search, stats, details and maintenance endpoints. The Services dashboard reports worker health.
- `OutboxNotificationEmailService` already uses `BackgroundWorkerService` for polling and optional startup cleanup. Immediate delivery goes through `OutboxNotificationEmailQueue`. Its `Action<string>` delegate invokes `ProcessAsync` without awaiting it, so the queue can start another invocation while delivery is still running.

## Reliability fixes to prioritize

- **An accepted email can be sent again.** The SMTP retry block includes `DisconnectAsync`, so a disconnect failure can retry a successful `SendAsync`. The retry also uses the same stateful client that other requests and the worker use. Give each attempt an exclusive session, honor the per-attempt timeout, and preserve the confirmed SMTP outcome if disconnect fails. Keep cancellation of admission with the caller and cancellation of delivery with the worker. Exercise timeouts where the canceled SMTP call takes time to unwind, since the handler can report a timeout while that call is still in flight. [Timeout handler](../../src/Common.Utilities/Resiliancy/TimeoutHandler.cs#L163)
- **Two paths can send the same outbox row.** Legacy `SendImmediately` writes a pending row and sends without claiming it first. EF Core also leases a whole batch before serial delivery, so later rows can expire while waiting. Remove the inline outbox path and require a current claim before any persisted email goes to SMTP. Use the existing LiteDB worker as the reference for claiming just before send and renewing the claim during delivery. Check the original claim token on renewal and completion, including when the same worker has acquired a replacement claim.
- **EF Core startup purge uses a delivery query.** It passes `int.MaxValue` to pending selection, whose candidate limit multiplies by four. The claim query also marks selected rows `Locked` before `PurgeProcessedOnStartup` tests whether they are pending. Use bounded maintenance queries against the stored state, with explicit rules for processed rows and live leases.
- **Maintenance can interfere with delivery.** The HTTP retry and archive handlers check status before a separate write. LiteDB's write can clear a live claim, and the EF Core purge query can select live claims. Automatic archiving can also pick up an old failed row that still has attempts left. Check eligibility at the write in both providers, preserve retryable rows during automatic cleanup, and use the same age rules for sent and archived rows.

## Proposed caller API

Keep `INotificationService<TMessage>` as the typed entry point. Submit every message through `QueueAsync(message, cancellationToken)`. Remove the public direct-send path and `NotificationSendOptions`. Immediate processing means waking the worker after the outbox commit.

The calling application applies recipient preferences and business rules before submission. Submit one notification per `QueueAsync` call.

- `QueueAsync` returns `Result<NotificationReceipt>` with the message ID and queued time once the outbox commits. A missing or unavailable store returns a typed failure. Provider acceptance and subsequent delivery failures are recorded by the worker and available through the outbox queries.
- `GetStatusAsync(messageId)` returns `Result<NotificationStatus>` with the current state, timestamps, attempt count, next eligible attempt time and a safe failure category when applicable. Return `NotFoundError` for a missing ID. The status contains delivery metadata only.
- Accept an optional `NotBeforeUtc` on `QueueAsync`. Commit the message immediately and make its first attempt eligible at that time. Keep FIFO order among eligible messages. Use DevKit Jobs to enqueue notifications on recurring schedules. [Jobs](../features-jobs.md)
- `CancelAsync(messageId)` atomically stops a pending or scheduled delivery. Mark the message `Canceled`, or hold it as `Unknown` if the worker scheduled an automatic retry after an uncertain attempt. If a worker holds a live lease, return `ConflictError`.
- Accept an optional `ExpiresAtUtc` on `QueueAsync`. Require the deadline to be later than `NotBeforeUtc` when both are supplied. When a pending or retryable message reaches its deadline, mark it `Expired` and retain that outcome. An attempt that already started can finish. Retain partial or unknown outcomes for operator review.
- While the original row is retained, resubmitting its ID with the same type and content returns the original receipt without creating another delivery. Reusing the ID with a different type or content returns `ConflictError`. Apply this rule atomically in both stores, including concurrent submissions.
- Apply message-type defaults and validation before storage. For email, apply the configured sender default before validating the envelope. Use the supplied message ID or generate one for the submission. Reuse existing DevKit errors for validation, duplicate IDs and storage failures. Caller cancellation applies during admission. Once the store confirms the commit, preserve the successful receipt even if the worker signal fails.
- Return `Result<T>` for receipts, detail lookups, stats and cursor pages. Use `ResultPaged<T>` for searches that request an exact total and `Result` for state transitions. Have the store report missing rows and state or concurrency conflicts at the point of mutation. Map those results to the web responses with the existing Result and Problem Details helpers.

### One transport per message type

Register each type under a stable key such as `email`, `teams` or `sms`, with exactly one `INotificationTransport<TMessage>`. Resolve stored messages through this registration. All delivery attempts for a given type use its configured adapter. Validate unique keys and transport registrations at startup.

To add a channel, supply the message model, transport and registration. The transport owns its provider settings, request mapping and provider call. The outbox stores the typed message and runs the same delivery, retry and lease logic for every registered type. Adapters report acceptance, partial acceptance, retryable failure, permanent failure or unknown outcome. Acceptance records the handoff to the configured provider, such as SMTP accepting an email. Pass a stable message ID on every attempt so adapters can use provider-side idempotency where available.

Email can carry recipients and attachments, SMS a number and text, and print a printer and a document. Use DevKit serialization by default, with a registered payload version for each type. Supply SMTP and fake SMTP and prove the extension point with test-only non-email transports sharing the same store and worker.

### Build an email

Add `EmailMessage.Create()` as a fluent entry point for composing an `EmailMessage`. `To`, `Cc` and `Bcc` append recipients across calls. `TextBody` and `HtmlBody` set independent fields. Callers supply plain text, HTML, or both. Replace the single `Body` and `IsHtml` pair. When both forms are present, let MimeKit build `multipart/alternative` with the supplied text fallback. Provide optional methods for sender, reply-to, headers, priority and the notification ID. [MimeKit body construction](https://mimekit.net/docs/html/M_MimeKit_BodyBuilder_ToMessageBody.htm)

Use `AddAttachment(...)` for downloadable files and `AddInlineResource(...)` for HTML resources referenced by `cid:` URLs. Keep the collections separate. Require a unique content ID per inline resource within the message and use MimeKit's `LinkedResources` for the HTML body. [MimeKit body construction](https://mimekit.net/docs/html/M_MimeKit_BodyBuilder_ToMessageBody.htm)

Assign an Internet `Message-ID` at queue admission and persist it with the email. Set that value on every MIME message built for the queued email, including after a worker restart. Use the ID to correlate SMTP messages. Compare caller-supplied content for duplicate admission without including the generated Internet `Message-ID`.

`Build()` returns a message with its own recipient, header and attachment collections. `QueueAsync` applies sender defaults and returns the same typed validation errors for messages built fluently or with an object initializer.

```csharp
var message = EmailMessage.Create()
    .To(customerEmail)
    .Subject("Your reservation is confirmed")
    .TextBody("Your reservation is ready.")
    .Build();

var result = await notifications.QueueAsync(message, cancellationToken);

return result.Map(receipt => receipt.MessageId);
```

## Setup and delivery

Register one durable outbox for all configured types. Select EF Core or LiteDB once and add the built-in email transport, custom transports, or both. For EF Core, expose the annotated notification entities through the application context DbSets. Reuse LiteDB's existing database registration and deployment rules. [LiteDB Infrastructure guide](../features-infrastructure-litedb.md)

Example of the proposed EF Core registration:

```csharp
builder.Services.AddNotifications(builder.Configuration, notifications => notifications
    .WithEntityFrameworkOutbox<ReservationsDbContext>()
    .AddEmail(email => email.WithSmtpClient())
    .AddTransport<TeamsMessage, TeamsTransport>("teams")
    .AddTransport<SmsMessage, SmsTransport>("sms"));
```

In this example, the application provides the Teams and SMS types and adapters. Resolve shared outbox options once at startup and use them for admission and the worker. Bind transport settings separately for each configured type, apply fluent overrides and validate the effective settings. Configure per-attempt transport timeouts separately from the shared outbox retry policy. [EF Core registration](../../src/Infrastructure.EntityFramework/Notifications/NotificationOutboxRegistrationExtensions.cs)

Persist the intended destination with the message. At delivery time, use the transport's current connection settings and credentials.

Replace the SMTP `UseSsl` flag with explicit connection modes. Default to required STARTTLS. Support implicit TLS for endpoints that expect encryption on connect. Keep certificate validation enabled. Allow plaintext only as an explicit setting for development or a trusted relay. [MailKit TLS modes](https://mimekit.net/docs/html/T_MailKit_Security_SecureSocketOptions.htm)

Support unauthenticated relays, username/password and OAuth2. For OAuth2, the host supplies an access-token provider that handles token acquisition and refresh. The SMTP adapter obtains a token for authentication and keeps credentials and tokens out of the outbox and logs. [MailKit authentication guide](https://mimekit.net/docs/html/Frequently-Asked-Questions.htm)

Allow the host to set an optional SMTP envelope sender for bounce routing. Apply it to the send request and preserve the visible `From` address. Use MailKit's default envelope sender resolution when the setting is omitted. [MailKit SMTP send request](https://mimekit.net/docs/html/T_MailKit_Net_Smtp_SmtpSendRequest.htm)

Use the SMTP request's recipient rejection handling and read MailKit's `SendResult`. After confirmed SMTP acceptance for only some recipients, record a partial outcome with accepted and rejected counts. Hold the row for operator review. The normal retry operation must reject a whole-message resend of a partially accepted email. Expose counts as delivery metadata and keep addresses out of the dashboard. [MailKit recipient handling](https://mimekit.net/docs/html/M_MailKit_Net_Smtp_ISmtpSendRequest_OnRecipientNotAccepted.htm), [MailKit SendResult](https://mimekit.net/docs/html/T_MailKit_SendResult.htm)

Report SMTP acceptance as a handoff to the relay. Consider SMTP delivery-status requests when a workflow has a compatible relay and a receiver that can correlate reports with stored messages. [MailKit delivery-status requests](https://mimekit.net/docs/html/M_MailKit_Net_Smtp_ISmtpSendRequest_GetDeliveryStatusNotifications.htm)

Hosts opt into notification auditing with `.WithAuditing()`. The call selects both admission and delivery, and hosts can select either independently. Record the type key, message ID, and outcome through DevKit Auditing. A worker can stop after a transport accepts a message and before the outcome is stored. Retain the row for recovery and distinguish an unknown outcome from a confirmed rejection.

Audit rejected admissions with safe reason codes. Record matching replays as `Duplicate` and conflicting ID reuse as `Rejected`. Keep the original admission as the cause of delivery. Audit each started attempt with the lifetime attempt number and the worker's committed outbox state. Record `NotCommitted` when lease loss prevents the outcome write. Continue delivery and emit `AuditHandoffUnavailable` if the worker cannot restore a stored causal link.

When a worker recovers an expired lease for a started attempt, only the worker that commits the recovery records `notifications.recover-delivery`. The recovery entry uses the original admission link, correlation ID, and attempt number. Record uncertain delivery and lease loss as completed audit observations with the delivery state in `notification.outcome`.

Persist the application correlation ID with the notification regardless of audit settings. Capture the ambient DevKit ID at admission, or generate one when none is available. Use the stored ID for the ambient and logging scopes of each delivery attempt. Duplicate admissions keep the original correlation ID.

`QueueAsync` commits to the notification store independently of the caller's business transaction. The durability guarantee starts at that outbox commit. [EF Core storage provider](../../src/Infrastructure.EntityFramework/Notifications/EntityFrameworkNotificationOutboxStore.cs)

## Outbox storage and cutover

Use the in-memory outbox by default. It shares the outbox state transitions with the database providers, and each new host starts with an empty store. Configuring a database provider replaces the in-memory store.

Replace `INotificationStorageProvider` with one `INotificationOutboxStore` for admission, bounded selection, claim, renewal and completion. EF Core and LiteDB each implement the shared store. Within a deployment, all message types use the same physical set of tables or collections. Store a common record with the message ID, type key, payload version, state, attempt count, `NextAttemptAt`, optional `ExpiresAtUtc`, claim token and expiry, timestamps and a safe diagnostic. Keep row metadata compact, with an optional operator summary supplied by the type registration. In EF Core, embed the `NotificationOutboxContent` complex type on the entity. Store the opaque payload and ordered binary parts in dedicated columns on the same `__Notifications_Outbox` row. In LiteDB, keep the metadata, payload and binary parts in separate collections under the same ID. Use UTC `DateTimeOffset` timestamps in the outbox and delivery APIs. Providers store UTC epoch milliseconds for indexed comparisons. Commit metadata and content together before returning a receipt. Load payloads by ID for claimed deliveries and authorized content requests. [EF Core query projections](https://learn.microsoft.com/en-us/ef/core/performance/efficient-querying#project-only-properties-you-need)

Each worker selects rows only for the type keys and payload versions it can handle. Keep registrations explicit so a stored payload resolves to a registered .NET type through the registry. A row whose registration is missing stays durable and visible by type key, and becomes selectable when a worker with that registration starts. A payload that fails to deserialize for a supported version stays available for inspection with a safe error. These cases leave other rows eligible for delivery.

Adding a type is a registration change. For example, `AddTransport<PrintMessage, PrintTransport>("print")` adds print jobs to the initialized outbox with zero database schema changes. The worker looks up the persisted `print` key and invokes the registered transport. Keep persisted keys stable when renaming .NET types or moving them between assemblies.

### Locks and leases

- Select a bounded batch of due IDs for supported types and versions. Use one FIFO order across types by queued time and ID. Initialize `NextAttemptAt` from `NotBeforeUtc` when supplied and use it to control eligibility for the first attempt and delayed retries. Competing workers claim in that order where possible, and finish independently. Scan expired leases separately in bounded batches so recovery gets time even when new work is arriving continuously.
- Claim an ID when a delivery slot is ready. Atomically recheck eligibility and assign a new lease token and expiry. In EF Core, use a conditional update and confirm that it affected one row. In LiteDB, compare and update within one native transaction. A competing claim that wins first is a normal outcome. [EF Core concurrency and rows affected](https://learn.microsoft.com/en-us/ef/core/saving/execute-insert-update-delete#concurrency-control-and-rows-affected), [LiteDB command transactions](../../src/Infrastructure.LiteDB/Durable/LiteDbFeatureDatabase.cs#L47)
- Commit the claim and record the attempt start before calling the transport. Renew the lease while delivery is active. Condition renewal and completion on the original token and an unexpired lease. Request cancellation of the send if renewal loses ownership. Use database UTC for expiry comparisons across relational workers and the store's `TimeProvider` for LiteDB. Keep database transactions scoped to storage operations so provider latency holds no database locks.
- Check the delivery deadline when recording the start of each attempt, including retries. Expire due rows in bounded batches so a delayed retry can reach `Expired` even before it becomes eligible for another attempt. Preserve any unknown outcome from an attempt that already started.
- Apply the same live-lease check to cancellation, retry, archive and purge. When cancellation races a claim, one transition wins. Recheck eligibility in each bounded maintenance write and remove metadata and payload in the same transaction when purging. Retain the delivery outcome when recording an archive timestamp.

### Retention

Archive eligible completed notifications automatically after a configurable age measured from completion. Archiving retains the existing outcome, metadata, payload and same-ID receipt behavior. A separate, opt-in purge age is measured from the archive timestamp. Once an archived row reaches that age, delete its metadata and payload together. Keep pending, retryable, leased and unresolved rows available until their delivery or review is complete. Run retention periodically in bounded batches.

### Indexes and query paths

The previous EF poll combined due and expired candidates in one query and loaded attachments for the claimed batch. The previous LiteDB queries materialized messages before filtering. The shared outbox selects bounded metadata and reads payloads by ID.

- **EF Core.** Start with separate indexes for FIFO work `(IsArchived, Status, CreatedAt, Id)` and expired claims `(IsArchived, Status, LeaseExpiresAt, Id)`. Evaluate the FIFO query with a large backlog of future retries and add a due-time index if it improves the plan. Add `(IsArchived, CreatedAt, Id)` for history. Measure query plans for mixed-type delivery, type-filtered lists and retention before adding type or archive-time indexes. Declare table names, indexes, keys, relationships and concurrency tokens through annotations on the entity types and properties. Follow the existing domain-event outbox entity pattern. [SQL Server index design](https://learn.microsoft.com/en-us/sql/relational-databases/sql-server-index-design-guide?view=sql-server-ver17), [PostgreSQL multicolumn indexes](https://www.postgresql.org/docs/15/indexes-multicolumn.html)
- **LiteDB.** Add native indexed keys for due work, expired claims and the history order. Make each delivery range selective by encoding eligibility in its key. Verify index selection and stable ordering with multiple types on the pinned engine. Initialize indexes during store setup, and use native bounded queries and counts for operator reads. Run correctness tests with one process per database file, as required by the existing provider. [LiteDB indexes](https://www.litedb.org/docs/indexes/), [LiteDB Infrastructure guide](../features-infrastructure-litedb.md)
- **Dashboard.** Page by creation time and ID so reading older items uses a continuation from the preceding page. Keep exact totals in explicit queries so ordinary list refresh reads a bounded page. Bound summary substring search by its date filter. [EF Core pagination guidance](https://learn.microsoft.com/en-us/ef/core/performance/efficient-querying#efficient-pagination)

### Cutover

Assume a fresh notification outbox at cutover. Initialize the annotated EF Core `__Notifications_Outbox` table through the host’s existing schema initialization, or use fresh LiteDB notification collections. If an application needs its old data, it can drain pending mail before switching or retain a backup for historical reference. Use the new schema throughout the provider tests and deployment examples.

## Hosted outbox delivery

Generalize `OutboxNotificationEmailService` into `NotificationOutboxService`. Register its submission API and hosted entry as the same instance with `AddBackgroundWorker<TWorker, TApi>`. The worker runs periodic sweeps, on-demand requests and startup cleanup for the whole outbox. It claims a row, resolves its type registration, decodes the payload and invokes the one selected transport. Apply a bounded batch and per-attempt timeout so a slow or failed delivery leaves capacity for other types. [Background workers](../common-utilities.md#background-workers), [Worker registration](../../src/Common.Utilities/Hosting/BackgroundWorkerServiceCollectionExtensions.cs)

DevKit Queueing already demonstrates durable work for multiple types with one handler per type. Its brokers own their processing loops and use queue processing outcomes. The Notifications design uses the existing `BackgroundWorkerService` queue and the typed registration and renewable lease patterns for a common outbox that can record provider outcomes and inspect metadata without loading payload bytes. [Queueing](../features-queueing.md#entity-framework-semantics), [Queue processing outcomes](../../src/Application.Queueing/QueueProcessingResult.cs)

- **Interval.** Run the typed delivery operation with `ExecuteAutomaticAsync`. In immediate mode, use `BackgroundWorkerServiceOptions.Combined(...)` to run interval sweeps and on-demand requests serially through the same bounded queue. The interval sweep recovers work after restarts, missed signals and expired leases. [Worker schedules](../../src/Common.Utilities/Hosting/BackgroundWorkerServiceOptions.cs)
- **On demand.** After `QueueAsync` commits the row in immediate mode, submit the same FIFO sweep operation with the hosted service's non-blocking `Enqueue`. The persisted row remains eligible for a later sweep if the worker queue is full or unavailable. The worker owns cancellation after the commit. Remove `OutboxNotificationEmailQueue` and `IOutboxNotificationEmailQueue`. [Worker admission](../../src/Common.Utilities/Hosting/BackgroundWorkerService.WorkQueue.cs#L12)
- **On startup.** Use the periodic startup hook for opt-in retention work under the configured archive and purge rules. Remove `PurgeOnStartup`, which requests a full outbox purge. When startup retention runs, gate wake-up submissions until it succeeds. This keeps the queue free for startup work while the host accepts notifications. Surface cleanup failures through worker health. [Periodic startup hook](../../src/Common.Utilities/Hosting/BackgroundWorkerService.cs#L373)
- **Retries.** Make one transport attempt per claim. The shared outbox owns the automatic retry schedule, with configurable backoff and a default of three attempts total, including the first. After the budget is exhausted, retain the failure for operator review.
- **Outcomes.** The worker records provider acceptance, schedules declared retryable failures, and retains permanent failures for operator review. Recover an expired claim whose attempt never started. Treat expiry after a recorded attempt starts as an unknown outcome and retain it for operator review by default. After an unknown outcome, allow automatic retries only within the original provider deduplication scope. Keep that scope through temporary rejections. If those retries stop without confirmed acceptance, hold the notification as `Unknown`. Give the shared `BackgroundWorkOperation` a batch result that distinguishes failed queries and mixed outcomes in the Services dashboard. [Services dashboard](../features-presentation-dashboard.md#services)

## Dashboard

Add an opt-in **Notifications** RazorSlice page in `Presentation.Web.Notifications` using the existing dashboard plugin registration, authorization group and refresh controls. Use the same in-process outbox query service for all registered types on EF Core or LiteDB. Require an authenticated operator policy on the page and each fragment or detail route, including on hosts with an anonymous dashboard shell.

- Show a paged list with type key, optional safe summary, status, queued and provider acceptance times, attempt count and archive state. Default to active entries. Filter by type, status, creation range and archive state. Sort newest first with message ID as the tie-breaker. Verify both stores honor the filters, ordering and page limits.
- Show the message ID, lease information and a short error category or processing outcome in the details. Limit the optional type-provided summary to safe labels, such as a print job label. Omit recipients, message bodies and attachments. Give empty results, unavailable providers and query failures distinct states. Preserve filters on refresh.
- Let authenticated operators compose and queue a test notification for every registered transport. Provide email fields and a JSON payload editor for channels without a custom form. Use the normal outbox for all test submissions. Show a receipt and status link after admission. Expose retry, resolution, archive, and purge through the operational API under the notification operator policy.

## Proposed implementation order and acceptance checks

1. **Build the shared store and fix delivery races.** Run the same provider cases for admission, a long batch, claim renewal and replacement, and maintenance racing with delivery. Verify automatic archiving uses completion time, opt-in purge uses archive time, and cleanup preserves pending, retryable, leased and unresolved rows. Verify a duplicate still returns its receipt after archive. Use scripted SMTP to verify timeout, cancellation, overlapping sends and disconnect failure after acceptance. Start with the LiteDB regressions and cover the same behavior on a relational EF Core provider. [LiteDB delivery regressions](../../tests/Infrastructure.IntegrationTests/LiteDB/Durable/LiteDbDeliveryRegressionTests.cs)
2. **Replace the caller API and registration.** Move in-repo callers, host registration, EF Core models and tests to the new contracts. Enqueue email and a test-only non-email type into the same physical store on each provider. Verify neither transport is called during admission. Cover missing and duplicate registrations, unavailable storage, validation, duplicate IDs and builder behavior. Verify config and fluent overrides with host tests. [SMTP transport tests](../../tests/Application.UnitTests/Notifications/SmtpNotificationTransportTests.cs), [Shared provider tests](../../tests/Infrastructure.IntegrationTests/Notifications/SharedNotificationOutboxTests.cs)
   - On both stores, verify a scheduled row survives restart and becomes eligible at `NotBeforeUtc`, cancellation and claiming have one winner, and no new attempt starts at or after `ExpiresAtUtc`. Verify status lookup returns the recorded outcome for canceled and expired rows and a typed failure for a missing ID.
   - Inspect the constructed MIME for text-only, HTML-only and combined bodies, inline resources and ordinary attachments. Verify the Internet `Message-ID` survives restart and duplicate admission. Use a scripted SMTP transport to verify TLS mode selection, OAuth2 token use, envelope sender overrides and partial acceptance without a whole-message retry.
3. **Unify outbox triggers.** Initialize each store with email, retain a queued email, then restart with a test-only `print` registration and enqueue a print job. Verify that EF Core and LiteDB use the already initialized schema and that one hosted service delivers both types to their respective transports. Verify that an unavailable type or unsupported version stays in the store while supported rows proceed. Exercise startup cleanup, periodic and on-demand work history, and recovery when the worker queue is full or unavailable.
   - Verify that both trigger modes select eligible notifications in the same FIFO order across types. Exercise the configured retry backoff and three-attempt default. Verify that an unknown outcome is retained for review unless the transport can safely deduplicate a retry using the same message ID.
4. **Ship the dashboard.** Verify populated, empty and unavailable states. Exercise authorization on page and fragment routes, type and archive filters, stable paging, and omission of stored content. Verify authorized test submissions for email and an application-owned channel. Run the same outbox query expectations against EF Core and LiteDB. [Endpoint tests](../../tests/Presentation.UnitTests/Web/Notifications/NotificationOperatorTests.cs), [Outbox tests](../../tests/Infrastructure.IntegrationTests/Notifications/SharedNotificationOutboxTests.cs)
5. **Benchmark EF Core under load.** Seed 1,000 queued messages across several types and 100,000 retained records. Include future retries, expired leases and payloads with attachments. Run two competing EF Core workers with scripted transports while exercising admission, polling, retention and dashboard paging. Verify bounded polling and paging, one winner per claim, stale-token rejection, and recovery after restart. Record query plans, database calls per delivery, claim latency and backlog drain rate as baselines for future performance targets. Use the shared outbox correctness tests for LiteDB.
6. **Update the feature guide and package quickstarts.** Start with a fictional reservation email queued through fake SMTP. Show EF Core and LiteDB setup, adding a custom message type and transport to the same outbox, receipt and delivery outcomes, retry configuration, and enabling the dashboard. Verify the examples through host tests. [Notifications guide](../features-notifications.md)
