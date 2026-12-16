
<img class="bdk-doc-icon" src="assets/features/modules.svg" width="32" height="32" alt="" align="right">

# Modules

> Structure modular monoliths as independently configurable feature modules within one host.

[TOC]

## Overview

The `Modules` feature in bITdevKit supports modular monoliths: applications organized into feature modules within one host and repository. A module owns service registration, can contribute middleware and, for web modules, can map endpoints. Teams can use those lifecycle boundaries to keep business logic, data access and presentation code grouped by domain.

The feature also provides configuration binding, module enablement and request-context resolution. Modules can use other bITdevKit components, including Requester, Notifier and repositories, through normal dependency injection.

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

### Problem

Customers owns customer information. Orders needs a display name for an order preview. Billing needs the customer's preferred language for an invoice preview. Both modules may need to react when those details change.

If Orders builds a display name from the `Customer` domain entity, renaming a property in Customers can break Orders. Using a Customers repository or `DbContext` ties Orders to how Customers stores and retrieves data. Calling an internal application service forces Customers to preserve that service's interface for external callers.

### Recommended approach

Each module can have one optional `.Contracts` project. It defines the module's public API for other modules in the same application process. The providing module retains exclusive ownership of its data and maintains the contracts for both lookups and change notifications.

Orders and Billing depend explicitly on `Customers.Contracts`. Customers can change its domain model, queries and persistence independently as long as it preserves the contract. These are recommended conventions based on [ADR-0003](./adr/0003-modular-monolith-architecture.md). The Modules feature does not enforce project references.

### Communication scenarios

| Aspect | On-demand data retrieval (Pull) | Change notifications (Push) |
|---|---|---|
| Purpose | Read current information | Announce a committed change |
| Initiator | Consumer, such as Orders | Provider, such as Customers |
| Communication mechanism | Injected `ICustomerContract` | `INotifier.PublishAsync` |
| Direction | Consumer calls provider and receives a result | Provider publishes to registered handlers |
| Number of consumers | One caller per lookup | Zero or more subscribers per notification |
| Typical use cases | Look up one customer or resolve a set of customer IDs | React to customer creation, changes or deletion |

Use Pull when a handler needs data to answer a query. Use Push when the change itself triggers work. Combine them when a notification tells a consumer which customer changed and the consumer needs the latest details.

### Project structure and dependencies

Expose only the entities and operations that consumers need. Give each exposed entity one contract interface. Keep its data transfer objects (DTOs) and notifications in the same folder.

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

Keep dependencies minimal. In this example, `BridgingIT.DevKit.Common.Utilities` provides `NotificationBase` and references `BridgingIT.DevKit.Common.Results` for `Result<T>`. Keep the Contracts project independent of its module's internal projects and of other modules' Contracts projects.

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

#### Define the public contract

In `Customers.Contracts`, define the immutable snapshot and the operations available to consumers.

```csharp
namespace MyApp.Contracts.Modules.Customers;

public sealed record CustomerInfo(Guid Id, string DisplayName, string PreferredLanguage);

public interface ICustomerContract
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

Add the scoped registration to [`CustomerModule.Register`](#module-definition-and-setup) before it returns the service collection. Configure [handler discovery](#register-the-handlers) in the host.

```csharp
services.AddScoped<ICustomerContract, CustomerContract>();
```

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

#### Notification payloads

Define a separate type for each change alongside `ICustomerContract` and `CustomerInfo` in `Customers.Contracts`.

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

If a Requester pipeline behavior owns the transaction, publish after that behavior has committed. The wrapped handler finishes before the commit.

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
services.AddRequester().AddHandlers();
services.AddNotifier().AddHandlers();
```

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

### Combining both scenarios

Suppose Customers publishes only the customer ID for a change. In this version of the contract, `CustomerChangedNotification` exposes `Guid CustomerId` in place of the snapshot.

1. Customers updates and commits the customer information.
2. Customers publishes `CustomerChangedNotification` with the ID.
3. Orders receives the notification and calls `customers.FindAsync(notification.CustomerId, cancellationToken)` through `ICustomerContract`.
4. Billing decides independently whether it needs a lookup or can act on the ID alone.

A lookup returns the latest available information. Another change or deletion may have occurred since publication. With the snapshot contract shown above, Orders can use `notification.Customer` directly when it needs the name at the time of the change.

### Contract boundaries

| Include in the Contracts project | Keep internal to the relevant module |
|---|---|
| Public contract interfaces | Implementation classes, repositories and `DbContext` types |
| Immutable DTOs and public enumerations | Domain entities, aggregates and persistence-specific types |
| Query parameters and response models | Internal commands, queries, handlers and `IQueryable` expressions |
| Public notification types | Internal domain events and notification handlers |

An aggregate raises a [domain event](./features-domain-events.md) within its own module. The Application layer chooses which committed changes to announce to other modules through public notifications. This keeps other modules independent of the aggregate and its event types.

### Best practices for module contracts

- Assign each data set to one module. Reference its entities by ID and keep each domain model independent.
- Keep contracts small and stable. Expose one interface per entity and only the operations and fields consumers need.
- Group files by entity and use the same module namespace and naming conventions throughout the Contracts project.
- Restrict cross-module references to the consuming Application layer. Check the dependency matrix with architecture tests.
- Route lookups through the provider's `IRequester` pipeline. Avoid circular calls such as `Orders -> Customers -> Orders`.
- Publish only committed changes. Keep payloads focused and immutable, and let each subscriber choose its reaction.
- Prevent recursive notification chains. A handler must not trigger the same notification again, directly or through another module.
