---
title: Inter-Module Communication with Contracts
---

<img class="bdk-doc-icon" src="assets/features/modules.svg" width="32" height="32" alt="" align="right">

# Inter-Module Communication with Contracts

Use Pull and Push for communication in a modular monolith. Customers, Orders and Billing all run in the same application host. For Push, choose Notifier, Messaging or Queueing based on how many handlers need the change and what the caller needs to await.

Orders needs a customer's current display name when someone opens an order preview. Billing needs to react when customer details change. Customers owns the data and exposes a public API for both uses through `Customers.Contracts`.

## Choose Pull when

- the consumer decides when it needs the data
- the caller needs the latest available values for one or more IDs
- the caller needs to handle a missing record

Inject `ICustomerContract` into an Orders application handler. Call `FindAsync` for one customer or `FindManyAsync` for several. Map the successful result to the fields the order preview needs.

## Choose Push when

- a committed change should trigger a reaction
- each interested module decides how to respond
- Customers can announce the change without knowing who listens

Customers owns the public type in `Customers.Contracts`. Each consumer owns its handler in its Application layer.

- Use a **notification** when Customers needs the publication result or wants to schedule publication inside an EF Core Requester transaction. Publish `CustomerChangedNotification` through `INotifier`.
- Use a **message** when the application relies on broker subscriptions and message behaviors. Publish `CustomerChangedMessage` through `IMessageBroker` after a successful explicit commit. The in-process broker waits for processing and keeps no durable copy.
- Use **queued work** when one handler owns the reaction. Customers enqueues a change of preferred language. Billing renders an invoice preview. If Orders also needs a copy, use a notification or a message.

## Comparison

| Question | Lookup (Pull) | Notification (Push) | Message (Push) | Queued work (Push) |
| --- | --- | --- | --- | --- |
| Who initiates it? | Orders | Customers | Customers | Customers |
| Who receives the data? | The caller | Registered Notifier handlers | Subscribed message handlers | One queue handler |
| What does the caller await? | `Result<T>` | `IResult` from `PublishAsync` | `Task` from `Publish` | `Task` from `Enqueue` |
| Which values are available? | Current values | Published snapshot | Published snapshot | Enqueued snapshot |

## Register and inspect contracts

In `CustomerModule.Register`, replace manual scoped registrations with `services.AddModuleContracts<ICustomerContract, CustomerContract>(this)` or `services.AddModuleContracts([typeof(ICustomerContract), typeof(CustomerContract)])`. The two markers identify the Contracts and Application assemblies in that order. DevKit knows which module is registering them.

Add a public `IModuleContract` interface and one scoped implementation for a custom lookup, or use `ILookupContract<Guid, CustomerInfo>` with `LookupContractBase<Guid, CustomerInfo>` for single and batch lookups. Keep the queries in Customers. Test hosts can replace implementations through ordinary DI.

Start with one interface per entity and split it for distinct needs. Customers can independently read order numbers through `Orders.Contracts` while Orders reads customer names through `Customers.Contracts`. Keep both public assemblies independent and avoid recursive lookups.

Discovery lists public notifications, broker messages and queue messages. Register notification handlers with Notifier and use `ModuleScopeNotificationHandlerBehavior<,>` to respect subscriber enablement. If the EF Core Requester behavior owns the transaction, check `PublishAfterCommitAsync` inside the handler. Otherwise call `PublishAsync` after your own commit.

For [change messages](reference/features-modules.md#scenario-3-change-messages-push), configure `AddMessaging` once in the host. Add one `WithSubscription<CustomerChangedMessage, THandler>()` per interested handler to that builder. Handler scanning alone does not subscribe a module. Notifier's deferred publication API applies only to notifications.

For [queued work](reference/features-modules.md#scenario-4-queued-work-push), configure the host's shared `IQueueBroker` with `AddQueueing`. Register one `WithSubscription<CustomerLanguageChangedQueueMessage, InvoicePreviewQueueHandler>()`. Call `Enqueue` after commit. Its completion tells Customers that it submitted the work. Billing may still be processing it.

Use [Modules in the dashboard](reference/features-presentation-dashboard.md#modules) to inspect providers and direct consumers. A registered subscriber remains visible when disabled.

## Combining Pull and Push

Customers publishes a `CustomerChangedNotification` with a `CustomerInfo` snapshot. Billing can render an invoice preview using `notification.Customer.PreferredLanguage` immediately.

If Orders needs the latest name when it handles the same notification, it calls `FindAsync` with `notification.Customer.Id`. The customer may have changed again or been deleted since publication. If the name at the time of the change is enough, Orders can use `notification.Customer.DisplayName` directly. A message handler makes the same choice using `message.Customer`.

As a team convention, reference `Customers.Contracts` only from `Orders.Application` and `Billing.Application` on the consumer side. Use customer IDs in the consuming domain models. Keep queries, entities and persistence details inside Customers.

For the project layout, dependency rules and C# examples, see [Appendix B in Modules](reference/features-modules.md#appendix-b-inter-module-communication-using-contracts).

## Related features

- [Requester and Notifier](reference/features-requester-notifier.md)
- [Application Events](reference/features-application-events.md)
- [Messaging](reference/features-messaging.md)
- [Queueing](reference/features-queueing.md)
