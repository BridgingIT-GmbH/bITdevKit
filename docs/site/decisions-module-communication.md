---
title: Inter-Module Communication with Contracts
---

<img class="bdk-doc-icon" src="assets/features/modules.svg" width="32" height="32" alt="" align="right">

# Inter-Module Communication with Contracts

Orders needs a customer's current display name when someone opens an order preview. Billing needs to react when customer details change. Customers owns the data and exposes a public API for both uses through `Customers.Contracts`. All three modules run in the same process.

## Choose Pull when

- the consumer decides when it needs the data
- the caller needs the latest available values for one or more IDs
- the caller needs to handle a missing record

Inject `ICustomerContract` into an Orders application handler. Call `FindAsync` for one customer or `FindManyAsync` for several. Map the successful result to the fields the order preview needs.

## Choose Push when

- a committed change should trigger a reaction
- each interested module decides how to respond
- Customers can announce the change without knowing who listens

After committing the change, Customers publishes `CustomerChangedNotification` through `INotifier`. Orders and Billing can each register a handler in their own Application layer.

## Comparison

| Question | Pull | Push |
| --- | --- | --- |
| Who starts the exchange? | The consumer requests data | The owner announces a change |
| Who receives the data? | The caller | Each registered handler |
| What does the consumer get? | A `Result<T>` with the requested data or errors | An ID, selected fields or a snapshot of the change |
| Which values are available? | Current values at lookup time | Values the publisher included at the time of the change |

## Combining Pull and Push

Customers publishes a `CustomerChangedNotification` with a `CustomerInfo` snapshot. Billing can render an invoice preview using `notification.Customer.PreferredLanguage` immediately.

If Orders needs the latest name when it handles the same notification, it calls `FindAsync` with `notification.Customer.Id`. The customer may have changed again or been deleted since publication. If the name at the time of the change is enough, Orders can use `notification.Customer.DisplayName` directly.

As a team convention, reference `Customers.Contracts` only from `Orders.Application` and `Billing.Application` on the consumer side. Use customer IDs in the consuming domain models. Keep queries, entities and persistence details inside Customers.

For the project layout, dependency rules and C# examples, see [Appendix B in Modules](reference/features-modules.md#appendix-b-inter-module-communication-using-contracts).

## Related features

- [Requester and Notifier](reference/features-requester-notifier.md)
- [Application Events](reference/features-application-events.md)
