---
created: 2026-12-16
status: implemented
---

# Module Contracts, Deferred Notifications, and the Modules Dashboard

> A developer can register a module's public contracts once and inspect which modules depend on them, even before the first request runs.

[TOC]

## Feature overview

Customers owns customer data. Orders needs the current customer name for an order preview. Both Orders and Billing need to know when customer details change. With manual [Pull and Push contracts](../features-modules.md#appendix-b-inter-module-communication-using-contracts), teams register each lookup and trace its consumers themselves.

This specification describes two independently usable features. **Module Contracts** adds discovery, optional lookup helpers, and a read-only **Modules** dashboard page. **Deferred publication** lets an application schedule any Notifier notification for delivery after a successful commit. Each feature works without the other, and both work without a dashboard.

The [Modules dashboard](#modules-dashboard) also works in a host where no module exposes contracts. Its first job is to show which modules the host selected and which are enabled.

## Scope and ownership

The design follows [clean architecture](../adr/0001-clean-onion-architecture.md), [module isolation](../adr/0003-modular-monolith-architecture.md), and the [Requester and Notifier pipelines](../adr/0005-requester-notifier-mediator-pattern.md). Communication stays in the application process.

| Project | Responsibility |
|---|---|
| `Customers.Contracts` | Own public interfaces, immutable DTOs, notifications, broker messages and queue messages in `MyApp.Contracts.Modules.Customers`. Group files by entity. |
| `Customers.Application` | Implement customer lookups, own queries and handlers, and decide which changes to publish. Read order information through `Orders.Contracts`. |
| `Orders.Contracts` | Expose `IOrderContract` and `OrderInfo` in `MyApp.Contracts.Modules.Orders`. |
| `Orders.Application` | Implement order lookups. Reference `Customers.Contracts` to read customer information and handle changes. |
| `Billing.Application` | Handle notifications, broker messages or queued work through `Customers.Contracts` without exposing contracts of its own. |
| `Customers.Presentation` and `Orders.Presentation` | Register each provider using references to its own Contracts and Application projects. |
| Application host | Configure each shared broker once and compose the subscriptions declared for each consumer. |

Only the consuming Application layer references another module's contracts. Contracts stay independent of all module internals and other Contracts projects. Map foreign DTOs to local models at the Application boundary. Projects can enforce these conventions through architecture tests.

Start with one Pull interface per exposed entity. When consumers need distinct views of the same entity, the provider can expose several small interfaces with separate DTOs. For example, Customers could expose `ICustomerBillingContract` alongside `ICustomerContract` so order previews never need billing fields. Discovery and the dashboard treat each interface independently.

Use the existing DevKit packages. Keep shared contract types and lookup support in the Common libraries, separate from web host registration. Put discovery, registry metadata, and the subscriber behavior in `Common.Modules`. Keep deferred publication in `Common.Utilities` with the transaction integration in `Infrastructure.EntityFramework`. The Modules dashboard belongs in `Presentation.Web`. Keep queue subscription details in `Presentation.Web.Queueing`.

### Reciprocal dependencies

Two modules can each provide and consume contracts. For an order preview, Orders reads a customer's display name. For a customer's order history, Customers reads order details. The project references for these two use cases end at independent Contracts assemblies.

```text
Customers.Application  --> Customers.Contracts   implements ICustomerContract
                       --> Orders.Contracts      consumes  IOrderContract

Orders.Application     --> Orders.Contracts      implements IOrderContract
                       --> Customers.Contracts   consumes  ICustomerContract
```

Neither Contracts project references an Application project or the other Contracts project. The project graph stays acyclic. DevKit must accept both registration orders and display both relationships without a circular dependency warning.

Keep the two operations independent at runtime. Inject `IOrderContract` into `CustomerOrderHistoryQueryHandler` and `ICustomerContract` into `OrderCustomerQueryHandler`. Each provider answers from its own data. Avoid mutually injected implementations, lookups that call back into the initiating lookup, and handlers that republish the same change recursively. Static registration metadata cannot establish whether a runtime loop exists.

## Module registration and discovery

As a module author, I want to expose another Pull or Push contract without editing the module registration each time.

Each provider makes one call in its own `Register` method.

```csharp
// CustomerModule.Register
services.AddModuleContracts<ICustomerContract, CustomerContract>(this);

// OrderModule.Register
services.AddModuleContracts<IOrderContract, OrderContract>(this);
```

The markers identify the Contracts and Application assemblies in that order. They can be any accessible types in those assemblies. A Push-only provider can use a public notification or message and an Application type. Assembly names and load order have no role in discovery.

Accept generic markers, two `Type` arguments, or an `IEnumerable<Type>` with exactly two non-null markers. All forms use the same discovery and validation. For example, Customers can use `services.AddModuleContracts([typeof(ICustomerContract), typeof(CustomerContract)])` in its `Register` method.

The optional final argument identifies the owning `IModule`. When omitted, use the module currently registering on that service collection. Restore the previous owner after nested registration, including failures. Outside `Register`, require an explicit registered owner.

| Source | Discovery rule | Result |
|---|---|---|
| Contracts assembly | Public, closed interfaces derived from `IModuleContract` | Record a Pull contract for each interface. |
| Application assembly | Concrete, closed classes implementing a discovered Pull interface | Register exactly one scoped implementation per interface. |
| Contracts assembly | Public, concrete, closed classes implementing `INotification`, `IMessage` or `IQueueMessage` | Record each Push contract, including those without handlers. |

Ignore DTOs, unrelated interfaces, abstract classes and open generic types. Keep handler discovery with the existing Requester, Notifier, Messaging and Queueing builders. Contract registration never subscribes handlers or publishes changes.

Follow the per-host [`ModuleRegistry`](../../src/Common.Modules/ModuleRegistry.cs) conventions. Repeating the same registration has no effect. Reject conflicting owners and zero or multiple implementations of a discovered Pull interface during registration. Name the module, contract, and candidate types or searched assembly in the error. A failed registration must leave no partial contract entries.

### Required and optional providers

Use required constructor injection by default. If the host omits a required provider, normal dependency injection validation or resolution reports a missing service. For a provider that some hosts intentionally omit, a consumer can declare an optional parameter such as `ICustomerContract customers = null`. The consumer still references the Contracts assembly and handles the missing service explicitly.

A disabled module keeps its registrations. Its contract still resolves, and the configured module scope behavior controls execution. An optional parameter therefore detects an absent registration only.

### Replacing an implementation in tests

Existing manual registrations keep working without opting into discovery. In an integration test, replace a discovered implementation after registration with standard dependency injection. Keep the substitute in the test assembly so discovery finds only the production implementation.

```csharp
services.Replace(ServiceDescriptor.Scoped<ICustomerContract, FakeCustomerContract>());
```

The test host resolves the substitute. Customers retains ownership of the contract. Unit tests can supply a substitute directly to the consumer's constructor.

## Pull through Requester

As an Orders developer, I want to look up one or more customers while Customers retains control of the query and its result.

Use `ILookupContract<TId, TInfo>` when consumers need both operations. For a single lookup, a batch lookup alone, or a specialized read, derive a custom interface directly from `IModuleContract` and declare only the operations needed.

```csharp
public interface IModuleContract { }

public interface ILookupContract<TId, TInfo> : IModuleContract
{
    Task<Result<TInfo>> FindAsync(
        TId id, CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<TInfo>>> FindManyAsync(
        IReadOnlyCollection<TId> ids, CancellationToken cancellationToken = default);
}
```

In `Customers.Contracts`, a provider exposes only the information that its consumers need.

```csharp
public sealed record CustomerInfo(Guid Id, string DisplayName, string PreferredLanguage);

public interface ICustomerContract : ILookupContract<Guid, CustomerInfo> { }
```

In `Customers.Application`, the optional base class accepts an `IRequester` and two query factories.

```csharp
public sealed class CustomerContract(IRequester requester)
    : LookupContractBase<Guid, CustomerInfo>(
        requester,
        id => new CustomerInfoFindOneQuery(id),
        ids => new CustomerInfoFindManyQuery(ids)),
      ICustomerContract
{
}
```

The factories return `IRequest<TInfo>` and `IRequest<IReadOnlyList<TInfo>>` respectively. Each operation calls `IRequester.SendAsync` once, forwards the cancellation token, and returns the original [Result](../features-results.md). A protected `Requester` supports additional operations. The project owns the queries, handlers, and semantics for missing or duplicate IDs.

For example, `OrderCustomerQueryHandler` injects `ICustomerContract`. It can call `FindAsync` for one preview or `FindManyAsync` for a group. The Customers queries run through configured validation and `ModuleScopeBehavior<,>`. That behavior checks the module of the request type. Custom implementations that bypass Requester take responsibility for their own checks.

### Recommended lookup results

Document these conventions on `ILookupContract` and in the guides. Projects implement them in their own queries. `LookupContractBase` forwards inputs and results unchanged.

| Lookup | Recommended result |
|---|---|
| `FindAsync` | Return the matching DTO on success or a failure with `NotFoundError` for an unknown ID. |
| `FindManyAsync` | Return each matching ID once and omit unknown IDs. Match DTOs by ID because ordering is unspecified. |
| Empty batch or no matches | Return a successful empty list. |
| Either query fails | Preserve the failure, including its messages and errors. |

## Push through Notifier

As a subscriber, I want to react to a public fact independently of other modules. Customers selects the payload and has no reference to subscribers.

Use [Notifier](../features-requester-notifier.md) and the existing [application event conventions](../features-application-events.md). In `Customers.Contracts`, derive `CustomerCreatedNotification` and `CustomerChangedNotification` from `NotificationBase` with a read-only `CustomerInfo` snapshot. Give `CustomerDeletedNotification` only the customer ID. Keep domain events and persistence types private.

Use general entity notifications for changes subscribers can handle alike. When subscribers care about a distinct fact, Customers can instead publish a more specific type such as `CustomerBillingAddressChangedNotification`. Name it for the change and keep the publisher independent of its subscribers. Choose an ID, selected immutable fields, or a snapshot suitable for every handler of that type. Both conventions use the same discovery rules.

Orders and Billing register their own `NotificationHandlerBase<CustomerChangedNotification>` handlers. Each can use the snapshot as it stood at the change. A handler that needs current values can call `ICustomerContract.FindAsync` using the ID. The result can reflect a later change.

### Disabled subscribers

Provide an opt-in `ModuleScopeNotificationHandlerBehavior<,>` through the existing Notifier builder. Its `IsHandlerSpecific()` returns `true`. Resolve the module from the **handler type** through `IModuleContextAccessor`. The notification type identifies Customers even when Billing handles it.

Skip a disabled module's handler and return success for that step. Enabled handlers and handlers with no identifiable module follow the normal pipeline. When configured, this check applies to all notifications independently of contract discovery and the publication method.

## Push through Messaging

Use the host's shared [message broker](../features-messaging.md) when a change should reach explicit message subscribers. Customers defines `CustomerChangedMessage : MessageBase` in `Customers.Contracts`. Orders and Billing each supply an `IMessageHandler<CustomerChangedMessage>`. Configure `AddMessaging` once and declare each pair with `WithSubscription`. Keep the existing broker selection and behaviors.

Customers calls `IMessageBroker.Publish` after an explicit commit. The in-process broker waits for processing and provides no durable storage. The returned `Task` carries no per-handler result. A failure between commit and publication can leave a committed change unannounced. Deferred publication below applies only to Notifier.

## Push through Queueing

Use the host's shared [queue broker](../features-queueing.md) for a change that one handler processes. Customers owns `CustomerLanguageChangedQueueMessage : QueueMessageBase` in `Customers.Contracts`. Billing implements `IQueueMessageHandler<CustomerLanguageChangedQueueMessage>` in its Application layer. Use `AddQueueing` with one `WithSubscription` for that message. The broker rejects a second handler for the same case-insensitive short message key.

Customers calls `IQueueBroker.Enqueue` after a successful explicit commit. A completed enqueue does not confirm handler success. Queueing has no automatic commit hook. An enqueue failure leaves the change committed. Several workers may process different items. A retry may repeat the work.

## Deferred publication

As a handler author, I want to schedule a notification inside a transaction without exposing a change that might roll back.

Keep `INotifier.PublishAsync` immediate. Add the following operation to the Notifier API for any notification, including those outside a module. Existing callers and custom `INotifier` implementations must remain compatible.

```csharp
Task<IResult> PublishAfterCommitAsync<TNotification>(
    TNotification notification,
    PublishOptions options = null,
    CancellationToken cancellationToken = default)
    where TNotification : class, INotification;
```

Inside a Customers handler covered by the [Requester database transaction behavior](../../src/Infrastructure.EntityFramework/Requester/DatabaseTransactionPipelineBehavior.cs), check scheduling before returning success.

```csharp
var scheduled = await notifier.PublishAfterCommitAsync(
    new CustomerChangedNotification(snapshot),
    cancellationToken: cancellationToken);

if (scheduled.IsFailure)
{
    return Result.Failure(scheduled.Messages, scheduled.Errors);
}

return Result.Success();
```

Success here means that the transaction accepted the notification. The handler must be able to finish before the pipeline can commit.

| Situation | Required behavior |
|---|---|
| No active transaction, or an external transaction whose commit DevKit cannot observe | Return a failed result and publish nothing. The caller can use `PublishAsync` after its own successful commit. |
| `DatabaseTransactionPipelineBehavior` owns the transaction | Keep pending notifications in memory for that transaction attempt. Nested requests sharing the same transaction append to the same collection. |
| An attempt ends without a successful commit because of failure, rollback, cancellation, or retry | Discard that attempt's notifications. Keep independent transactions isolated. |
| Successful commit | Detach the successful attempt's collection and publish through Notifier outside the rollback and retry logic. Preserve the supplied publication options. |
| Caller disconnects after commit | Continue dispatch independently of caller cancellation. Application shutdown can still cancel publication. |
| Publication returns a failure or throws after commit | Log the failure with notification type, ID, and available request correlation. Preserve the successful request result and attempt the remaining queued notifications. |

Use the caller's cancellation token for scheduling and the owning transaction. Once commit succeeds, follow the token selection in [`NotifierDetachedExecutor`](../../src/Common.Utilities/Requester/NotifierDetachedExecutor.cs). Pass `IHostApplicationLifetime.ApplicationStopping` to Notifier when available and `CancellationToken.None` otherwise. This choice of token leaves the publication mode unchanged.

The first release supports only transactions owned by this Requester behavior. Do not start a transaction for a notification. Dispatch has no durable delivery guarantee. A process exit after commit can lose pending notifications.

## Contract metadata

As a maintainer, I want to find every known consumer of a public type before I change it. The same information must be available to architecture tests and the dashboard.

Extend [`IModuleRegistry`](../../src/Common.Modules/IModuleRegistry.cs) with a read-only `IReadOnlyList<ModuleContractInfo> Contracts` for the current host. Keep `Modules` and its lifecycle order unchanged. A host without discovered contracts returns an empty collection.

| Record | Member | Meaning |
|---|---|---|
| `ModuleContractInfo` | `ContractType` | The public interface, notification or message `Type`. |
| | `Kind` | `ModuleContractKind.Pull` or `ModuleContractKind.Push`. |
| | `Provider` | The owning `IModule` passed to registration. |
| | `ImplementationType` | The concrete `Type` for Pull. Null for Push. |
| | `Consumers` | A read-only list of `ModuleContractConsumerInfo`, possibly empty. |
| `ModuleContractConsumerInfo` | `Module` | The consuming `IModule`, or null when ownership is unknown. |
| | `ConsumerType` | The concrete type that injects the interface or handles the notification or message. |

Build the consumer list from the completed service registrations so the order of module and handler registration does not matter.

- **Pull** uses direct constructor parameters on registered implementation types. Record the type that injects the discovered interface.
- **Push · Notification** uses registered `INotificationHandler<TNotification>` implementations, including handlers derived from `NotificationHandlerBase<TNotification>`.
- **Push · Message** uses the `MessageSubscriptionRegistration` records that `WithSubscription` adds to this host's service collection. Match the exact message type and resolve ownership from the handler type. Exclude scanned-only handlers, runtime subscription changes and declarations from other hosts. The registry never reads the process-wide broker list.
- **Push · Queue** reads `IQueueSubscriptionSource` from the existing `QueueingRegistrationStore` instance. Match exact message and handler types from the final host declarations. Preserve unconsumed contracts and exclude handlers found only by scanning. Discovery neither starts the broker nor creates a second subscription list.
- Resolve ownership with the configured module context accessors. Retain the concrete type when resolution fails. **Unknown module** is a display label only.
- Deduplicate by contract, consuming module, and consumer type. Keep distinct types even when they share a short name. Use the same records for both directions of navigation.

Record direct dependencies only. Do not follow chains of service constructors, instantiate services, or execute factories. Dependencies hidden inside factories or dynamic service lookups can be absent. A recorded dependency says a type is registered. It does not prove that the type ran or that its module is enabled.

## Modules dashboard

As a developer or operator, I want to inspect the modules in this host, find which modules depend on a contract, and trace a consumer back to its provider.

### Navigation and access

Add **Modules** to the [dashboard](../features-presentation-dashboard.md) under the `bdk` group alongside **System**. Use page key `modules`, group order `0`, and the existing [Modules icon](../assets/features/modules.svg). The overview card shows the module total and the enabled and disabled counts. It opens the module list.

Use the existing page provider, endpoint group, RazorSlice layout, and access rules. Build all links and fragments from the configured dashboard group path. Respect `DisablePages("modules")` for navigation and the card. Enforce the host's dashboard authorization on direct requests too.

| Routed tab | Path relative to the dashboard group | Purpose |
|---|---|---|
| **Overview** | `/modules` | List every selected module in registry order and inspect its provided and consumed contracts. |
| **Contracts** | `/modules/contracts` | Find a contract and expand its consumers, grouped by module. |

The page reads only the current host's registry. Label the relationships as **Registered dependencies** so readers can distinguish them from observed calls. Opening the page must never instantiate application handlers, execute lookups, publish notifications, or change module state. Exclude configuration values, DTO contents, and notification payloads.

### Overview

Show every module, including disabled modules and those with no contract dependencies. Use a complete table with expandable rows. In this example, Customers and Orders provide contracts to each other. Billing is disabled but its handler remains registered.

| Module | State | Provides | Consumes |
|---|---|---:|---:|
| Customers | Enabled | 4 | 1 |
| Orders | Enabled | 1 | 2 |
| Billing | Disabled | 0 | 1 |

Show the concrete module type, assembly name and version, registration status and priority in the expanded row. Use the registry's priority and name order. Show **Registered** only when the current host has completed registration for that type. [`IModule.IsRegistered`](../../src/Common.Modules/IModule.cs) can reflect registration in another host.

**Provides** counts distinct public contracts owned by the module. **Consumes** counts distinct contracts from other modules used by its registered types. Two Orders types injecting the same contract count once. Expand a module to see the following information when available.

- Under **Provided contracts**, list each contract, its kind, and the number of known consuming modules. Show unattributed consumers separately.
- Under **Consumed contracts**, group dependencies by provider. Each entry shows its kind, contract name, and local consuming types.

Select a contract in either list to open its expanded **Contracts** entry. For Customers, Orders appears as both a consumer of `ICustomerContract` and the provider of `IOrderContract`. Keep each direction visible. If neither list has entries, keep the module details visible and show a short empty state.

### Contracts

Show one entry per public contract with its provider, kind, and name. Label **Push · Notification**, **Push · Message** and **Push · Queue** separately in both views. Include all three under the **Push** filter. Allow filtering by provider, consuming module, kind, and partial contract name. Include **Unknown module** in the consumer filter when applicable. Filtering narrows the matching contracts. Expanding one still shows all its consumers.

The following example uses the same registrations as **Overview**.

```text
Customers
  ICustomerContract                         Pull
    Implementation    CustomerContract
    Orders            OrderCustomerQueryHandler
                      OrderCustomerService

  CustomerChangedNotification               Push · Notification
    Orders            OrderPreviewHandler
    Billing (disabled) InvoicePreviewHandler

  CustomerCreatedNotification               Push · Notification   No known consumers
  CustomerDeletedNotification               Push · Notification   No known consumers

Orders
  IOrderContract                            Pull
    Implementation    OrderContract
    Customers         CustomerOrderHistoryQueryHandler
```

`OrderCustomerService` appears because it injects `ICustomerContract` directly. An `OrderSummaryQueryHandler` that injects only `OrderCustomerService` does not appear under that contract.

Selecting **Billing** opens its **Overview** row with `CustomerChangedNotification` under **Consumed contracts**. Selecting **Customers** on that notification opens the provider. Keep consumers with unresolved ownership under **Unknown module** with their concrete types and no module link. An empty consumer list displays **No known consumers**.

Use full type identity for selection and grouping. Shorten long names with the shared `Shortener` and keep full names accessible in details. Use query parameters for shareable selections. Follow the shared routed tab, **Apply**, **Reset**, and refresh conventions. Keep selection and expanded rows on refresh. Both tabs show complete registration lists without pagination.

### Availability and accessibility

| Host or view state | Page behavior |
|---|---|
| No module registry | Omit the sidebar entry and card. An authorized direct visit reports that module information is unavailable. |
| Registry with no modules | Show **No modules registered**. |
| Modules without public contracts | Show normal module information. **Contracts** reports **No public contracts registered**. |
| No filter matches | Show **No matching contracts** and keep **Reset** available. |
| Contract metadata read fails | Keep general module information visible. Show **Unavailable** for affected counts and details. |

Keep controls keyboard accessible. Use text for state and kind, preserve focus when expanding rows, and wrap long type names in narrow details. Follow the shared light, dark, and monochrome themes.

## Guides, reference documentation, and MCP guidance

Update the published guidance and the guidance bundled with `bdk` in the same release as the implementation. Use the final API signatures and the same Customers, Orders, and Billing example throughout.

| Material | Required update |
|---|---|
| [Inter-Module Communication with Contracts](../site/decisions-module-communication.md) | Keep the Pull and Push decision guide short. Explain reciprocal dependencies through separate Contracts projects and link to Appendix B for implementation and the Modules page for inspection. |
| [Modules, Appendix B](../features-modules.md#appendix-b-inter-module-communication-using-contracts) | Show how to move from manual registration to discovery with two assembly markers. Cover custom interfaces, recommended lookup results, general and specific change notifications, subscriber scope, and inspection through `IModuleRegistry.Contracts`. |
| [Messaging](../features-messaging.md) and [Scenario 3](../features-modules.md#scenario-3-change-messages-push) | Show how one host broker dispatches a change to independently subscribed modules. Explain the scope of subscription metadata and the explicit commit boundary. |
| [Queueing](../features-queueing.md) and [Scenario 4](../features-modules.md#scenario-4-queued-work-push) | Show one responsible handler, commit before enqueue, safe retries and Queueing Overview with or without modules. |
| [Requester or Notifier](../site/decisions-requester-vs-notifier.md), [Requester and Notifier](../features-requester-notifier.md), and [Application Events](../features-application-events.md) | Distinguish immediate publication from scheduling. Cover supported transactions, a missing transaction, rollback, caller cancellation, and failure after commit. Show deferred publication independently of modules. |
| [Presentation Dashboard](../features-presentation-dashboard.md) | Document the page key, both views, and current screenshots. Trace one contract to its consuming types and back. Explain disabled modules, unknown ownership, and the limits of static discovery. |
| [CLI MCP reference](../features-cli-mcp.md#inter-module-communication-guidance) | Update the `bdk_guidance_get` examples and the links to the embedded feature documentation. |

Extend the [existing MCP guidance topics](../../src/Presentation.Cli/Mcp/McpGuidanceTools.cs). Keep `module_communication` as the entry point for Pull and Push. Update its steps, examples, and question matching for `AddModuleContracts`, reciprocal dependencies, and contract inspection. Align `modules`, `queueing`, `requester_notifier`, `application_events`, and `dashboard` with the same behavior. Agents must be able to find the built-in Modules page and learn when `PublishAfterCommitAsync` can succeed.

Preserve existing topic IDs, aliases, and `bdk_docs_get` follow-ups. Keep the [tool catalog](../../src/Presentation.Cli/Mcp/McpToolCatalog.cs) and embedded references in sync. The guidance must work offline without access to the repository or published site.

## Acceptance criteria

Use isolated test hosts for framework checks. Demonstrate the working flow in an existing modular application. The fictional Customers, Orders and Billing registrations illustrate what a developer should see on the dashboard.

| Area | Acceptance checks |
|---|---|
| Discovery | Adding `IAddressContract`, its implementation, and `AddressChangedNotification` requires no registration edit. Unrelated types and assemblies remain untouched. Repeating registration produces one mapping. Conflicts or missing implementations fail with actionable type names. |
| Contract shape | Add a single-operation `ICustomerBillingContract` beside `ICustomerContract`. Both resolve and list their own consumers independently. No batch method or additional registration is required. |
| Dependency injection | Omit a provider and verify that an optional parameter gets its default while required resolution fails. A disabled provider still resolves. Replace a discovered service in a test host and verify that the substitute runs and ownership stays with the provider. |
| Pull | Single and batch requests each invoke their own query once. Verify the configured pipeline, original cancellation token, and unchanged results. Exercise missing and duplicate IDs and empty input in the test queries. Verify that the base class preserves a project's different result semantics. |
| Push | Discover both general and specific notifications. With the subscriber behavior enabled, disabling Billing skips its handler while Orders runs. An unattributed handler still runs. Ordinary notifications work without contract discovery. |
| Push through Messaging | Publish a committed change through one broker to zero, one or two subscribers. Only declared pairs appear under the discovered message. Verify host-specific metadata, unknown ownership, duplicate declarations and the shared Push filter. |
| Push through Queueing | Test successful and aborted commits, one registered handler, duplicate declarations, conflicting keys, removal, unknown ownership, registration order and host isolation. Check both dashboards. Queueing Overview must preserve broker controls and show unreported declarations as read-only even without modules. |
| Scheduling | Immediate publication remains available. Deferred publication without a supported transaction fails without dispatch. Nested requests sharing a transaction publish only after its owner commits. Rollback and abandoned retry attempts publish nothing. |
| Cancellation | Cancel the caller after commit and verify dispatch still runs with the shutdown token. Without a host lifetime service, verify dispatch uses `CancellationToken.None`. |
| Publication failure | Given two queued notifications, a failure result or exception from the first produces a correlated log entry. The second is attempted. The successful request result and committed change stand, with no replay of the transaction. |
| Reciprocal dependencies | Build two providers with independent Contracts projects. Register them in either order. Exercise a lookup, a change notification and a notification in the opposite direction. The registry and dashboard show each provider and its direct consumers. |
| Registry | Duplicate registrations add no duplicate consumer. Unknown consumers retain their type. Two hosts in one process see only their own registrations. |
| Dashboard | Compare the registered contracts and consumers with the rendered rows. Include only direct callers. Verify that navigation from a consumer to a provider and back preserves the contract identity. No contract or handler runs during inspection. |
| Access and rendering | Test a custom dashboard path, direct access under the host policy, hidden navigation, all empty and unavailable states, keyboard navigation, and long type names at narrow widths. |
| Independent adoption | A host with modules and no contract registrations can inspect **Overview**. A host without modules can defer an ordinary notification. A host without EF Core can register and consume contracts and publish immediately. |
| Guides and reference docs | Build the documentation site. Follow the guide links to Appendix B and the Modules page. Verify the registration and publication examples against the implemented APIs. |
| MCP guidance | Extend the [CLI guidance tests](../../tests/Presentation.UnitTests/Cli/McpModuleCommunicationGuidanceTests.cs). Check topic discovery, direct topic lookup, and natural-language questions about contract consumers and publishing after commit. Verify that `bdk_docs_get` returns the updated embedded documentation offline. |

## Release boundaries

Ship both features and the read-only Modules page together. The release includes unit and integration coverage, a working flow in an existing application, and the [guides, reference documentation, and MCP guidance](#guides-reference-documentation-and-mcp-guidance).

Runtime usage tracking, module administration, automatic entity change publication, generated queries, and support for other transaction mechanisms remain outside this release.
