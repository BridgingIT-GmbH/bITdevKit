<img class="bdk-doc-icon" src="assets/features/modules.svg" width="32" height="32" alt="" align="right">

# Modules

> Structure modular monoliths as independently configurable feature modules within one host.

[TOC]

## Overview

The `Modules` feature in bITdevKit supports modular monoliths: applications organized into feature modules within one host and repository. A module owns service registration, can contribute middleware and, for web modules, can map endpoints. Teams can use those lifecycle boundaries to keep business logic, data access and presentation code grouped by domain.

The feature also provides configuration binding, module enablement and request-context resolution. Modules can use other bITdevKit components, including Requester, Notifier and repositories, through normal dependency injection.

Modules running in the same host process can use [module contracts](#appendix-b-inter-module-communication-using-contracts) to look up data on demand (Pull) or announce changes (Push).

### Background

A modular monolith combines a single deployment, shared runtime and unified codebase with explicit internal boundaries. Dividing an application into modules aligned with business domains can reduce accidental coupling and make ownership clearer. These boundaries still depend on the application design: the Modules feature supplies lifecycle and context mechanisms, but it does not enforce data or source-code isolation.

## Challenges

In a growing monolith, service registration, middleware, endpoints and configuration can become difficult to associate with the feature that owns them. Disabling a feature or identifying the active feature for an HTTP request or an in-process request also requires consistent conventions.

## Solution

Define each feature as an `IModule` or `IWebModule`. Select known modules explicitly with `WithModule<TModule>()`, or discover modules from named assemblies. The host registers selected modules, runs their application-pipeline hooks and maps web-module routes. Configuration controls whether a module is enabled, while context accessors resolve a module from an HTTP request or .NET type. Disabled modules can then be rejected by HTTP middleware or a Requester/Notifier pipeline behavior.

## Key Features

- **Module lifecycle**: Use `Register`, `Use` and, for web modules, `Map` to group startup responsibilities.
- **Explicit registration**: Use `WithModule<TModule>()`, `WithModule(Type)` or `WithModule(IModule)` without relying on assembly discovery or load order.
- **Host isolation**: Resolve `IModuleRegistry` to inspect the selected modules for one host.
- **Assembly discovery**: Use `DiscoverModulesFrom<TMarker>()` or the assembly-scanning `AddModules` overload when a host must find every constructible module in an assembly.
- **Configuration binding**: Bind and validate settings from the `Modules:{module-name}` configuration section.
- **Module enablement**: Set `Modules:{module-name}:Enabled` to `false` to mark a module as disabled.
- **Request context**: Resolve a module from the `ModuleName` header or query parameter, a module segment in the path or a configured API path selector.
- **Type context**: Resolve a module from a request type's assembly metadata or namespace.
- **Diagnostics**: Add the module name to logging scopes, tracing baggage, metrics tags and HTTP response headers.
- **Pipeline integration**: Reject Requester and Notifier operations associated with disabled modules by using `ModuleScopeBehavior<,>`.

## Architecture

The `Modules` feature centers on the `IModule` and `IWebModule` interfaces. `IModule.Register` adds services, `IModule.Use` contributes to the application pipeline and `IWebModule.Map` contributes routes.

Each service collection owns one `IModuleRegistry`. Every `WithModule` overload selects a module through that registry and then uses one registration operation. The operation applies enablement, registers the module and its `ActivitySource`, and calls `Register` once for that host. `UseModules` and `MapModules` resolve the registry from the built application. Both methods use the same instances that ran `Register`.

The registry orders modules by ascending `Priority`, then by `Name` with ordinal-ignore-case comparison. Registering the same instance or selecting an already selected type is idempotent. Registering a second instance of the same type fails because `WithModule` is not a replacement API. Different module types cannot use the same name, including names that differ only by case.

Explicit registration does not scan assemblies. If the registry does not contain the exact type, `WithModule<TModule>()` and `WithModule(Type)` create it through `Factory.Create`. The type must be a concrete, closed `IModule` with a public parameterless constructor. Activation failures throw an `InvalidOperationException` that identifies the module type.

Reflection discovery is separate. Use `DiscoverModulesFrom<TMarker>()` inside the registration callback to scan the marker's assembly. The assembly-scanning `AddModules` overload remains available. If that overload receives no assemblies, it scans the assemblies loaded at the time of the call. Every discovered instance enters the same registration operation as an explicitly selected module.

`ModuleBase` derives the default module name by removing `Module` from the class name and converting the result to lowercase. For example, `CustomerModule` is named `customer`, so its configuration section is `Modules:customer`. The registry applies `Modules:{module-name}:Enabled` before `Register`. The same value is therefore visible in `Register`, `Use` and `Map`. Registration and lifecycle callbacks still run for disabled modules, while context-aware middleware and behaviors reject work associated with a disabled module.

`IModule.IsRegistered` remains available as compatibility metadata, but the registry does not use it to decide whether to call `Register`. Reusing one module instance in two hosts calls `Register` once in each host. Module activity listeners follow host lifetime and share one process-wide callback while one or more module hosts are running.

`RequestModuleMiddleware`, installed by `UseRequestModuleContext`, resolves an HTTP request's module. For a resolved module, it adds the module name to the log scope, activity baggage, response headers and request items. `ModuleScopeBehavior<,>` performs the corresponding enablement check for Requester and Notifier operations whose request type can be associated with a module.

```mermaid
sequenceDiagram
    participant Client
    participant Middleware as RequestModuleMiddleware
    participant Endpoint as ASP.NET Core endpoint
    participant Services as Module services

    Client->>Middleware: HTTP Request (e.g., /api/customers)
    Middleware->>Middleware: Resolve module context
    alt Module Enabled
        Middleware->>Endpoint: Continue request pipeline
        Endpoint->>Services: Execute operation
        Services-->>Endpoint: Result
        Endpoint-->>Middleware: HTTP response
        Middleware-->>Client: HTTP Response
    else Module Disabled
        Middleware-->>Client: ModuleNotEnabledException
    end
```

## Use Cases

Use modules to group domain-aligned features such as customer and order management, to keep feature-specific startup code together or to make a feature unavailable through configuration. Module context is also useful for adding a feature identifier to logs and traces. A modular structure can make later extraction into a separate service easier, but extraction and independent deployment are not provided by this feature.

## Basic Usage

Start by defining a module class and configuring the application host. The following example shows a `CustomerModule` for managing customer data.

### Module definition and setup

```csharp
public class CustomerModule : WebModuleBase
{
    public override IServiceCollection Register(
        IServiceCollection services,
        IConfiguration configuration = null,
        IWebHostEnvironment environment = null)
    {
        var moduleConfiguration = this.Configure<CustomerModuleConfiguration, CustomerModuleConfiguration.Validator>(services, configuration);

        services.AddSqlServerDbContext<CustomerDbContext>(o => o
            .UseConnectionString(moduleConfiguration.ConnectionStrings["Default"])
            .UseLogger())
            .WithDatabaseMigratorService(o => o
                .Enabled(environment.IsLocalDevelopment())
                .DeleteOnStartup(environment.IsLocalDevelopment()));

        services.AddEntityFrameworkRepository<Customer, CustomerDbContext>()
            .WithBehavior<RepositoryLoggingBehavior<Customer>>()
            .WithBehavior<RepositoryAuditStateBehavior<Customer>>();

        services.AddEndpoints<CustomerEndpoints>();

        return services;
    }

    public override IApplicationBuilder Use(
        IApplicationBuilder app,
        IConfiguration configuration = null,
        IWebHostEnvironment environment = null)
    {
        return app;
    }

    public override IEndpointRouteBuilder Map(
        IEndpointRouteBuilder app,
        IConfiguration configuration = null,
        IWebHostEnvironment environment = null)
    {
        return app;
    }
}
```

Configure the module in `appsettings.json`:

```json
{
  "Modules": {
    "customer": {
      "Enabled": true,
      "ConnectionStrings": {
        "Default": "Server=(localdb)\\MSSQLLocalDB;Database=customers;Trusted_Connection=True"
      }
    }
  }
}
```

Define a configuration class and validator:

```csharp
public class CustomerModuleConfiguration
{
    public IReadOnlyDictionary<string, string> ConnectionStrings { get; set; }

    public class Validator : AbstractValidator<CustomerModuleConfiguration>
    {
        public Validator()
        {
            RuleFor(c => c.ConnectionStrings)
                .NotNull().NotEmpty()
                .Must(c => c.ContainsKey("Default"))
                .WithMessage("Connection string 'Default' is required");
        }
    }
}
```

Register the module in the host:

```csharp
var builder = DevKitWebApplication.CreateBuilder(args)
    .AddConfiguration()
    .AddLogging()
    .AddModules(modules => modules
        .WithModule<CustomerModule>());

var app = builder.Build();
app.UseRequestModuleContext();
app.UseModules();
app.MapModules();
app.MapEndpoints();
app.Run();
```

With the module enabled, `GET /api/customers/{id}` reaches `CustomerEndpoints`. `MapHttpOk` converts a successful result to HTTP 200 and maps a failed result to the configured HTTP error response instead of reading a missing value.

To inspect the modules selected for this host, resolve its read-only registry:

```csharp
var registry = app.Services.GetRequiredService<IModuleRegistry>();

foreach (var module in registry.Modules)
{
    Console.WriteLine($"{module.Priority}: {module.Name}");
}
```

### Discovering modules

Use explicit registration when the host knows the module type. It is deterministic and does not depend on assembly load order.

Use reflection discovery when the host must register every module in an assembly:

```csharp
var builder = DevKitWebApplication.CreateBuilder(args)
    .AddConfiguration()
    .AddLogging()
    .AddModules(modules => modules
        .DiscoverModulesFrom<CustomerModule>());
```

Discovery has the same construction requirements and duplicate checks as explicit registration. It does not create a second set of web modules for `Map`.

### Defining endpoints

Define module-specific endpoints using minimal APIs:

```csharp
public class CustomerEndpoints : EndpointsBase
{
    public override void Map(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("api/customers").WithTags("Customers");

        group.MapGet("/{id:guid}", async (IRequester requester, Guid id) =>
        {
            var result = await requester.SendAsync(new CustomerFindOneQuery(id.ToString()));
            return result.MapHttpOk();
        }).WithName("Customers.GetById");

        group.MapPost("", async (IRequester requester, CustomerModel model) =>
        {
            var result = await requester.SendAsync(new CustomerCreateCommand(model));
            return result.MapHttpCreated(value => $"/api/customers/{value.Id}");
        }).WithName("Customers.Create");
    }
}
```

Register endpoints in the module:

```csharp
services.AddEndpoints<CustomerEndpoints>();
```

### Scoping requests

Install `RequestModuleMiddleware` to resolve module context for HTTP requests:

```csharp
app.UseRequestModuleContext();
```

For commands and queries, apply the `ModuleScopeBehavior`:

```csharp
services.AddRequester()
    .AddHandlers()
    .WithBehavior(typeof(ModuleScopeBehavior<,>));
```

The behavior rejects a command, query or notification when its request type resolves to a disabled module. If no accessor resolves the type, the operation continues with the module name `UnknownModule`.

### Feature toggling

Toggle modules by setting the `Enabled` property in `appsettings.json`:

```json
{
  "Modules": {
    "customer": {
      "Enabled": false
    }
  }
}
```

When middleware or `ModuleScopeBehavior<,>` resolves a disabled module, it throws `ModuleNotEnabledException`. Disabling a module does not skip its `Register`, `Use` or `Map` callback.

## Best practices

- Align modules with business domains (e.g., customers vs. orders) for clear boundaries.
- Use separate database contexts or schemas to isolate module data.
- Keep shared utilities outside domain modules when they do not have a clear domain owner.
- Use environment-specific configuration when module availability differs by environment.
- Test module registration, middleware and endpoint mapping independently where practical.
- Keep cross-module dependencies explicit if later extraction is a requirement.
- Use strongly-typed configurations with validation to prevent runtime errors.

## Appendix A: Comparison with microservices

### Summary

Modules in a monolith contrast with microservices, which are independently deployable services. Both aim to separate concerns, but they differ in deployment and complexity.

### Characteristics

#### Modular monolith

- **Approach**: Single deployment with logically separated modules, sharing a runtime and repository.
- **Strengths**: Simplifies deployment, reduces distributed system complexity, supports parallel development.
- **Considerations**: Shared resources may cause contention, requires careful boundary design.

#### Microservices

- **Approach**: Independent services with separate deployments and databases.
- **Strengths**: Scales independently, isolates failures, allows polyglot persistence.
- **Considerations**: Increases operational complexity due to a network involved, requires distributed system expertise.

### Tradeoffs

- **Deployment**: Modular monoliths deploy as a single unit, simplifying operations but limiting independent scaling. Microservices deploy separately, enabling fine-grained scaling but requiring orchestration.
- **Complexity**: Modules reduce distributed system challenges, while microservices introduce network latency and consistency issues.
- **Development**: Modules support parallel work within one repo, while microservices require cross-team coordination.
- **Migration**: Modules can be extracted to microservices, providing a transition path.

### Practical considerations

Choose modules when one deployment and runtime fit the operational requirements but explicit feature boundaries are still useful. Choose separate services when independent deployment, scaling or failure isolation justify the additional network and operational concerns. The Modules feature does not automate a later migration; it provides lifecycle boundaries that can support one.

## Appendix B: Inter-module communication using contracts

Module contracts support **in-process communication in a modular monolith**. The provider and its consumers must run in the same application host and process. Referencing the same `.Contracts` assembly in separate hosts shares only the type definitions.

### Problem

Customers owns customer information. Orders needs a display name for an order preview. Billing needs the customer's preferred language for an invoice preview. Both modules may need to react when those details change.

If Orders builds a display name from the `Customer` domain entity, renaming a property in Customers can break Orders. Using a Customers repository or `DbContext` ties Orders to how Customers stores and retrieves data. Calling an internal application service forces Customers to preserve that service's interface for external callers.

### Recommended approach

Each module can have one optional `.Contracts` project. It defines the module's public API for other modules. The providing module retains exclusive ownership of its data and maintains the contracts for lookups, notifications, broker messages and queued work.

Orders and Billing depend explicitly on `Customers.Contracts`. Customers can change its domain model, queries and persistence independently as long as it preserves the contract. These are recommended conventions based on [ADR-0003](./adr/0003-modular-monolith-architecture.md). The Modules feature does not enforce project references.

### Communication scenarios

For Pull, the host resolves `ICustomerContract` to `CustomerContract` in `Customers.Application`. For Push, choose how many modules need to react. Notifier and Messaging can reach several handlers. Queueing assigns the work to one handler. Customers defines all four public contracts in `Customers.Contracts`.

```mermaid
flowchart TB
    accTitle: Pull and Push in the same application process
    subgraph pull["Pull on demand"]
        direction LR
        Orders[Orders.Application] -->|"ICustomerContract.FindAsync(id)<br/>defined in Customers.Contracts"| Customers[Customers.Application]
        Customers -.->|"Result#lt;CustomerInfo#gt;"| Orders
    end
    subgraph push["Push via Notifier"]
        direction LR
        Publisher[Customers.Application] -->|"CustomerChangedNotification<br/>defined in Customers.Contracts"| INotifier
        INotifier --> OrdersHandler[Orders handler]
        INotifier --> BillingHandler[Billing handler]
    end
    subgraph messages["Push via the shared message broker"]
        direction LR
        Producer[Customers.Application] -->|"CustomerChangedMessage<br/>defined in Customers.Contracts"| IMessageBroker
        IMessageBroker --> OrdersSubscriber[Orders subscriber]
        IMessageBroker --> BillingSubscriber[Billing subscriber]
    end
    subgraph queue["Push via the shared queue broker"]
        direction LR
        Enqueuer[Customers.Application] -->|"CustomerLanguageChangedQueueMessage<br/>defined in Customers.Contracts"| IQueueBroker
        IQueueBroker --> BillingWorker[Billing queue handler]
    end
    pull ~~~ push ~~~ messages ~~~ queue
```

| Aspect | [Data retrieval (Pull)](#scenario-1-on-demand-data-retrieval-pull) | [Change notifications (Push)](#scenario-2-change-notifications-push) | [Change messages (Push)](#scenario-3-change-messages-push) | [Queued work (Push)](#scenario-4-queued-work-push) |
|---|---|---|---|---|
| Purpose | Read current data | Announce a change | Publish a change | Queue one reaction |
| Initiator | Orders | Customers | Customers | Customers |
| Mechanism | `ICustomerContract` | `INotifier.PublishAsync` | `IMessageBroker.Publish` | `IQueueBroker.Enqueue` |
| Direction | Caller to provider and back | Provider to handlers | Provider through broker to subscribers | Provider through queue to worker |
| Consumers | One caller | Zero or more handlers | Zero or more subscribers | One logical handler per type |
| Typical use | Resolve customer IDs | Check a publication result | Reach Orders and Billing through subscriptions | Render an invoice preview in Billing |

Use Pull when a handler needs current data. Use Push when a committed change triggers work. Choose Notifier for its `IResult` or deferred publication support. Choose Messaging for independent broker subscriptions. Choose Queueing when one handler owns the work and the producer can continue after enqueueing it.

### Project structure and dependencies

Expose only the entities and operations that consumers need. Start with one contract interface per exposed entity. Keep its data transfer objects (DTOs), notifications and messages in the same folder.

```text
Modules/
  Customers/
    Customers.Domain/
    Customers.Application/
    Customers.Infrastructure/
    Customers.Presentation/
    Customers.Contracts/
      Customers/
        ICustomerContract.cs
        CustomerInfo.cs
        CustomerCreatedNotification.cs
        CustomerChangedNotification.cs
        CustomerDeletedNotification.cs
        CustomerChangedMessage.cs
        CustomerLanguageChangedQueueMessage.cs
      Addresses/
        IAddressContract.cs
        AddressInfo.cs
        AddressCreatedNotification.cs
        AddressChangedNotification.cs
        AddressDeletedNotification.cs

  Orders/
    Orders.Domain/
    Orders.Application/
    Orders.Infrastructure/
    Orders.Presentation/

  Billing/
    Billing.Domain/
    Billing.Application/
    Billing.Infrastructure/
    Billing.Presentation/
```

Each arrow points to a referenced project. `Orders.Application` and `Billing.Application` reference `Customers.Contracts` without referencing any internal Customers project.

```mermaid
flowchart LR
    Orders[Orders.Application] --> Contracts[Customers.Contracts]
    Billing[Billing.Application] --> Contracts
    Application[Customers.Application] --> Contracts
    Presentation[Customers.Presentation] --> Application
    Presentation --> Contracts
```

Keep the Contracts project independent of its module's internal projects and of other modules' Contracts projects. Reference only the packages needed by the public types. In this example, `BridgingIT.DevKit.Common.Utilities` provides `NotificationBase` and references `BridgingIT.DevKit.Common.Results` for `Result<T>`. The message examples use `MessageBase` from `BridgingIT.DevKit.Application.Messaging` and `QueueMessageBase` from `BridgingIT.DevKit.Application.Queueing`.

### Namespace and naming conventions

Use `<Solution>.Contracts.Modules.<ModuleName>` for every contract type in a module. Files in both `Customers/` and `Addresses/` declare `MyApp.Contracts.Modules.Customers`. If Orders and Billing later expose contracts, their namespaces are `MyApp.Contracts.Modules.Orders` and `MyApp.Contracts.Modules.Billing`.

| Artifact | Convention | Example |
|---|---|---|
| Contracts project | `<Module>.Contracts` | `Customers.Contracts` |
| Contract interface | `I<Entity>Contract` | `ICustomerContract` |
| Contract implementation | `<Entity>Contract` | `CustomerContract` |
| Data transfer model | `<Entity>Info` | `CustomerInfo` |
| Created notification | `<Entity>CreatedNotification` | `CustomerCreatedNotification` |
| Changed notification | `<Entity>ChangedNotification` | `CustomerChangedNotification` |
| Deleted notification | `<Entity>DeletedNotification` | `CustomerDeletedNotification` |
| Change message | `<Entity>ChangedMessage` | `CustomerChangedMessage` |
| Queue message | `<Entity><Change>QueueMessage` | `CustomerLanguageChangedQueueMessage` |

### Layer dependencies

Allow only the consuming module's Application layer to reference another module's Contracts project. Use architecture tests to check these dependencies.

| Consuming project | Reference to `Customers.Contracts` |
|---|---|
| `Orders.Domain` | Not allowed |
| `Orders.Application` | Allowed |
| `Orders.Infrastructure` | Not allowed |
| `Orders.Presentation` | Not allowed |
| `Orders.Contracts` | Not allowed |
| `Billing.Application` | Allowed |

Application handlers coordinate calls and map incoming DTOs to local models. For example, an order can store a `CustomerId` and leave `CustomerInfo` out of its domain model. Infrastructure handles local technical concerns. Presentation calls its own Application layer. Each module's public contracts remain self-contained.

On the provider side, `Customers.Application` references `Customers.Contracts` to implement the interfaces. The module's composition root in `Customers.Presentation` can reference its own contracts to register the implementations with dependency injection.

### Scenario 1 - On-demand data retrieval (Pull)

Orders calls `FindAsync` for one order preview or `FindManyAsync` for a list of orders. Its handlers map each `CustomerInfo` to the local `OrderCustomer` model. Customers implements `ICustomerContract` and keeps both queries inside `Customers.Application`.

```mermaid
flowchart TB
    accTitle: Orders calls the interface that Customers implements
    Orders["Orders.Application<br/>Order query handlers"] -->|map CustomerInfo to| Local[OrderCustomer]
    Orders -->|"FindAsync(id)<br/>FindManyAsync(ids)"| Contract["Customers.Contracts<br/>ICustomerContract"]
    Customers["Customers.Application<br/>CustomerContract"] -.->|implements| Contract
    Customers -->|via IRequester| Queries["CustomerInfoFindOneQuery<br/>CustomerInfoFindManyQuery"]
```

#### Define the public contract

In `Customers.Contracts`, define the immutable snapshot and the operations available to consumers.

```csharp
namespace MyApp.Contracts.Modules.Customers;

public sealed record CustomerInfo(Guid Id, string DisplayName, string PreferredLanguage);

public interface ICustomerContract : IModuleContract
{
    Task<Result<CustomerInfo>> FindAsync(
        Guid id,
        CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<CustomerInfo>>> FindManyAsync(
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken = default);
}
```

Define how the contract handles missing IDs. In this example, `FindAsync` returns `Result<CustomerInfo>.Failure<NotFoundError>()` for an unknown ID. `FindManyAsync` returns each matching customer once and omits unknown IDs. Match results by `Id` regardless of their order.

#### Implement and register the contract

In `Customers.Application`, implement `CustomerContract` as a thin facade over two internal [queries](./features-application-commands-queries.md). The queries derive from `RequestBase<CustomerInfo>` and `RequestBase<IReadOnlyList<CustomerInfo>>`. Their handlers project customer data into `CustomerInfo`.

```csharp
namespace MyApp.Application.Modules.Customers;

public sealed class CustomerContract(IRequester requester) : ICustomerContract
{
    public Task<Result<CustomerInfo>> FindAsync(
        Guid id,
        CancellationToken cancellationToken = default) =>
        requester.SendAsync(
            new CustomerInfoFindOneQuery(id), cancellationToken: cancellationToken);

    public Task<Result<IReadOnlyList<CustomerInfo>>> FindManyAsync(
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken = default) =>
        requester.SendAsync(
            new CustomerInfoFindManyQuery(ids), cancellationToken: cancellationToken);
}
```

Keep both queries and handlers in `Customers.Application`. Calling `IRequester.SendAsync` runs each query through the [configured Requester pipeline](./features-requester-notifier.md), including any applicable validation and module scope behaviors.

#### Register the module once

Existing `AddScoped<ICustomerContract, CustomerContract>()` registrations can stay manual. To include a provider in discovery, mark its public Pull interfaces with `IModuleContract` and replace those individual registrations in [`CustomerModule.Register`](#module-definition-and-setup) with one call.

```csharp
services.AddModuleContracts<ICustomerContract, CustomerContract>(this);
```

The first type identifies the Contracts assembly. The second identifies the Application assembly. These references load both assemblies regardless of their names. Adding an interface, notification or message to these assemblies requires no change to the provider's registration.

For markers supplied as `Type` values, pass an ordered pair or a collection of exactly two types. Choose one form per provider.

```csharp
services.AddModuleContracts([typeof(ICustomerContract), typeof(CustomerContract)]);
```

Inside `IModule.Register`, DevKit uses the module being registered as the owner when you omit it. Outside that call, pass the registered module instance explicitly, for example `services.AddModuleContracts(contractsMarker, applicationMarker, customerModule)`. The same ownership rule applies to all three forms.

- Each public, closed interface derived from `IModuleContract` needs exactly one concrete implementation in the selected Application assembly. Discovery registers it as scoped. Missing or ambiguous implementations and conflicting ownership fail registration.
- Each public, concrete, closed class implementing `INotification`, `IMessage` or `IQueueMessage` in the Contracts assembly appears as a Push contract. A Push-only module can use any of these types as its first marker and a local Application type as its second. Configure [Notifier handlers](#register-the-handlers), [message subscriptions](#subscribe-on-the-hosts-shared-broker) and [queue subscriptions](#subscribe-one-queue-handler) separately.
- Keep ordinary DI semantics. For example, a test host can call `services.Replace(ServiceDescriptor.Scoped<ICustomerContract, TestCustomerContract>())` after module registration. The registry describes the discovered implementation. A direct call through DI has no automatic enablement check. Requester applies its configured module scope behavior to the provider query.

For the two standard operations, the following declarations can replace the explicit interface and facade above. A narrow, custom interface can inherit `IModuleContract` directly. Use one interface per entity by default and split it when consumers need distinct APIs.

```csharp
public interface ICustomerContract : ILookupContract<Guid, CustomerInfo> { }

public sealed class CustomerContract(IRequester requester)
    : LookupContractBase<Guid, CustomerInfo>(requester,
        id => new CustomerInfoFindOneQuery(id),
        ids => new CustomerInfoFindManyQuery(ids)), ICustomerContract;
```

The base class forwards the IDs and cancellation token to project-owned queries. The handlers define the results. A useful convention is an empty success for an empty batch or no matches, with each matching ID returned once in any order. The helper also forwards empty batches and duplicate IDs unchanged.

Customers can also read order numbers through `Orders.Contracts`. Add that reference to `Customers.Application`. Both Contracts projects stay independent, so each Application can consume the other's public API without a project cycle. Answer each lookup locally to avoid a call back into the initiating lookup.

#### Retrieve customer information in Orders

Inject `ICustomerContract` into the Orders query handler. The handler returns an Orders model that contains only the fields the preview needs.

```csharp
namespace MyApp.Application.Modules.Orders;

public sealed record OrderCustomer(Guid Id, string DisplayName);

public sealed class OrderCustomerQuery(Guid customerId) : RequestBase<OrderCustomer>
{
    public Guid CustomerId { get; } = customerId;
}

public sealed class OrderCustomerQueryHandler(ICustomerContract customers)
    : RequestHandlerBase<OrderCustomerQuery, OrderCustomer>
{
    protected override async Task<Result<OrderCustomer>> HandleAsync(
        OrderCustomerQuery request, SendOptions options, CancellationToken cancellationToken)
    {
        var result = await customers.FindAsync(request.CustomerId, cancellationToken);
        return result.Map(customer => new OrderCustomer(customer.Id, customer.DisplayName));
    }
}
```

[`Map`](./features-results.md) transforms only a successful value. On failure it preserves the messages and errors, including `NotFoundError`, without reading `Value`.

For a list of orders, an Orders handler can return a `Result<Dictionary<Guid, string>>` keyed by customer ID.

```csharp
var result = await customers.FindManyAsync(customerIds, cancellationToken);
return result.Map(matches => matches.ToDictionary(c => c.Id, c => c.DisplayName));
```

Dependency injection resolves `ICustomerContract` to `CustomerContract` in the current scope.

```mermaid
sequenceDiagram
    participant O as Orders handler
    participant C as CustomerContract
    participant R as IRequester
    participant H as Customers query handler
    O->>C: ICustomerContract.FindAsync(id)
    C->>R: SendAsync(query)
    R->>H: HandleAsync through pipeline
    H-->>R: Result<CustomerInfo>
    R-->>C: Result<CustomerInfo>
    C-->>O: Result<CustomerInfo>
```

### Scenario 2 - Change notifications (Push)

Customers uses `INotifier` to announce what changed without knowing which modules subscribe. Each module decides whether to register a handler, how to react and whether to retrieve more information. See [Application Events](./features-application-events.md) for the underlying notification model.

```mermaid
flowchart TB
    accTitle: Orders and Billing use different fields from the same customer snapshot
    Publisher[Customers.Application] -->|publishes after commit| Notifier[INotifier]
    Publisher -.->|wraps CustomerInfo in| Notice["Customers.Contracts<br/>CustomerChangedNotification"]
    Notifier --> Orders["Orders.Application<br/>OrderPreviewHandler"]
    Notifier --> Billing["Billing.Application<br/>InvoicePreviewHandler"]
    Orders -->|uses DisplayName| Name[Show customer name]
    Billing -->|uses PreferredLanguage| Language[Render invoice preview]
```

#### Notification payloads

Define a separate type for each change alongside `ICustomerContract` and `CustomerInfo` in `Customers.Contracts`. Use a general change notification when subscribers can react to any update. If they only need one distinct fact, a more specific type such as `CustomerBillingAddressChangedNotification` can carry just that information.

```csharp
namespace MyApp.Contracts.Modules.Customers;

public sealed class CustomerCreatedNotification(CustomerInfo customer) : NotificationBase
{
    public CustomerInfo Customer { get; } = customer;
}

public sealed class CustomerChangedNotification(CustomerInfo customer) : NotificationBase
{
    public CustomerInfo Customer { get; } = customer;
}

public sealed class CustomerDeletedNotification(Guid customerId) : NotificationBase
{
    public Guid CustomerId { get; } = customerId;
}
```

An ID alone identifies the affected customer, even after deletion. A complete `CustomerInfo` snapshot lets handlers use the values at the time of creation or change without another lookup. If only selected fields matter, include just those fields and the ID. Never expose a domain entity or persistence model in the payload.

#### Publish after the commit

In `Customers.Application`, inject `INotifier` into the service that commits the change. This excerpt starts after a successful save within an explicit transaction. The service has prepared a `CustomerInfo` snapshot for that change.

```csharp
await transaction.CommitAsync(cancellationToken);

var publication = await notifier.PublishAsync(
    new CustomerChangedNotification(snapshot),
    cancellationToken: cancellationToken);

if (publication.IsFailure)
{
    return Result.Failure(publication.Messages, publication.Errors)
        .WithMessage("Customer saved, but notification failed.");
}

return Result.Success();
```

When [the EF Core Requester behavior](./features-requester-notifier.md#publishing-after-commit) owns the transaction, the handler finishes before commit. Inside that handler, schedule the snapshot after saving and propagate a failed scheduling result.

```csharp
var scheduled = await notifier.PublishAfterCommitAsync(
    new CustomerChangedNotification(snapshot),
    cancellationToken: cancellationToken);

return scheduled.IsSuccess
    ? Result.Success()
    : Result.Failure(scheduled.Messages, scheduled.Errors);
```

A successful result accepts the snapshot for publication after commit. A rollback discards it. A missing or externally owned transaction returns a failure. The behavior logs post-commit publication failures and preserves the successful request result.

Check the `IResult` returned by `PublishAsync`. A notification failure does not roll back the committed customer change. In-process notifications have no durable delivery guarantee.

#### Handle the same notification in Orders and Billing

Orders displays the new name on order previews. Billing renders invoice previews in the customer's preferred language. Each module registers its own preview service. Both service methods return `Task<Result>`, so each handler can pass its outcome directly to Notifier.

```csharp
namespace MyApp.Application.Modules.Orders;

public sealed class OrderPreviewHandler(IOrderPreviews previews)
    : NotificationHandlerBase<CustomerChangedNotification>
{
    protected override Task<Result> HandleAsync(
        CustomerChangedNotification notification,
        PublishOptions options,
        CancellationToken cancellationToken) =>
        previews.ShowCustomerNameAsync(
            notification.Customer.Id, notification.Customer.DisplayName, cancellationToken);
}
```

```csharp
namespace MyApp.Application.Modules.Billing;

public sealed class InvoicePreviewHandler(IInvoicePreviews previews)
    : NotificationHandlerBase<CustomerChangedNotification>
{
    protected override Task<Result> HandleAsync(
        CustomerChangedNotification notification,
        PublishOptions options,
        CancellationToken cancellationToken) =>
        previews.RenderAsync(
            notification.Customer.Id, notification.Customer.PreferredLanguage, cancellationToken);
}
```

#### Register the handlers

`AddHandlers()` scans loaded assemblies. Load the Application assemblies for all three modules before discovery. Configure each dispatcher once in the host and keep any behaviors already configured on its builder.

```csharp
services.AddRequester().AddHandlers()
    .WithBehavior(typeof(ModuleScopeBehavior<,>));
services.AddNotifier().AddHandlers()
    .WithBehavior(typeof(ModuleScopeNotificationHandlerBehavior<,>));
```

The optional subscriber behavior uses the handler's module for logging and enablement. When you register subscribers through `AddHandler` or `AddHandlers`, Notifier checks each module before constructing its handler. If Billing is disabled, Notifier skips its constructor and delivers the notification to Orders.

Handlers with unknown ownership run normally. If a factory hides the handler type or DI must resolve the full collection to include open generic subscribers, the behavior checks enablement after construction.

Customers publishes once. Orders and Billing each handle the same notification.

```mermaid
sequenceDiagram
    participant C as Customers
    participant N as INotifier
    participant O as Orders handler
    participant B as Billing handler
    C->>C: Save and commit customer change
    C->>N: PublishAsync(CustomerChangedNotification)
    N->>O: HandleAsync
    O->>O: Show customer name
    O-->>N: Result.Success()
    N->>B: HandleAsync
    B->>B: Render invoice preview
    B-->>N: Result.Success()
    N-->>C: IResult
```

### Scenario 3 - Change messages (Push)

Customers can announce the same change through [Messaging](./features-messaging.md). The application host configures **one shared `IMessageBroker`**. Customers publishes once. Orders and Billing each own a handler and subscribe to the message through the host's messaging builder. Customers has no reference to either handler.

```mermaid
flowchart TB
    accTitle: One host broker routes a customer change to two subscribers
    Publisher[Customers.Application] -.->|wraps CustomerInfo in| Message["Customers.Contracts<br/>CustomerChangedMessage"]
    Publisher -->|publishes after commit| Broker["IMessageBroker<br/>shared by the host"]
    Broker -->|subscription| Orders["Orders.Application<br/>OrderPreviewMessageHandler"]
    Broker -->|subscription| Billing["Billing.Application<br/>InvoicePreviewMessageHandler"]
```

#### Define the message in Customers.Contracts

Place `CustomerChangedMessage` beside `CustomerInfo`. Derive it from `MessageBase` and expose the immutable snapshot. The existing `AddModuleContracts` call discovers the message even if no module subscribes.

```csharp
namespace MyApp.Contracts.Modules.Customers;

public sealed class CustomerChangedMessage(CustomerInfo customer) : MessageBase
{
    public CustomerInfo Customer { get; } = customer;
}
```

#### Handle the message in Orders and Billing

Each consumer implements `IMessageHandler<CustomerChangedMessage>`. Its `Handle` method returns `Task`. The preview services from Scenario 2 return `Task<Result>`, so the handlers use `ThrowIfFailed()` to report a failed operation to the messaging pipeline.

```csharp
namespace MyApp.Application.Modules.Orders;

public sealed class OrderPreviewMessageHandler(IOrderPreviews previews)
    : IMessageHandler<CustomerChangedMessage>
{
    public Task Handle(CustomerChangedMessage message, CancellationToken cancellationToken) =>
        previews.ShowCustomerNameAsync(
            message.Customer.Id, message.Customer.DisplayName, cancellationToken).ThrowIfFailed();
}
```

```csharp
namespace MyApp.Application.Modules.Billing;

public sealed class InvoicePreviewMessageHandler(IInvoicePreviews previews)
    : IMessageHandler<CustomerChangedMessage>
{
    public Task Handle(CustomerChangedMessage message, CancellationToken cancellationToken) =>
        previews.RenderAsync(
            message.Customer.Id, message.Customer.PreferredLanguage, cancellationToken).ThrowIfFailed();
}
```

#### Subscribe on the host's shared broker

Configure Messaging once in the application host. `AddMessaging` scans for handler classes. Each `WithSubscription` pairs a message with a handler that should receive it. If the host already configures a broker, add the two subscriptions to its existing builder and keep its broker selection and behaviors.

```csharp
builder.Services.AddMessaging(builder.Configuration)
    .WithSubscription<CustomerChangedMessage, OrderPreviewMessageHandler>()
    .WithSubscription<CustomerChangedMessage, InvoicePreviewMessageHandler>()
    .WithInProcessBroker();
```

To keep references to `Customers.Contracts` inside the consuming Application projects, each project can wrap its `WithSubscription` call in a [registration method](./features-messaging.md#subscribe-a-handler) that accepts the shared `MessagingBuilderContext`.

#### Publish the message after commit

Inject `IMessageBroker` into the Customers application service that owns the transaction. Once it has saved the change and prepared the snapshot, commit before publishing.

```csharp
await transaction.CommitAsync(cancellationToken);
await broker.Publish(new CustomerChangedMessage(snapshot), cancellationToken);
```

```mermaid
sequenceDiagram
    participant C as Customers.Application
    participant M as Shared IMessageBroker
    participant O as Orders handler
    participant B as Billing handler
    C->>C: Save and commit customer change
    C->>M: Publish(CustomerChangedMessage)
    M->>O: Handle(message, cancellationToken)
    O->>O: Show customer name
    M->>B: Handle(message, cancellationToken)
    B->>B: Render invoice preview
    M-->>C: Publish task completes
```

The in-process broker shown here waits for processing and keeps no durable copy. `Publish` returns a `Task` without individual handler results. Other [broker implementations](./features-messaging.md#di-setup) can process messages later.

Commit and publication are separate operations. A failure between them can leave the change committed with no message sent. `PublishAfterCommitAsync` applies only to Notifier. If a Requester behavior owns the transaction, the handler runs before commit, so publish from code that observes the successful commit.

### Scenario 4 - Queued work (Push)

Suppose only Billing needs to render an invoice preview when a customer changes their preferred language. Customers can enqueue the change through the host's shared [Queueing](./features-queueing.md) broker. Billing owns the handler. Customers can continue without waiting for the preview.

```mermaid
flowchart TB
    accTitle: One Billing handler processes a public queue message from Customers
    Customers[Customers.Application] -.->|creates| Message["Customers.Contracts<br/>CustomerLanguageChangedQueueMessage"]
    Customers -->|enqueues after commit| Broker["IQueueBroker<br/>shared by the host"]
    Broker -->|one subscription| Billing["Billing.Application<br/>InvoicePreviewQueueHandler"]
```

#### Define the queue message

Place the public type beside `CustomerInfo` in `Customers.Contracts`. Include only the values Billing needs. The existing `AddModuleContracts` call discovers the type even before a handler subscribes. Keep queue messages used only within Customers private to that module.

```csharp
namespace MyApp.Contracts.Modules.Customers;

public sealed class CustomerLanguageChangedQueueMessage(Guid customerId, string preferredLanguage)
    : QueueMessageBase
{
    public Guid CustomerId { get; } = customerId;

    public string PreferredLanguage { get; } = preferredLanguage;
}
```

#### Subscribe one queue handler

Implement `IQueueMessageHandler<TMessage>` in `Billing.Application`. As in Scenario 3, `ThrowIfFailed()` lets the broker observe a failed preview operation.

```csharp
namespace MyApp.Application.Modules.Billing;

public sealed class InvoicePreviewQueueHandler(IInvoicePreviews previews)
    : IQueueMessageHandler<CustomerLanguageChangedQueueMessage>
{
    public Task Handle(CustomerLanguageChangedQueueMessage message, CancellationToken cancellationToken) =>
        previews.RenderAsync(
            message.CustomerId, message.PreferredLanguage, cancellationToken).ThrowIfFailed();
}
```

Configure the queue broker once in the application host. If the host already uses Queueing, add the subscription to its existing builder. Billing can wrap the subscription in an Application registration method to keep the reference to `Customers.Contracts` there.

```csharp
builder.Services.AddQueueing(builder.Configuration)
    .WithSubscription<CustomerLanguageChangedQueueMessage, InvoicePreviewQueueHandler>()
    .WithInProcessBroker();
```

Use a unique short queue message name across the host. The broker matches names without regard to case and rejects a second handler for the same key. Several workers can process different items. If Orders and Billing each need a copy of the change, use Scenario 2 or 3.

#### Enqueue after commit

Inject `IQueueBroker` into the Customers service that owns the transaction. Prepare the snapshot, commit the change and enqueue the item.

```csharp
await transaction.CommitAsync(cancellationToken);
await queueBroker.Enqueue(
    new CustomerLanguageChangedQueueMessage(snapshot.Id, snapshot.PreferredLanguage),
    cancellationToken);
```

```mermaid
sequenceDiagram
    participant C as Customers.Application
    participant Q as Shared IQueueBroker
    participant B as Billing queue handler
    C->>C: Save and commit preferred language
    C->>Q: Enqueue(CustomerLanguageChangedQueueMessage)
    Q-->>C: Item accepted
    Q->>B: Handle(message, cancellationToken)
    B->>B: Render invoice preview
```

Completion of `Enqueue` does not confirm that Billing rendered the preview. Commit and enqueue are separate operations. If enqueue fails, the customer change remains committed. The [in-process queue](./features-queueing.md#in-process-semantics) loses pending items on restart. Make repeated processing safe because a retry can run the handler again.

### Combining Pull and Push

Suppose Customers publishes only the customer ID for a change. In this version of the contract, `CustomerChangedNotification` or `CustomerChangedMessage` exposes `Guid CustomerId` in place of the snapshot.

1. Customers updates and commits the customer information.
2. Customers publishes the ID through the chosen Push mechanism.
3. The Orders handler calls `customers.FindAsync(customerId, cancellationToken)` through `ICustomerContract`.
4. Billing decides independently whether it needs a lookup or can act on the ID alone.

A lookup returns the latest available information. Another change or deletion may have occurred since publication. With the snapshot contracts above, Orders can use `notification.Customer` or `message.Customer` directly when it needs the name at the time of the change.

A queued item may wait before Billing handles it. Use `message.PreferredLanguage` for the language at the time of the change. To render with the latest language, call `FindAsync(message.CustomerId, cancellationToken)` and handle a missing customer.

### Inspect registered dependencies

Read `IModuleRegistry.Contracts` or open [Modules in the dashboard](./features-presentation-dashboard.md#modules). Select `ICustomerContract` to see which registered types inject it. The **Push** filter distinguishes **Push · Notification**, **Push · Message** and **Push · Queue**. For broker consumers, discovery reads the host's `WithSubscription` declarations. Scanning a handler class alone does not subscribe it. [Queueing Overview](./features-queueing.md#dashboard-guide) also lists subscriptions outside module contracts.

The registry shows direct dependencies, including disabled modules. It excludes runtime subscription changes and cannot infer lookups hidden behind a factory, a service locator or an intermediate service. Unresolved consumers appear under **Unknown module**.

### Contract boundaries

| Include in the Contracts project | Keep internal to the relevant module |
|---|---|
| Public contract interfaces | Implementation classes, repositories and `DbContext` types |
| Immutable DTOs and public enumerations | Domain entities, aggregates and persistence-specific types |
| Query parameters and response models | Internal commands, queries, handlers and `IQueryable` expressions |
| Public notifications, broker messages and queue messages | Internal domain events and all handler implementations |

An aggregate raises a [domain event](./features-domain-events.md) within its own module. The Application layer chooses which committed changes to announce to other modules through public notifications or messages. This keeps other modules independent of the aggregate and its event types.

### Best practices for module contracts

- Assign each data set to one module. Reference its entities by ID and keep each domain model independent.
- Keep contracts small and stable. Start with one interface per entity and expose only the operations and fields consumers need.
- Group files by entity and use the same module namespace and naming conventions throughout the Contracts project.
- Restrict cross-module references to the consuming Application layer. Check the dependency matrix with architecture tests.
- Route lookups through the provider's `IRequester` pipeline. Avoid circular calls such as `Orders -> Customers -> Orders`.
- Publish only committed changes. Keep payloads focused and immutable, and let each subscriber choose its reaction.
- Share each configured broker across the host. Register one queue handler per queue message type. Use Notifier or Messaging for multiple independent reactions.
- Prevent recursive publication. A handler must not trigger the same notification or message again, directly or through another module.
