
<img class="bdk-doc-icon" src="assets/features/queueing.svg" width="32" height="32" alt="" align="right">

# Queueing

> Process single-consumer work items through in-process or durable queue brokers with retained-message inspection, retry/archive controls, and queue/type pause-resume control.

[TOC]

## Overview

Use Queueing for background work with one logical handler per queue message type. Several workers can process different items. A retry can deliver the same item again, so make handlers safe to repeat.

Use [Messaging](features-messaging.md) when several handlers each need a copy of the same event.

The current queueing implementation ships with several brokers:

- `InProcessQueueBroker` for local, process-bound work distribution and tests.
- `EntityFrameworkQueueBroker<TContext>` for durable SQL-backed processing with renewable leases and runtime-safe competing consumers.
- `RabbitMQQueueBroker` for broker-backed durable queue processing with manual acknowledgement, retry, and dead-letter semantics.
- `ServiceBusQueueBroker` for Azure Service Bus queue transport with manual complete/abandon/dead-letter semantics.
- `AzureQueueStorageQueueBroker` for Azure Queue Storage transport with visibility timeout, polling-based consumption, and retry/dead-letter semantics.

The feature also includes an operational web endpoint surface for queue broker summary, subscription inspection, waiting-message inspection, and queue/type pause-resume control.

## Challenges

- Single-consumer semantics: one handler per queued message type while still allowing multiple host instances to compete for work.
- Delayed handler availability: work can be enqueued before a handler is registered and should wait instead of failing.
- Durability: persisted messages need retries, leases, expiration, and dead-lettering behavior without depending on the messaging feature.
- Operational control: support engineers need visibility into waiting work, active subscriptions, and queue pause state.

## Solution

- Contracts: `IQueueMessage`, `IQueueMessageHandler<TMessage>`, `IQueueBroker`, and `IQueueBrokerService` provide a queue-specific API.
- Runtime: `QueueingService` is the single hosted service for the feature and applies subscriptions after host startup.
- Providers: brokers implement `QueueBrokerBase`; provider-specific background work plugs into the single runtime through `IQueueBrokerBackgroundProcessor`.
- Operations: `IQueueBrokerService` and `Presentation.Web.Queueing` expose broker inspection and operational controls, including retained-message queries, retry/archive actions, waiting-message inspection, purge, and queue/type pause-resume management.

## Key Features

- One handler registration per queue message type.
- In-process, Entity Framework, RabbitMQ, Azure Service Bus and Azure Queue Storage providers.
- Enqueue and provider-specific enqueue-and-wait operations.
- Enqueuer and handler behavior chains for cross-cutting concerns.
- Waiting-for-handler state when work arrives before a subscription is active.
- Pause and resume control by queue name or message type.
- Durable leases, retries, expiration, dead-letter state and archiving with the Entity Framework provider.
- Operational APIs for summaries, subscriptions, retained messages and provider controls.

## Architecture

```mermaid
sequenceDiagram
 actor Producer
 participant Broker as IQueueBroker
 participant Behaviors as Enqueue Behaviors
 participant Transport as Broker Provider
 participant Worker as QueueingService / Provider Worker
 participant Handler as IQueueMessageHandler<T>

 Producer->>Broker: Enqueue(message)
 Broker->>Behaviors: Execute enqueue pipeline
 Behaviors->>Transport: Persist or dispatch work item
 Worker->>Transport: Claim item (if durable)
 Worker->>Handler: Handle(message)
 alt success
  Worker->>Transport: Mark succeeded
 else no handler yet
  Worker->>Transport: Leave waiting for handler
 else failure
  Worker->>Transport: Retry or dead-letter
 end
```

### Core contracts

- `IQueueBroker` (`src/Common.Abstractions/Queueing/IQueueBroker.cs`)
  - Enqueue messages and optionally wait for provider-specific confirmation.
- `IQueueBrokerRuntime` (`src/Application.Queueing/IQueueBrokerRuntime.cs`)
  - Subscribe or unsubscribe queue handlers and process messages through the shared dispatch pipeline.
- `IQueueBrokerService` (`src/Application.Queueing/IQueueBrokerService.cs`)
  - Inspect queue summary, subscriptions, and waiting messages.
  - Pause or resume queues and specific message types.
- `QueueBrokerBase` (`src/Application.Queueing/QueueBrokerBase.cs`)
  - Validates messages, runs behaviors, resolves handlers, and enforces queue semantics.
- `QueueingService` (`src/Application.Queueing/QueueingService.cs`)
  - The single hosted service for the whole feature.
  - Reports lifecycle health through the shared `BackgroundWorkers` check. Update probes that select the former `QueueingService` check by name to select `BackgroundWorkers`.

## Use Cases

Use Queueing for commands to background workers, document generation, import jobs, email work items or other tasks where one registered handler should own each item. Use the Entity Framework or external providers when work must survive a process restart. Use Messaging instead when one event should be delivered to several independent handlers, and use a direct Requester call when the caller needs an immediate typed response.

## Basic Usage

Use `StartupDelayInvariant` to configure a startup delay with friendly duration text such as `500ms`. Invalid text throws `ArgumentException` before changing the builder. [Parse durations](./common-extensions.md#parse-durations)

```csharp
using BridgingIT.DevKit.Application.Queueing;

var queueingOptions = new QueueingOptionsBuilder()
    .StartupDelayInvariant("500ms")
    .Build();
```

### <img class="bdk-doc-icon" src="assets/features/provider-inmemory.svg" width="24" height="24" alt=""> In-process broker

```csharp
builder.Services.AddQueueing(builder.Configuration)
  .WithSubscription<OrderQueuedMessage, OrderQueuedHandler>()
  .WithInProcessBroker(new InProcessQueueBrokerConfiguration
  {
    MaxDegreeOfParallelism = 1,
    EnsureOrdered = true
  })
  .AddEndpoints();
```

### <img class="bdk-doc-icon" src="assets/features/provider-entityframework.svg" width="24" height="24" alt=""> Entity Framework broker

```csharp
builder.Services.AddDbContext<AppDbContext>(...);

builder.Services.AddQueueing(builder.Configuration)
  .WithSubscription<OrderQueuedMessage, OrderQueuedHandler>()
  .WithEntityFrameworkBroker<AppDbContext>(new EntityFrameworkQueueBrokerConfiguration
  {
     AutoSave = true,
    ProcessingInterval = TimeSpan.FromSeconds(15),
    LeaseDuration = TimeSpan.FromSeconds(30)
  })
  .AddEndpoints(options => options.RequireAuthorization());
```

### <img class="bdk-doc-icon" src="assets/features/provider-servicebus.svg" width="24" height="24" alt=""> Azure Service Bus broker

```csharp
builder.Services.AddQueueing(builder.Configuration)
  .WithSubscription<OrderQueuedMessage, OrderQueuedHandler>()
  .WithServiceBusBroker(new ServiceBusQueueBrokerConfiguration
  {
    ConnectionString = configuration["Queueing:ServiceBus:ConnectionString"],
    QueueNamePrefix = "bit",
    AutoCreateQueue = true,
    MaxConcurrentCalls = 8,
    MaxDeliveryAttempts = 5
  })
  .AddEndpoints(options => options.RequireAuthorization());
```

### <img class="bdk-doc-icon" src="assets/features/provider-azure-queue.svg" width="24" height="24" alt=""> Azure Queue Storage broker

```csharp
builder.Services.AddQueueing(builder.Configuration)
  .WithSubscription<OrderQueuedMessage, OrderQueuedHandler>()
  .WithAzureQueueStorageBroker(new AzureQueueStorageQueueBrokerConfiguration
  {
   ConnectionString = configuration["Queueing:AzureQueueStorage:ConnectionString"],
   QueueNamePrefix = "bit",
   AutoCreateQueue = true,
   MaxConcurrentCalls = 8,
   MaxDeliveryAttempts = 5,
   VisibilityTimeout = TimeSpan.FromSeconds(30),
   PollingInterval = TimeSpan.FromSeconds(1)
  })
  .AddEndpoints(options => options.RequireAuthorization());
```

Your `DbContext` must implement `IQueueingContext`:

```csharp
public class AppDbContext : DbContext, IQueueingContext
{
 public DbSet<QueueMessage> QueueMessages { get; set; }
}
```

### Define a queue message and handler

```csharp
public sealed class OrderQueuedMessage(Guid orderId) : QueueMessageBase
{
 public Guid OrderId { get; } = orderId;
}

public sealed class OrderQueuedHandler(ILogger<OrderQueuedHandler> logger)
 : IQueueMessageHandler<OrderQueuedMessage>
{
 public Task Handle(OrderQueuedMessage message, CancellationToken cancellationToken)
 {
  logger.LogInformation("Processing queued order {OrderId}", message.OrderId);
  return Task.CompletedTask;
 }
}
```

### Enqueue work

```csharp
public sealed class OrdersService(IQueueBroker queueBroker)
{
 public Task QueueOrderAsync(Guid orderId, CancellationToken cancellationToken)
 {
  return queueBroker.Enqueue(new OrderQueuedMessage(orderId), cancellationToken);
 }
}
```

Expose a small endpoint and map the optional operational endpoints:

```csharp
var app = builder.Build();

app.MapPost("/orders/{orderId:guid}/queue", async (
  Guid orderId,
  IQueueBroker queueBroker,
  CancellationToken cancellationToken) =>
{
  await queueBroker.Enqueue(new OrderQueuedMessage(orderId), cancellationToken);
  return Results.Accepted();
});

app.MapEndpoints();
app.Run();
```

A successful request returns HTTP 202. The in-process consumer then writes `Processing queued order ...` to the application log. Enqueue validation and cancellation exceptions flow to the application's standard exception handling instead of being reported as accepted.

### Queue work between modules

In a modular monolith, modules in the same process share the host's queue broker. For example, Customers enqueues a committed language change and Billing renders an invoice preview. Customers defines the public queue message in `Customers.Contracts`. Billing implements the handler in `Billing.Application`.

Add one `WithSubscription<CustomerLanguageChangedQueueMessage, InvoicePreviewQueueHandler>()` to the host's Queueing builder. The module registry reads the declared pair from `QueueingRegistrationStore`. Scanning a handler class alone does not subscribe it. See [Queued work in Appendix B](features-modules.md#scenario-4-queued-work-push) for the complete example.

## Dashboard guide

Open Queueing at `/_bdk/dashboard/queueing` to inspect work items, subscriptions and processing pressure. Reference `Presentation.Web.Queueing`, register queueing with a broker, and enable the [Dashboard](features-presentation-dashboard.md). The page queries `IQueueBrokerService` in process.

**Overview** shows broker counts and subscriptions across the host, including applications without modules. Each row shows the queue message, its handler and the handler's module when known. A **Declared only** row comes from the host's registrations and has no matching broker report. **Conflicting subscriptions** flags declarations that share a queue message key.

For subscriptions reported by the broker, use the controls to pause or resume a queue or message type, or reset the type's circuit. A subscription identifies the configured handler. Check the message details to see what happened to a specific item.

Select **Messages** (`/_bdk/dashboard/queueing/messages`) to filter by status, archive state, queue and message type, then select Apply. Use All under Archive to include retained completed work. The summary separates pending, waiting-for-handler, processing and failed messages, and reports open circuits. Messages also includes a waiting-for-handler preview for all messages, independent of the filters.

This illustration predates the separate Overview and Messages tabs.

[![Earlier Queueing dashboard with retained work items, processing counters and queue subscriptions](assets/dashboard/11-queueing-queueing.png)](assets/dashboard/11-queueing-queueing.png)

Select the information button on a work item to open its details. Status stays visible above four tabs: Overview, Processing, Properties and Payload. Overview shows identity and expiration; Processing shows the handler, lease and last error. Each message opens on Overview. Its correlation ID links to Logs and can be copied. Retry and archive controls appear for eligible items. Their availability and retained history depend on the configured broker.

[![Queue message details with processing metadata and propagated correlation ID](assets/dashboard/queueing/message-details.png)](assets/dashboard/queueing/message-details.png)

Use the refresh button for a current snapshot or select an automatic interval. The Diagnostics view at `/_bdk/dashboard/queueing/diagnostics` shows enqueue rates, handler-call rates, failure rates and mean enqueue/handler latency. Messages retains its applied filters and loaded history when returning. Load more and Rows per load share the footer below the work items. The alive-message action is available when queueing alive support is enabled.

Diagnostics collects completed one-second intervals from the application process and retains up to fifteen minutes, independently of polling or viewer count. Register `IMetricsService` through `AddMetrics()` and the existing `MetricsQueueEnqueuerBehavior` and `MetricsQueueHandlerBehavior` behaviors. Successful-completion counters use the `.completed` suffix after the aggregate or typed series name; existing attempt and failure counters retain their names. A successful enqueue means the corresponding pipeline returned normally. Handler counts represent metric-behavior pipeline calls, including fan-out; they are not unique-message counts. Behavior ordering determines retry coverage. Duration averages include measured attempts and remain gaps when no timing was observed. Metrics-disabled hosts keep the chart frames with unavailable values.

## Operational endpoints

The retained-message operational surface lives in `src/Presentation.Web.Queueing/QueueingEndpoints.cs`.

When you reference `Presentation.Web.Queueing`, you can register it directly from the fluent queueing builder:

```csharp
builder.Services.AddQueueing(builder.Configuration)
  .WithSubscription<OrderQueuedMessage, OrderQueuedHandler>()
  .WithEntityFrameworkBroker<AppDbContext>()
  .AddEndpoints(options => options
    .GroupPath("/_bdk/api/queueing")
    .GroupTag("_bdk.Queueing")
    .RequireAuthorization());
```

If you prefer separate registration, the existing `builder.Services.AddQueueingEndpoints(options => options.RequireAuthorization())` helper is also available.

Routes:

- `GET /_bdk/api/queueing/stats`
- `GET /_bdk/api/queueing/subscriptions`
- `GET /_bdk/api/queueing/messages`
- `GET /_bdk/api/queueing/messages/{id}`
- `GET /_bdk/api/queueing/messages/{id}/content`
- `GET /_bdk/api/queueing/messages/stats`
- `GET /_bdk/api/queueing/messages/waiting?take=50`
- `POST /_bdk/api/queueing/messages/{id}/retry`
- `POST /_bdk/api/queueing/messages/{id}/lease/release` is implemented by `IQueueBrokerService`, but its endpoint mapping is currently disabled.
- `POST /_bdk/api/queueing/messages/{id}/archive`
- `DELETE /_bdk/api/queueing/messages`
- `POST /_bdk/api/queueing/queues/{queueName}/pause`
- `POST /_bdk/api/queueing/queues/{queueName}/resume`
- `POST /_bdk/api/queueing/types/{type}/pause`
- `POST /_bdk/api/queueing/types/{type}/resume`
- `POST /_bdk/api/queueing/types/{type}/circuit/reset`

### In-process semantics

The in-process broker is the simplest queue transport. It dispatches work within the same process.

**Queue topology:**

- The broker's workers share one in-memory channel. The message type selects the handler.
- There is no external broker or persistence layer.

**Competing consumers:**

- Only consumers inside the **same process** can compete for work.
- Multiple application instances do **not** share the queue; each instance has its own isolated channel.
- This makes the in-process broker suitable for tests and single-instance scenarios only.

**Acknowledgement and retry:**

- Messages are removed from the channel immediately before the handler is invoked.
- If the handler throws, the message is tracked as failed but is **not** automatically retried because it has already been removed from the channel.
- There is no dead-letter queue; failed messages are only tracked in the runtime.

**Waiting for handler:**

- The broker tracks items that arrive before a handler subscribes as `WaitingForHandler`.
- When a handler subscribes, the broker puts waiting items of that type back on the channel.

**Pause/resume:**

- Workers set aside items for a paused queue or message type.
- The broker returns those items to the channel when processing resumes.

**Expiration:**

- The broker checks `message.Timestamp + MessageExpiration` against UTC now before invoking the handler.
- If expired, the message is skipped and tracked as `Expired`.

**Operational visibility:**

- The in-process broker tracks messages in memory for the lifetime of the process.
- `GetMessagesAsync`, `GetSummaryAsync`, pause/resume, and purge are supported through this in-memory tracker.
- Restarting the application clears all tracked and queued messages.

### Entity Framework semantics

The Entity Framework broker maps queue semantics to a SQL-backed durable store using `DbContext` and renewable leases.

**Queue topology:**

- One logical queue is represented by rows in a `QueueMessage` table filtered by message type.
- The queue name defaults to the message type name, with optional `QueueNamePrefix` and `QueueNameSuffix`.

**Competing consumers:**

- Multiple application instances compete for work by claiming leases on rows in the same database table.
- A worker claims a message by updating `LockedBy` and `LockedUntil`; other workers skip rows that are already leased.
- Workers verify `LockedBy` before finalizing state. If another node took ownership, the older worker skips finalization.

**Leases and renewal:**

- `LeaseDuration` controls how long a worker owns a message.
- `LeaseRenewalInterval` controls how often a healthy worker renews its lease.
- If a worker crashes, the lease expires and another worker can claim the message after `LeaseDuration`.

**Retry and dead-letter:**

- The broker increments `AttemptCount` on each processing attempt.
- On failure: the message is released (lease cleared) and becomes available for the next worker.
- After `MaxDeliveryAttempts` is exceeded, the message is marked `DeadLettered` and is no longer eligible for processing.

**Waiting for handler:**

- Messages can be enqueued before any handler subscribes; they persist in the database table.
- When no handler is registered, the broker returns `WaitingForHandler` and leaves the message unleased for the next polling cycle.

**Pause/resume:**

- When a queue or message type is paused, workers stop claiming messages for that queue/type.
- Messages remain in the database table and are picked up when polling resumes.

**Expiration:**

- The broker checks `message.Timestamp + MessageExpiration` against UTC now before invoking the handler.
- If expired, the message is marked `Expired` and is no longer eligible for processing.

**Archive:**

- Terminal messages (`Succeeded`, `DeadLettered`, `Expired`) can be archived with `ArchiveMessageAsync`.
- `AutoArchiveAfter` and `AutoArchiveStatuses` can be configured to archive terminal messages automatically after a retention period.

**Operational visibility:**

- The Entity Framework broker provides full durable retained history in the database.
- `GetMessagesAsync`, `GetSummaryAsync`, `GetMessageStatsAsync`, retry, archive, lease release, pause/resume, and purge are all backed by the database.
- Unlike the in-memory brokers, tracked history survives application restarts.

### <img class="bdk-doc-icon" src="assets/features/provider-rabbitmq.svg" width="24" height="24" alt=""> RabbitMQ semantics

The RabbitMQ queue broker maps queue semantics to RabbitMQ work queues using the **default exchange** and **manual acknowledgement**.

**Queue topology:**

- One RabbitMQ queue is created per registered queue message type.
- The queue name defaults to the message type name (e.g., `OrderQueuedMessage`), with optional `QueueNamePrefix` and `QueueNameSuffix`.
- The broker uses the **default exchange** (`""`) and publishes with the queue name as the **routing key**. RabbitMQ routes messages directly to the queue with the matching name.

```mermaid
flowchart LR
  P[Publisher] -->|routingKey=OrderQueuedMessage| E[Default Exchange]
  E --> Q1[Queue: OrderQueuedMessage]
  E --> Q2[Queue: InvoiceQueuedMessage]
  Q1 --> C1[Consumer A]
  Q1 --> C2[Consumer B - competing with A]
  Q2 --> C3[Consumer C]
```

**Competing consumers:**

- Multiple application instances that use the same `QueueNamePrefix`/`QueueNameSuffix` and subscribe to the same message type consume from the **same queue**.
- Connected consumers compete for messages from the same RabbitMQ queue; the broker dispatches each delivery to one consumer.
- A message is delivered to **exactly one consumer** at a time.

**Acknowledgement and retry:**

- Consumption uses **manual ack** (`autoAck: false`).
- On success: the broker sends `BasicAck` and the message is removed from the queue.
- On failure: the broker implements retry by **republishing** the message with an incremented `x-attempt-count` header, then acks the original message. If republish fails, it falls back to `BasicNack(requeue: true)`.
- After `MaxDeliveryAttempts` is exceeded, the broker sends `BasicNack(requeue: false)` and the message is dropped (dead-lettered). No separate dead-letter exchange is configured by default.
- If a handler throws an unexpected exception, the broker nacks with requeue so the message is retried.

**Waiting for handler:**

- The broker declares the queue on both publish and subscribe. This means messages can be enqueued before any handler subscribes.
- When no consumer is connected, messages accumulate in the RabbitMQ queue.
- When a consumer connects, RabbitMQ delivers the backlog.

**Pause/resume:**

- When a queue or message type is paused, the broker detects this in `OnMessageAsync` and sends `BasicNack(requeue: true)`.
- The message remains in the RabbitMQ queue and will be redelivered when the consumer resumes processing.

**Expiration:**

- The broker checks `message.Timestamp + MessageExpiration` against UTC now before invoking the handler.
- If expired, the message is nacked without requeue and tracked as `Expired`.
- The AMQP `Expiration` property is also set on publish, so RabbitMQ can drop expired messages that have not yet been delivered.

**EnqueueAndWait:**

- `EnqueueAndWait` enables publisher confirms (`ConfirmSelect`) and calls `WaitForConfirmsOrDie` with a 30-second timeout. This confirms that RabbitMQ accepted the persistent publish; it is not an end-to-end handler completion guarantee.

**Operational visibility:**

- The RabbitMQ broker service (`RabbitMQQueueBrokerService`) tracks recent messages in memory (bounded to 10,000 items with LRU eviction).
- `GetMessagesAsync`, `GetSummaryAsync`, `GetMessageStatsAsync`, pause/resume, and purge are supported through this in-memory tracker.
- Unlike the Entity Framework broker, there is no durable retained history. Restarting the application clears the operational tracker (the messages themselves remain in RabbitMQ).

### Service Bus semantics

The Service Bus broker maps queue semantics to Azure Service Bus queues using **peek-lock consumption** and **manual complete/abandon/dead-letter**.

**Queue topology:**

- One Service Bus queue is created per registered queue message type.
- The queue name defaults to the message type name, with optional `QueueNamePrefix` and `QueueNameSuffix`.
- Queue names are sanitized to comply with Service Bus naming rules (alphanumeric, hyphens, underscores, and slashes, 1-260 characters).

**Competing consumers:**

- Multiple application instances that use the same `QueueNamePrefix`/`QueueNameSuffix` and subscribe to the same message type consume from the **same queue**.
- Service Bus delivers messages to **exactly one consumer** at a time using peek-lock.

**Acknowledgement and retry:**

- Consumption uses **peek-lock** with `AutoCompleteMessages = false`.
- On success: the broker calls `CompleteMessageAsync` and the message is removed from the queue.
- On failure: the broker calls `AbandonMessageAsync`, which increments the Service Bus delivery count and makes the message immediately available for redelivery.
- After `MaxDeliveryAttempts` is exceeded, the broker calls `DeadLetterMessageAsync` with reason `MaxDeliveryAttemptsExceeded`.

**Waiting for handler:**

- The broker creates the queue at runtime when `AutoCreateQueue` is enabled.
- Messages can be enqueued before any handler subscribes; they persist in the Service Bus queue.
- When no handler is registered, the broker returns `WaitingForHandler`, abandons the message, and tracks it accordingly.

**Pause/resume:**

- When a queue or message type is paused, the broker detects this in `OnMessageAsync` and calls `AbandonMessageAsync`.
- The message remains in the Service Bus queue and will be redelivered when the consumer resumes processing.
- Because abandon triggers immediate redelivery, the pause window should be kept short to avoid exhausting `MaxDeliveryCount`.

**Expiration:**

- The broker checks `message.Timestamp + MessageExpiration` against UTC now before invoking the handler.
- If expired, the broker dead-letters the message with reason `Expired`.
- The Service Bus `TimeToLive` is also set on enqueue so the service can drop expired messages that have not yet been delivered.

**Operational visibility:**

- The Service Bus broker service (`ServiceBusQueueBrokerService`) tracks recent messages in memory (bounded to 10,000 items).
- `GetMessagesAsync`, `GetSummaryAsync`, `GetMessageStatsAsync`, pause/resume, and purge are supported through this in-memory tracker.
- Unlike the Entity Framework broker, there is no durable retained history. Restarting the application clears the operational tracker (the messages themselves remain in Service Bus).

### Azure Queue Storage semantics

The Azure Queue Storage broker maps queueing semantics to Azure Queue Storage using **polling-based consumption** and **visibility timeouts**.

**Queue topology:**

- One Azure Queue Storage queue is created per registered queue message type.
- The queue name defaults to the message type name (e.g., `orderqueuedmessage`), with optional `QueueNamePrefix` and `QueueNameSuffix`.
- Queue names are sanitized to comply with Azure Queue Storage naming rules (lowercase alphanumeric and hyphens, 3-63 characters).

**Polling and visibility timeout:**

- The broker starts a background polling loop per subscribed queue.
- Each poll calls `ReceiveMessagesAsync` with a configurable `VisibilityTimeout`.
- While a message is invisible, no other consumer can receive it.
- If the message is not deleted within the visibility timeout, it becomes visible again for redelivery.
- When no messages are available, the broker sleeps for `PollingInterval` before polling again.

**Competing consumers:**

- Multiple application instances that use the same `QueueNamePrefix`/`QueueNameSuffix` and subscribe to the same message type consume from the **same queue**.
- Connected consumers compete for messages from the same Azure Queue Storage queue.
- A message is delivered to **exactly one consumer** at a time while it remains within the visibility timeout.

**Retry and dead-letter:**

- The broker uses the built-in `DequeueCount` header to track delivery attempts.
- On success: the broker deletes the message from the queue.
- On failure: if `DequeueCount` is below `MaxDeliveryAttempts`, the broker updates the message visibility timeout to `RetryDelay` so it reappears for retry after a short delay.
- After `MaxDeliveryAttempts` is exceeded, the broker deletes the message and tracks it as `DeadLettered` in the runtime.
- If a handler throws an unexpected exception, the message is retried up to `MaxDeliveryAttempts`.

**Waiting for handler:**

- The broker creates the queue on both publish and subscribe when `AutoCreateQueue` is enabled.
- Messages can be enqueued before any handler subscribes; they remain in the queue until a poller starts.
- When no handler is registered for a message type, the broker returns `WaitingForHandler`, makes the message immediately visible again, and tracks it accordingly.

**Pause/resume:**

- When a queue or message type is paused, the polling loop detects this and delays further receives.
- Messages already in the queue remain there and will be picked up when polling resumes.

**Expiration:**

- The broker checks `message.Timestamp + MessageExpiration` against UTC now before invoking the handler.
- If expired, the message is deleted from the queue and tracked as `Expired`.
- The Azure Queue Storage `TimeToLive` property is also set on enqueue so the service can drop expired messages that have not yet been delivered.

**Operational visibility:**

- The Azure Queue Storage broker service (`AzureQueueStorageQueueBrokerService`) tracks recent messages in memory (bounded to 10,000 items).
- `GetMessagesAsync`, `GetSummaryAsync`, `GetMessageStatsAsync`, pause/resume, and purge are supported through this in-memory tracker.
- Unlike the Entity Framework broker, there is no durable retained history. Restarting the application clears the operational tracker (the messages themselves remain in Azure Queue Storage).

All brokers implement the same `IQueueBrokerService` operational contract. The in-process broker exposes it over runtime-tracked items, the Entity Framework broker adds durable retained history plus archive-aware filtering and lease management, and the Service Bus broker provides lightweight in-memory operational tracking.

For Entity Framework, the most relevant broker-specific retention options are:

- `AutoArchiveAfter` to archive terminal messages automatically after a retention period.
- `AutoArchiveStatuses` to limit auto-archival to specific terminal states such as `Succeeded`, `DeadLettered`, or `Expired`.

## Handler profiling

```csharp
services.AddProfiling(options => options.Enabled()).WithOperationProfiling();
services.AddQueueing().WithBehavior<QueueHandlerProfilingBehavior>();
```

`QueueHandlerProfilingBehavior` is an optional `IQueueHandlerBehavior`. It records `queueing:{message type name}:handler:{handler type name}` with kind `QueueHandler`. Broker handler entry points isolate the consumer's profiling context from the producer. Direct behavior calls join an active operation as segments or start an independent operation. Nested work uses the shared recorder; completed captures enter periodic persistence without storage access during handling.

The measured boundary is the downstream handler pipeline after lookup, deserialization and handler resolution. Enqueue time, queue residence, transport receive and acknowledgement are excluded. Register profiling before a retry behavior to include its policy duration, or inside it to measure exposed attempts. Redelivery starts a new operation. Returned completion, thrown failures and matching requested cancellation are recorded without changing queue status, retry or dead-letter rules. Unregistered, expired or pre-canceled messages that never reach the pipeline produce no handler sample.

Bounded dimensions identify the full message and handler types. Brokers carry the origin's `CorrelationId.Current` in queue message properties and restore it during handling, nested calls, and further enqueueing. A valid explicit correlation ID in the message takes precedence. Enqueueing without an originating scope creates a short ID before transport. Legacy messages without a valid ID receive a new ID at the consumer boundary, independent of worker context. Profiling accepts CLR strings and JSON strings restored from durable storage, up to 128 characters. The worker's previous context returns after completion or failure. Message contents and arbitrary metadata are excluded. Omitted or disabled Profiling is safe, and typed/instance profiling registration is idempotent. Every operation identifies its executing consumer node. See [Profiling](features-profiling.md#messaging-and-queue-handler-behaviors) for capture faults, segment aggregation, storage and per-node analysis.

## Runtime behavior

- Repeating the same `WithSubscription` pair adds one entry to the host's registration store. When the broker applies subscriptions, it rejects a second handler for the same key.
- Use distinct short queue message names across the host. The broker ignores namespace and case when matching the message key.
- Missing handlers produce `WaitingForHandler` instead of immediate failure.
- Durable providers use at-least-once delivery semantics; handlers should remain idempotent.
- `AddQueueing(...)` may be called from multiple modules. Registrations accumulate, but queueing still uses one hosted service.

### Multi-host deployment notes

- `EntityFrameworkQueueBroker<TContext>` is intended to support **multiple host instances competing for work** against the same durable store.
- For real multi-host deployments, prefer **SQL Server** or **PostgreSQL** so lease claim and renewal can use efficient conditional updates in the database.
- Queueing still provides **at-least-once** delivery semantics. The goal is one logical owner at a time, not an exactly-once execution guarantee.
- A queued item can be reprocessed if a host crashes after side effects but before finalize, or if lease ownership changes after expiry.
- Queue handlers should therefore be **idempotent** and safe to execute more than once for the same `MessageId`.
- Set `LeaseDuration` longer than normal handler execution time and `LeaseRenewalInterval` low enough that healthy workers renew ownership before expiry.
- `SQLite` is suitable for local/dev and lightweight durable scenarios, but it is **not the recommended storage engine for distributed multi-host queue processing**.
- Workers verify `LockedBy` before finalizing state. If another node took ownership, the older worker skips finalization rather than overwriting the newer lease owner.

## Relation to Messaging

Use [Messaging](features-messaging.md) when each subscriber needs to react to the same event. Use Queueing when one handler owns the work. [Compare the communication scenarios](features-modules.md#communication-scenarios) for modules in one application host.
