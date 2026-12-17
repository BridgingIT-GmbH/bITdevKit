<img class="bdk-doc-icon" src="assets/features/active-entity.svg" width="32" height="32" alt="" align="right">

# ActiveEntity

> Add CRUD and query operations to an entity while a configured provider handles persistence.

[TOC]

## Overview

ActiveEntity is bITdevKit's provider-based implementation of the [Active Record pattern](https://www.martinfowler.com/eaaCatalog/activeRecord.html). An entity inherits from `ActiveEntity<TEntity, TId>` and gains CRUD and query methods. A provider configured for that entity type performs the persistence work. Operations return `Result`, `Result<T>`, or `ResultPaged<T>` so callers handle failures without depending on provider exceptions.

## Challenges

CRUD-focused features often repeat repository methods that only forward insert, update, delete, and lookup calls. If those calls depend directly on EF Core, changing the data store or testing the entity requires different infrastructure code. Logging, auditing, validation, and domain-event publishing can also become mixed into each operation. Different failure conventions then force callers to handle the same class of error in several ways.

## Solution

`ActiveEntity<TEntity, TId>` exposes the operations on the entity type and delegates each operation to one configured `IActiveEntityEntityProvider<TEntity, TId>`. You can select a different provider for each entity type. `IActiveEntityBehavior<TEntity>` implementations add logging, auditing, validation, metrics, or domain-event publishing in registration order. The operation and behavior results merge into one `Result` value for the caller.

## Key Features

- **Provider selection.** Configure one EF Core, in-memory, or custom provider for each entity type without changing the entity's operations.
- **Entity operations.** Call CRUD and query methods on the entity instance or entity type.
- **Behaviors.** Add logging, metrics, auditing, validation, or domain-event publishing in the operation pipeline.
- **Dependency injection.** Resolve the provider and behaviors from the same dependency injection scope.
- **Results.** Receive failures and values through `Result`, `Result<T>`, and `ResultPaged<T>`.
- **Generated queries.** Opt in to convention finders, specifications, a query DSL, and static query forwarders.
- **Audit and concurrency state.** Add `IAuditable` or `IConcurrency` to entities that need those behaviors.

## Architecture

### Pattern

The [Active Record pattern is described by Martin Fowler](https://www.martinfowler.com/eaaCatalog/activeRecord.html) in the book Patterns of Enterprise Architecture as "an object that wraps a row in a database table, encapsulates the database access, and adds domain logic to that data." ActiveEntity objects carry both data and behavior.

### Components

`ActiveEntity<TEntity, TId>` delegates persistence to `IActiveEntityEntityProvider<TEntity, TId>`. The pipeline runs registered `IActiveEntityBehavior<TEntity>` instances in registration order. `ActiveEntityConfigurator` stores the application's service provider so an operation can create a dependency injection scope when the caller does not supply a context.

Each configured entity type is also recorded, with its id type and soft-delete flag, in an `ActiveEntityRegistry` that is shared by all `AddActiveEntity(...)` calls. Tools can use the registry to discover the configured types without extra registration. The [Entities dashboard](features-presentation-dashboard-entities.md) uses it to list ActiveEntity types.
`ActiveEntityContext<TEntity, TId>` contains the provider and behaviors resolved from one scope. Reusing a context keeps those services in the same scope. A context shares a transaction only when the provider has started one, such as inside `WithTransactionAsync`.

```mermaid
classDiagram
    class Entity~TId~ {
        +TId Id
        +Equals(object obj)
        +GetHashCode()
        -IsTransient()
    }

    class ActiveEntity~TEntity, TId~ {
        <<abstract>>
        +InsertAsync() Result~TEntity~
        +UpdateAsync() Result~TEntity~
        +UpsertAsync() Result~(TEntity, RepositoryActionResult)~
        +DeleteAsync() Result
        +static DeleteAsync(id) Result
        +static FindOneAsync(...) Result~TEntity~
        +static FindAllAsync(...) Result~IEnumerable~TEntity~~
        +static FindAllPagedAsync(...) ResultPaged~TEntity~
        +static ProjectAllAsync(...) Result~IEnumerable~TProjection~~
        +static ExistsAsync(...) Result~bool~
        +static CountAsync(...) Result~long~
        +static FindAllIdsAsync(...) Result~IEnumerable~TId~~
        +static FindAllIdsPagedAsync(...) ResultPaged~TId~
        +static WithTransactionAsync(...) Result
        +static WithContextAsync(...) TResult
    }

    class IActiveEntityEntityProvider~TEntity, TId~ {
        <<interface>>
        +InsertAsync(entity) Result~TEntity~
        +UpdateAsync(entity) Result~TEntity~
        +UpsertAsync(entity) Result~(TEntity, RepositoryActionResult)~
        +DeleteAsync(entity) Result
        +FindOneAsync(id) Result~TEntity~
        +FindAllAsync(options) Result~IEnumerable~TEntity~~
        +FindAllAsync(specification) Result~IEnumerable~TEntity~~
        +FindAllAsync(specifications) Result~IEnumerable~TEntity~~
        +FindAllPagedAsync(options) ResultPaged~TEntity~
        +FindAllPagedAsync(specification) ResultPaged~TEntity~
        +FindAllPagedAsync(specifications) ResultPaged~TEntity~
        +ProjectAllAsync(projection) Result~IEnumerable~TProjection~~
        +ExistsAsync() Result~bool~
        +ExistsAsync(id) Result~bool~
        +ExistsAsync(specification) Result~bool~
        +ExistsAsync(specifications) Result~bool~
        +CountAsync() Result~long~
        +CountAsync(specification) Result~long~
        +CountAsync(specifications) Result~long~
        +FindAllIdsAsync(options) Result~IEnumerable~TId~~
        +FindAllIdsAsync(specification) Result~IEnumerable~TId~~
        +FindAllIdsAsync(specifications) Result~IEnumerable~TId~~
        +FindAllIdsPagedAsync(options) ResultPaged~TId~
        +FindAllIdsPagedAsync(specification) ResultPaged~TId~
        +FindAllIdsPagedAsync(specifications) ResultPaged~TId~
        +BeginTransactionAsync() Result~IDatabaseTransaction~
        +CommitTransactionAsync() Result
        +RollbackAsync() Result
    }

    class EntityFrameworkActiveEntityProvider~TEntity, TId, TContext~ {
        +EntityFrameworkActiveEntityProvider(context, options)
    }

    class IActiveEntityBehavior~T~ {
        <<interface>>
        +BeforeInsertAsync(entity, ct) Task~Result~
        +AfterInsertAsync(entity, success, ct) Task~Result~
        +BeforeUpdateAsync(entity, ct) Task~Result~
        +AfterUpdateAsync(entity, success, ct) Task~Result~
        +BeforeDeleteAsync(entity, ct) Task~Result~
        +AfterDeleteAsync(entity, success, ct) Task~Result~
        +BeforeUpsertAsync(entity, ct) Task~Result~
        +AfterUpsertAsync(entity, action, success, ct) Task~Result~
        +BeforeFindOneAsync(id, options, ct) Task~Result~
        +AfterFindOneAsync(id, options, entity, success, ct) Task~Result~
        // ... other Before/After hooks for FindAll, Count, Exists, Project
    }

    class ActiveEntityContext~TEntity, TId~ {
        +IActiveEntityEntityProvider~TEntity, TId~ Provider
        +IReadOnlyCollection~IActiveEntityBehavior~T~~ Behaviors
    }

    class ActiveEntityContextScope {
        +static UseAsync(...)
    }

    class ActiveEntityLoggingBehavior~T~ {
        +BeforeInsertAsync(...) Task~Result~
        +AfterInsertAsync(...) Task~Result~
        +BeforeUpdateAsync(...) Task~Result~
        +AfterUpdateAsync(...) Task~Result~
        +BeforeDeleteAsync(...) Task~Result~
        +AfterDeleteAsync(...) Task~Result~
        +BeforeUpsertAsync(...) Task~Result~
        +AfterUpsertAsync(...) Task~Result~
        +BeforeFindOneAsync(...) Task~Result~
        +AfterFindOneAsync(...) Task~Result~
        // ... other Before/After hooks for FindAll, Count, Exists, Project
    }

    class ActiveEntityDomainEventPublishingBehavior~TEntity, TId~ {
        +BeforeInsertAsync(...) Task~Result~
        +AfterInsertAsync(...) Task~Result~
        +BeforeUpdateAsync(...) Task~Result~
        +AfterUpdateAsync(...) Task~Result~
        +BeforeDeleteAsync(...) Task~Result~
        +AfterDeleteAsync(...) Task~Result~
        +BeforeUpsertAsync(...) Task~Result~
        +AfterUpsertAsync(...) Task~Result~
    }

    class ActiveEntityAuditStateBehavior~T~ {
        +BeforeInsertAsync(...) Task~Result~
        +AfterInsertAsync(...) Task~Result~
        +BeforeUpdateAsync(...) Task~Result~
        +AfterUpdateAsync(...) Task~Result~
        +BeforeDeleteAsync(...) Task~Result~
        +AfterDeleteAsync(...) Task~Result~
        +BeforeUpsertAsync(...) Task~Result~
        +AfterUpsertAsync(...) Task~Result~
    }

    ActiveEntity --|> Entity
    ActiveEntity --> ActiveEntityContext : Uses
    ActiveEntityContext --> IActiveEntityEntityProvider : Has
    ActiveEntityContext --> IActiveEntityBehavior : Has
    IActiveEntityEntityProvider <|-- EntityFrameworkActiveEntityProvider
    IActiveEntityBehavior <|-- ActiveEntityLoggingBehavior
    IActiveEntityBehavior <|-- ActiveEntityDomainEventPublishingBehavior
    IActiveEntityBehavior <|-- ActiveEntityAuditStateBehavior
```

### Update operation sequence

```mermaid
sequenceDiagram
    participant User
    participant Entity as ActiveEntity<TEntity, TId>
    participant Scope as ActiveEntityContextScope
    participant Provider as IActiveEntityEntityProvider
    participant Behavior as IActiveEntityBehavior
    participant DB as Database

    User->>Entity: UpdateAsync()
    Entity->>Scope: UseAsync()
    Scope->>Provider: Resolve scoped provider
    Scope->>Behavior: Resolve scoped behaviors
    loop For each Behavior
        Entity->>Behavior: BeforeUpdateAsync()
    end
    Entity->>Provider: UpdateAsync()
    Provider->>DB: Update in DB
    loop For each Behavior
        Entity->>Behavior: AfterUpdateAsync()
    end
    Entity->>User: Result<T>
```

When an operation has no context, `ActiveEntityContextScope` creates a dependency injection scope and resolves the provider and behaviors from it. The operation runs behavior hooks in sequence and delegates the database call to the provider. The context scope disposes the dependency injection scope after the operation completes.

## Use Cases

Use ActiveEntity when most persistence work consists of CRUD operations and queries that belong near the entity type. It fits small modules, prototypes that use the in-memory provider, and domain models that use typed IDs or domain events.

Use a repository or an application service when a use case coordinates several aggregate types, external services, or database-specific queries. One entity type has one configured provider. If the same entity must write to several data stores, keep that coordination outside the entity.

## Basic Usage

The following example configures an in-memory `Customer` entity, inserts one customer, and prints its generated ID.

### Define the entity

```csharp
[TypedEntityId<Guid>]
[ActiveEntityFeatures]
public partial class Customer : ActiveEntity<Customer, CustomerId>, IAuditable, IConcurrency
{
    public string FirstName { get; set; }
    public string LastName { get; set; }
    public string Title { get; set; }
    public string Email { get; set; }
    public bool IsActive { get; set; } = true;
    public int Visits { get; set; }
    public DateTime? LastVisited { get; set; }
    public AuditState AuditState { get; set; } = new();
    public Guid ConcurrencyVersion { get; set; }
}
```

`[TypedEntityId<Guid>]` generates `CustomerId`. `[ActiveEntityFeatures]` enables all optional generated query features. The entity is `partial` because those features add generated members to `Customer`.

### Configure the provider

```csharp
var services = new ServiceCollection();
services.AddLogging();
services.AddActiveEntity(c =>
{
    c.For<Customer, CustomerId>()
        .UseInMemoryProvider()
        .AddLoggingBehavior()
        .AddAuditStateBehavior(o => o.EnableSoftDelete());
});

await using var serviceProvider = services.BuildServiceProvider();
ActiveEntityConfigurator.SetGlobalServiceProvider(serviceProvider);
```

In ASP.NET Core, register ActiveEntity on `builder.Services`. After you build the application, call `app.UseActiveEntity()` instead of `ActiveEntityConfigurator.SetGlobalServiceProvider(...)`.

### Configure ActiveEntity in multiple modules

Each `AddActiveEntity` callback configures the entities it declares with `For<…>()`. Modules can use their own providers and behaviors on the same host service collection. Place the defaults before or after the entity declarations.

```csharp
// Customer module
services.AddActiveEntity(c =>
{
    c.For<Customer, CustomerId>();

    c.UseInMemoryProvider();
    c.AddLoggingBehavior();
    c.AddAuditStateBehavior(o => o.EnableSoftDelete());
});

// Order module, with OrdersDbContext registered in DI
services.AddActiveEntity(c =>
{
    c.For<Order, OrderId>().AddDomainEventPublishingBehavior();

    c.UseEntityFrameworkProvider<OrdersDbContext>();
    c.AddLoggingBehavior();
    c.AddBehavior<OrderMetricsBehavior>();
});
```

A callback can specify one default provider. An explicit provider on `For<…>()` takes precedence for that entity. Register each entity type in one callback or through the standalone `AddActiveEntity<TEntity, TId>()` builder.

Shared behaviors run in declaration order before entity-specific behaviors. If an entity declares the same behavior type, its configuration replaces the shared entry. Shared audit behavior applies to `IAuditable` entities and honors explicit soft-delete opt-in without requiring `ISoftDeletable`. Shared `AddSoftDeleteBehavior` applies to marker-only entities. Choose one deletion behavior for each entity.

Restoration is an explicit update of a retained entity. Load its current
version through an authorized administrative read, call `AuditState.SetUndeleted()` on an audited
entity or `SetDeleted(false)` on a marker-only entity, and call
`UpdateAsync`. The provider keeps configured query filters and optimistic concurrency checks,
and the audit behavior records the update while preserving original creation metadata.
Ordinary updates with an untouched deletion flag and upserts do not restore hidden rows.

Implement `IActiveEntityOperationBehavior` to add a shared operation wrapper such as `OrderMetricsBehavior`. The behavior receives the entity type, provider type, operation name, continuation, and cancellation token. DevKit resolves one instance per DI scope for that callback. Use the typed behavior API on `For<…>()` for entity-specific lifecycle hooks.

### Insert an entity

```csharp
var customer = new Customer
{
    FirstName = "John",
    LastName = "Doe",
    Email = "john.doe@example.com",
    Title = "Mr."
};

var insertResult = await customer.InsertAsync();
if (insertResult.IsFailure)
{
    Console.Error.WriteLine(string.Join(Environment.NewLine, insertResult.Errors.Select(e => e.Message)));
    return;
}

Console.WriteLine($"Inserted customer ID: {insertResult.Value.Id}");
```

The final line prints the generated `CustomerId`.

## Operation reference

The following examples use the `Customer` entity and provider configuration from `Basic Usage`.

### Insert multiple entities

```csharp
var results = await Customer.InsertAsync(
[
    new() { FirstName = "John", LastName = "Doe", Email = "john.doe@example.com", Title = "Mr." },
    new() { FirstName = "Jane", LastName = "Doe", Email = "jane.doe@example.com", Title = "Ms." }
]);

foreach (var result in results)
{
    if (result.IsSuccess)
    {
        Console.WriteLine($"Inserted customer ID: {result.Value.Id}");
    }
    else
    {
        Console.Error.WriteLine(string.Join(Environment.NewLine, result.Errors.Select(e => e.Message)));
    }
}
```

### Bulk insert root rows

Use `BulkInsertAsync` for validated, detached root rows on SQL Server, PostgreSQL, or SQLite. Register the bulk inserter against the same scoped context as the ActiveEntity provider.

```csharp
services.AddSqlServerDbContext<ActiveEntityDbContext>(connectionString);
services.AddActiveEntity(c => c.For<Customer, CustomerId>()
    .UseEntityFrameworkProvider<ActiveEntityDbContext>());
services.AddEntityFrameworkBulkInserter<Customer, ActiveEntityDbContext>()
    .WithBehavior<EntityBulkInserterConcurrencyBehavior<Customer>>();
```

For PostgreSQL, register the context with `AddPostgresDbContext<ActiveEntityDbContext>(connectionString)`. For SQLite, use `AddSqliteDbContext<ActiveEntityDbContext>(connectionString)`.

```csharp
var imported = await Customer.WithTransactionAsync<long>(ctx,
    c => Customer.BulkInsertAsync(c, validatedCustomers, ct), ct);

if (imported.IsSuccess)
{
    Console.WriteLine($"Imported {imported.Value} customers.");
}
```

`BulkInsertAsync` returns the inserted row count. The EF mapper accepts supported scalar columns and same-table owned references. A populated child collection fails mapping preflight. Use the ordinary `InsertAsync` operation for aggregate graphs or per-entity validation and callbacks. Configure bulk decorators explicitly for bulk validation, auditing, and concurrency.

Supply typed keys on the inputs, or use the configured client-side GUID generation option. Server-generated values are not copied back to the inputs. A standalone call owns its transaction. A call inside an ActiveEntity-owned transaction uses a savepoint, and its count represents rows staged until the owner commits. Failed savepoint recovery requires disposing the context. A missing or mismatched native binding returns `ActiveEntityBulkInsertNotSupportedError`.

The savepoint covers the native insert and its registered decorators. ActiveEntity releases it after success or after a confirmed rollback to the savepoint.

After confirmed rollback, ActiveEntity restores the input IDs, concurrency versions, and audit state. Custom decorators own restoration of any other state they change. Dispose the context and reconcile by a known key before retrying an `ActiveEntityCommitOutcomeUnknownError`.

Native bulk insert requires a standalone call or an ActiveEntity-owned transaction with savepoint support. An ambient or externally managed transaction, or a retry-enabled execution strategy, returns `EntityBulkInsertPreconditionError`.

Use [the injected bulk inserter](./features-domain-repositories.md#explicit-provider-bulk-inserts) when the application service uses the bulk registration directly.

### Update an existing entity

Load the entity, handle a lookup failure, and then call `UpdateAsync`.

```csharp
var findResult = await Customer.FindOneAsync(customerId);
if (findResult.IsFailure)
{
    Console.Error.WriteLine(string.Join(Environment.NewLine, findResult.Errors.Select(e => e.Message)));
    return;
}

var customer = findResult.Value;
customer.FirstName = "Janet";
var updateResult = await customer.UpdateAsync();

if (updateResult.IsFailure)
{
    Console.Error.WriteLine(string.Join(Environment.NewLine, updateResult.Errors.Select(e => e.Message)));
    return;
}

Console.WriteLine($"Updated customer ID: {updateResult.Value.Id}");
```

For EF Core, save a loaded aggregate through the same context to use EF Core change tracking. A detached aggregate can update the root and existing children through the default provider. Use `WithGenericMergeStrategy()` to reconcile child collections from a detached aggregate.

```csharp
services.AddActiveEntity(c => c.For<Customer, CustomerId>()
    .UseEntityFrameworkProvider<ActiveEntityDbContext>(p => p.WithGenericMergeStrategy(o => o.MaxDepth = 10)));
```

See [EF Core aggregate merge](./features-infrastructure-domain.md#ef-core-aggregate-merge) for collection replacement rules, depth limits, and direct `DbContext` usage. A successful ActiveEntity save updates the caller's concurrency token. A stale token produces a `ConcurrencyError`.

### Update multiple existing entities

Load the entities, modify them, and pass the collection to `UpdateAsync`.

```csharp
var customerIds = new[] { customerId1, customerId2 };
var findResult = await Customer.FindAllAsync(c => customerIds.Contains(c.Id));
if (findResult.IsFailure)
{
    Console.Error.WriteLine(string.Join(Environment.NewLine, findResult.Errors.Select(e => e.Message)));
    return;
}

foreach (var customer in findResult.Value)
{
    customer.IsActive = false;
}

var updateResults = await Customer.UpdateAsync(findResult.Value);
foreach (var failure in updateResults.Where(r => r.IsFailure))
{
    Console.Error.WriteLine(string.Join(Environment.NewLine, failure.Errors.Select(e => e.Message)));
}
```

### Update selected properties

Use the update-set builder to change selected properties on one entity.

```csharp
var findResult = await Customer.FindOneAsync(customerId);
if (findResult.IsFailure)
{
    Console.Error.WriteLine(string.Join(Environment.NewLine, findResult.Errors.Select(e => e.Message)));
    return;
}

var customer = findResult.Value;
var updateResult = await customer.UpdateAsync(u => u
    .Set(c => c.FirstName, "Janet")              // constant assignment
    .Set(c => c.Visits, c => c.Visits + 1)       // computed assignment
    .Set(c => c.Title, _ => "Archived"));        // dynamic constant

if (updateResult.IsSuccess)
{
    Console.WriteLine($"Updated customer ID: {updateResult.Value.Id}");
}
```

### Update a set of entities

Use `UpdateSetAsync` to update multiple entities in one operation without loading them individually.

`ActiveEntityAuditStateBehavior` rejects this operation with `InvalidOperationError`, because a
provider-native set update bypasses per-entity auditing. Use `UpdateAsync` for audited changes.

Set updates preserve entity IDs. An assignment that targets an ID returns `InvalidInputError` and leaves the stored rows intact.

With optimistic concurrency enabled, the provider assigns a new `ConcurrencyVersion` to each affected row. This includes rows whose version was supplied in the update set. Reload tracked entities after a set update. Saving a copy that still holds the old version returns `ConcurrencyError`.

```csharp
// update set: deactivate all customers with LastName = "Doe"
var updateResult = await Customer.UpdateSetAsync(
    c => c.LastName == "Doe",
    set => set
        .Set(c => c.IsActive, false)                 // constant assignment
        .Set(c => c.Visits, c => c.Visits + 1)       // computed assignment
        .Set(c => c.Title, _ => "Archived"));        // dynamic constant

if (updateResult.IsSuccess)
{
    Console.WriteLine($"Updated {updateResult.Value} customers");
}
```

### Delete an entity

Load the entity, handle a lookup failure, and then call `DeleteAsync`.

```csharp
var findResult = await Customer.FindOneAsync(customerId);
if (findResult.IsFailure)
{
    Console.Error.WriteLine(string.Join(Environment.NewLine, findResult.Errors.Select(e => e.Message)));
    return;
}

var customer = findResult.Value;
var deleteResult = await customer.DeleteAsync();

if (deleteResult.IsSuccess)
{
    Console.WriteLine($"Deleted customer ID: {customer.Id}");
}
```

### Delete multiple existing entities

Load the entities and pass the collection to `DeleteAsync`.

```csharp
var customerIds = new[] { customerId1, customerId2 };
var findResult = await Customer.FindAllAsync(c => customerIds.Contains(c.Id));
if (findResult.IsFailure)
{
    Console.Error.WriteLine(string.Join(Environment.NewLine, findResult.Errors.Select(e => e.Message)));
    return;
}

var deleteResults = await Customer.DeleteAsync(findResult.Value);
foreach (var failure in deleteResults.Where(r => r.IsFailure))
{
    Console.Error.WriteLine(string.Join(Environment.NewLine, failure.Errors.Select(e => e.Message)));
}
```

### Delete multiple existing entities by ID

Pass the IDs directly when you do not need the entity values.

```csharp
var deleteResults = await Customer.DeleteAsync([customerId1, customerId2]);
foreach (var failure in deleteResults.Where(r => r.IsFailure))
{
    Console.Error.WriteLine(string.Join(Environment.NewLine, failure.Errors.Select(e => e.Message)));
}
```

### Delete a set of entities

Use `DeleteSetAsync` to delete multiple entities in one operation.

With audit soft deletion enabled, the operation returns `InvalidOperationError` before reaching the
provider. Use the ordinary `DeleteAsync` overloads to retain each entity and its deletion metadata.
Disabling audit soft deletion explicitly allows physical set deletion.

```csharp
// delete set: remove all customers with LastName = "Doe"
var deleteResult = await Customer.DeleteSetAsync(
    c => c.LastName == "Doe");

if (deleteResult.IsSuccess)
{
    Console.WriteLine($"Deleted {deleteResult.Value} customers");
}
```

### Find an entity by ID

Pass the entity's ID to `FindOneAsync`. For an existence check, `ExistsAsync` returns successful `false` for a valid ID with no visible entity. An invalid ID returns a failed result.

```csharp
var findResult = await Customer.FindOneAsync(customerId);
if (findResult.IsSuccess)
{
    var customer = findResult.Value;
    Console.WriteLine($"Found customer: {customer.FirstName} {customer.LastName}");
}
```

### Find all entities

```csharp
var findAllResult = await Customer.FindAllAsync();
if (findAllResult.IsSuccess)
{
    var customers = findAllResult.Value;
    foreach (var customer in customers)
    {
        Console.WriteLine(customer.FirstName);
    }
}
```

### Find filtered entities

```csharp
var findAllResult = await Customer.FindAllAsync(e => e.LastName == "Doe");
if (findAllResult.IsSuccess)
{
    var customers = findAllResult.Value;
    foreach (var customer in customers)
    {
        Console.WriteLine(customer.LastName);
    }
}
```

### Find a page of entities

```csharp
var options = new FindOptions<Customer> { Skip = 0, Take = 10 };
var pagedResult = await Customer.FindAllPagedAsync(options);
if (pagedResult.IsSuccess)
{
    foreach (var customer in pagedResult.Value)
    {
        Console.WriteLine(customer.FirstName);
    }

    Console.WriteLine($"Total customers: {pagedResult.TotalCount}");
}
```

### Reuse a context with `WithContextAsync`

Use `WithContextAsync` when several operations on one entity type must use the same provider and behavior instances. The helper creates one dependency injection scope for the delegate. It does not start a transaction.

```csharp
public static class CustomerService
{
    public static Task<Result> RegisterNewCustomerAndLogAsync(Customer newCustomer, CancellationToken ct = default)
    {
        return Customer.WithContextAsync(async context =>
        {
            var insertResult = await newCustomer.InsertAsync(context);
            if (insertResult.IsFailure)
            {
                return insertResult;
            }

            var findResult = await context.Provider.FindOneAsync(newCustomer.Id, null, ct);
            if (findResult.IsFailure)
            {
                return findResult;
            }

            var updatedCustomer = findResult.Value;
            updatedCustomer.Visits = 1;
            return await updatedCustomer.UpdateAsync(context);
        });
    }
}

var newCustomer = new Customer
{
    FirstName = "Bob",
    LastName = "Builder",
    Email = "bob.builder@example.com"
};
var serviceResult = await CustomerService.RegisterNewCustomerAndLogAsync(newCustomer);
if (serviceResult.IsFailure)
{
    Console.Error.WriteLine(string.Join(Environment.NewLine, serviceResult.Errors.Select(e => e.Message)));
}
```

### <img class="bdk-doc-icon" src="assets/features/transactions.svg" width="24" height="24" alt=""> Run a transaction with `WithTransactionAsync`

Use `WithTransactionAsync` when the configured provider returns an `IDatabaseTransaction` and several operations must succeed or fail together. The helper commits when the delegate returns success and rolls back when the delegate returns failure. Pass the supplied context to every ActiveEntity operation in the delegate.

Use the overload that takes an existing context when the caller owns the scope. A second entity provider can join the transaction when it resolves from that same scope and shares the database transaction owner. The caller disposes its scope.

Before committing an ActiveEntity-owned PostgreSQL transaction, the provider checks that it can still run a statement. If a failed statement left the transaction aborted, ActiveEntity rolls it back, preserves pending outbox events, and returns a failed result.

The following examples use an EF Core provider backed by `ActiveEntityDbContext`. `UseInMemoryProvider()` also supports transactions within a process, including set updates and deletes. In-memory providers resolved from the owning scope can read the staged changes in that scope. Other scopes see the committed data until the owner commits.

At commit, the in-memory provider checks the revision of each entity store the transaction has read or written. A competing change to any of those stores causes commit to return a `ConcurrencyError`. Rollback discards staged changes and restores caller IDs and concurrency versions. Disposing the owning scope also rolls back an unfinished transaction. Run external work that depends on a successful commit after the transaction returns success.

```csharp
var customer = new Customer
{
    FirstName = "John",
    LastName = "Doe",
    Email = "john.doe@example.com",
    Title = "Mr."
};
var transactionResult = await Customer.WithTransactionAsync(async context =>
{
    var insertResult = await customer.InsertAsync(context);
    if (insertResult.IsFailure)
    {
        return Result.Failure(insertResult.Errors);
    }

    var findResult = await context.Provider.FindOneAsync(customer.Id);
    if (findResult.IsFailure)
    {
        return Result.Failure(findResult.Errors);
    }

    var updatedCustomer = findResult.Value;
    updatedCustomer.Title = "Sir";
    var updateResult = await updatedCustomer.UpdateAsync(context);
    if (updateResult.IsFailure)
    {
        return Result.Failure(updateResult.Errors);
    }

    return Result.Success();
});

if (transactionResult.IsSuccess)
{
    Console.WriteLine($"Transaction committed for customer ID: {customer.Id}");
}
else
{
    Console.WriteLine($"Transaction failed and rolled back: {transactionResult.Errors}");
}
```

You can also return a value from a transaction using `WithTransactionAsync<T>`:

```csharp
var newCustomer = new Customer
{
    FirstName = "Alice",
    LastName = "Wonder",
    Email = "alice.wonder@example.com"
};

var transactionResultWithReturn = await Customer.WithTransactionAsync<Customer>(async ctx =>
{
    var insertResult = await newCustomer.InsertAsync(ctx);
    if (insertResult.IsFailure)
    {
        return Result<Customer>.Failure(insertResult.Errors);
    }

    return Result.Success(insertResult.Value);
});

if (transactionResultWithReturn.IsSuccess)
{
    Console.WriteLine($"Transaction committed. New customer ID: {transactionResultWithReturn.Value.Id}");
}
else
{
    Console.WriteLine($"Transaction failed: {transactionResultWithReturn.Errors}");
}
```

The following sequence shows the successful `WithTransactionAsync` path.

```mermaid
sequenceDiagram
    participant Client
    participant Entity as ActiveEntity<TEntity, TId>
    participant Context as ActiveEntityContext<TEntity, TId>
    participant Provider as IActiveEntityEntityProvider
    participant DB as Database

    Client->>Entity: WithTransactionAsync(ctx => { ... })
    Entity->>Context: Create Transaction Context
    Context->>Provider: BeginTransactionAsync()
    loop For each operation in transaction
        Entity->>Provider: Perform operation
        Provider->>DB: Execute Operation
    end
    Context->>Provider: CommitTransactionAsync()
    Entity->>Client: Result
```

## Behaviors

ActiveEntity runs behaviors in registration order before and after supported operations. A behavior receives the entity or query arguments, the operation result where applicable, and the cancellation token. Behavior hooks do not receive the provider or `ActiveEntityContext`.

### Logging behavior

`AddLoggingBehavior` records the entity type, operation, provider, and outcome. Failure logs include the error type. Entity IDs, filter values, payloads, and raw exception messages are excluded.

`UseEntityFrameworkProvider<ActiveEntityDbContext>()` selects the registered EF Core context with default provider options. Pass a callback to enable the generic merge strategy and set its options. Call type-specific methods such as `AddLoggingBehavior()` before the shorthand. Use the typed provider builder for options that depend on the entity type or to continue configuring the entity after selecting its provider.

```csharp
services.AddActiveEntity(c =>
{
    c.For<Customer, CustomerId>()
        .AddLoggingBehavior()
        .UseEntityFrameworkProvider<ActiveEntityDbContext>();
});
```

### Change history behavior

Register `AddChangeHistoryBehavior<TContext>()` on the EF Core provider and map `DbSet<ChangeHistoryEntry> ChangeHistory` on that context. The following configuration captures creates, direct edits, fluent changes, and set updates. It allows restore of the customer's first name through its setter.

```csharp
services.AddChangeHistory(history => history.Track<Customer>()
	.CaptureChanges()
	.AllowRestore(customer => customer.FirstName).UseValidatedSetter());

services.AddActiveEntity(config => config.For<Customer, CustomerId>()
	.UseEntityFrameworkProvider<ActiveEntityDbContext>()
	.AddChangeHistoryBehavior<ActiveEntityDbContext>());
```

The provider saves history with the entity and acknowledges pending change sets after commit. Use `IChangeHistoryService<Customer, ActiveEntityDbContext>` for queries and restore. See [Entity Change History](./features-domain-change-history.md#active-entities) for capture strategies, update limits, and native bulk-insert configuration.

### Profiling behavior

`AddProfilingBehavior()` registers `ActiveEntityProfilingBehavior<TEntity>` around complete operations, including their lifecycle hooks. Enable recording with `AddProfiling(options => options.Enabled()).WithOperationProfiling()`. If Profiling registration is omitted, the behavior executes business work without capture.

```csharp
services.AddActiveEntity(c => c.For<Customer, CustomerId>()
    .AddProfilingBehavior()
    .UseEntityFrameworkProvider<ActiveEntityDbContext>());
```

Each call joins the current operation as a segment or owns an independent `ActiveEntity` operation. Repeated calls aggregate by their complete segment path. Failed results, early returns, exceptions and caller cancellation close the recording scope. See [Profiling](./features-profiling.md#repository-and-active-entity-behaviors) for metadata, outcomes and nested repository capture.

### Domain-event publishing behavior

`AddDomainEventPublishingBehavior` publishes registered domain events before or after a successful operation. Set `PublishBefore` to select the position.

For the aggregate event model and the repository-based domain-event outbox, see [Domain Events](./features-domain-events.md).

With `AddDomainEventOutboxPublishingBehavior`, the EF provider acknowledges events after the entity and outbox rows commit. Use `WithTransactionAsync` to group writes. The provider returns `InvalidOperationError` when an ambient `TransactionScope` or an external transaction owns the commit.

```csharp
services.AddActiveEntity(c =>
{
    c.For<Customer, CustomerId>()
        .AddDomainEventPublishingBehavior(
            new ActiveEntityDomainEventPublishingBehaviorOptions { PublishBefore = false })
        .UseEntityFrameworkProvider<ActiveEntityDbContext>();
});
```

### Audit-state behavior

`AddAuditStateBehavior` updates the `AuditState` of an `IAuditable` entity. Soft deletion is disabled
by default for ActiveEntity auditing. Enable it with `AddAuditStateBehavior(o => o.EnableSoftDelete())`
to retain the entity and record deletion through `AuditState`. Implement only `IAuditable`; no
standalone deletion marker or forwarding members are required. Repository audit behavior keeps
its existing soft-delete-enabled default.

The built-in providers run before-write behaviors inside their rollback boundary. Rejected validation,
failed lifecycle callbacks, stale versions, and confirmed transaction rollback restore the original
audit values and reference. A later write on the same context therefore cannot persist audit changes
from a rejected operation. Set updates are rejected, and set deletion is rejected while audit soft
deletion is enabled.

Custom providers leave `SupportsWriteBehaviorCallbacks` at its default `false` to run before-write
behaviors in the outer pipeline. A provider can return `true` when it invokes
`ActiveEntityCallbackOptions.BeforeWriteAsync` once inside its rollback boundary, before lifecycle
callbacks. The EF Core and DevKit in-memory providers implement that contract.

```csharp
services.AddActiveEntity(c =>
{
    c.For<Customer, CustomerId>()
        .AddAuditStateBehavior(o => o.EnableSoftDelete())
        .UseEntityFrameworkProvider<ActiveEntityDbContext>();
});
```

### Standalone soft-delete behavior

Use `ISoftDeletable` with `AddSoftDeleteBehavior` for entities that need retention without audit
metadata. The behavior enables soft deletion by default. Normal reads hide retained rows;
`ExcludeDeleted = false` includes them without changing how deletion works. Set
`SoftDeleteEnabled = false` explicitly to select physical deletion.

```csharp
public sealed class InventoryNotice : ActiveEntity<InventoryNotice, Guid>, ISoftDeletable
{
    public string Message { get; set; }

    public bool? Deleted { get; private set; }

    public void SetDeleted(bool value = true) => this.Deleted = value;
}

services.AddActiveEntity(configuration =>
{
    configuration.For<InventoryNotice, Guid>()
        .AddSoftDeleteBehavior()
        .UseEntityFrameworkProvider<InventoryContext>();
});
```

Map `Deleted` as a nullable Boolean column for this variant. Audited entities instead map their
`AuditState` and register the audit behavior. Configuring both deletion behaviors for one entity
is rejected. Deleting a marked ActiveEntity without a deletion behavior also fails before a write;
register the intended behavior instead of relying on the provider to infer retention from the type.

The operation's policy applies to all read families, including counts, existence, projections,
ID selection, and paging. The provider applies deletion filtering before computing page totals.
Enabled soft deletion rejects `DeleteSetAsync`; use the ordinary entity deletion overloads.
Marker-only set updates cannot assign deletion state directly.

### Data-annotation validation behavior

`AddAnnotationsValidator` validates entity properties before persistence operations. Supported `System.ComponentModel.DataAnnotations` attributes include:

- `[Required]` rejects a null or empty value.
- `[MinLength]`, `[MaxLength]`, and `[StringLength]` constrain string length.
- `[Range]` constrains a numeric value.
- `[RegularExpression]` matches a string against a regular expression.
- `[EmailAddress]`, `[Url]`, and `[Phone]` validate common text formats.
- `[Compare]` compares two property values.

Register the behavior for an entity:

```csharp
services.AddActiveEntity(c =>
{
    c.For<Supplier, Guid>()
        .AddAnnotationsValidator()
        .UseEntityFrameworkProvider<ActiveEntityDbContext>();
});
```

The entity declares its constraints with data-annotation attributes:

```csharp
public class Supplier : ActiveEntity<Supplier, Guid>, IAuditable, IConcurrency
{
    [Required]
    [MinLength(3)]
    [MaxLength(100)]
    public string Name { get; set; }

    [Required]
    [RegularExpression(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")]
    public string Email { get; set; }

    [Range(1, 5)]
    public int Rating { get; set; }

    public AuditState AuditState { get; set; } = new();
    public Guid ConcurrencyVersion { get; set; }
}
```

An invalid entity returns a failed result:

```csharp
var supplier = new Supplier
{
    Name = "A",
    Email = "invalid-email",
    Rating = 6
};

var insertResult = await supplier.InsertAsync();
if (insertResult.IsFailure)
{
    Console.Error.WriteLine(string.Join(Environment.NewLine, insertResult.Errors.Select(e => e.Message)));
}
```

Validation failures contain a `FluentValidationError`.

### FluentValidation behavior

`AddValidatorBehavior` registers a FluentValidation validator for selected operations. The delete validator below assumes that `Order` also has a configured provider.

```csharp
public class BasicCustomerValidator : AbstractValidator<Customer>
{
    public BasicCustomerValidator()
    {
        RuleFor(c => c.FirstName).NotEmpty().WithMessage("First name is required");
        RuleFor(c => c.LastName).NotEmpty().WithMessage("Last name is required");
    }
}

public class BusinessCustomerValidator : AbstractValidator<Customer>
{
    public BusinessCustomerValidator()
    {
        RuleFor(c => c.Email).NotEmpty().EmailAddress().WithMessage("A valid email address is required");
    }
}

public class DeleteCustomerValidator : AbstractValidator<Customer>
{
    public DeleteCustomerValidator()
    {
        RuleFor(c => c.Id)
            .MustAsync(async (id, ct) =>
            {
                var existsResult = await Order.ExistsAsync(
                    o => o.CustomerId == id && o.Status == OrderStatus.Pending,
                    null,
                    ct);

                return existsResult.IsSuccess && !existsResult.Value;
            })
            .WithMessage("Cannot delete a customer with pending orders.");
    }
}

services.AddActiveEntity(c =>
{
    c.For<Customer, CustomerId>()
        .AddValidatorBehavior<Customer, CustomerId, BasicCustomerValidator>(o => o.ApplyOnInsert())
        .AddValidatorBehavior<Customer, CustomerId, BusinessCustomerValidator>(o => o.ApplyOnUpdate())
        .AddValidatorBehavior<Customer, CustomerId, DeleteCustomerValidator>(o => o.ApplyOnDelete())
        .UseEntityFrameworkProvider<ActiveEntityDbContext>();
});

var customer = new Customer
{
    FirstName = "John",
    LastName = "Doe",
    Email = "john.doe@example.com",
    Title = "Mr."
};
var insertResult = await customer.InsertAsync();

customer.Email = "invalid";
var updateResult = await customer.UpdateAsync();

// Assume a pending order exists for customer.Id.
var deleteResult = await customer.DeleteAsync();
```

Each `ApplyOn*` method limits its validator to the selected operation. Validation failures contain a `FluentValidationError`.

### Custom behaviors

Extend `ActiveEntityBehaviorBase<TEntity>` and override the hooks that the behavior needs.

```csharp
public sealed class CustomBehavior<TEntity> : ActiveEntityBehaviorBase<TEntity>
    where TEntity : class, IEntity
{
    public override Task<Result> BeforeInsertAsync(
        TEntity entity,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result.Success());
    }
}

services.AddActiveEntity(c =>
{
    c.For<Customer, CustomerId>()
        .AddBehaviorType(typeof(CustomBehavior<Customer>))
        .UseEntityFrameworkProvider<ActiveEntityDbContext>();
});
```

## Advanced usage

`[ActiveEntityFeatures]` enables source-generated query members on a `partial` entity class. With no argument, the attribute enables `ActiveEntityFeatures.All`. Pass one or more enum values to limit generation.

### Enable generated features

The available values are `Forwarders`, `ConventionFinders`, `Specifications`, `QueryDsl`, and `ParentQueries`.
Use `ActiveEntityFeatures.None` to opt out. The annotated model must be a non-generic, top-level partial class derived from `ActiveEntity<TEntity, TId>` with itself as `TEntity`.

```csharp
[TypedEntityId<Guid>]
[ActiveEntityFeatures(
    ActiveEntityFeatures.Forwarders |
    ActiveEntityFeatures.ConventionFinders |
    ActiveEntityFeatures.Specifications |
    ActiveEntityFeatures.QueryDsl)]
public partial class Customer : ActiveEntity<Customer, CustomerId>
{
    public string FirstName { get; set; }
    public string LastName { get; set; }
    public bool IsActive { get; set; }
    public int Visits { get; set; }
    public DateTime? LastVisited { get; set; }
}
```

### Exclude properties from generation

Apply `[ActiveEntityIgnore]` to a property to skip all generated helpers for it. To skip specific features, pass one or more `ActiveEntityFeatures` flags.

```csharp
[ActiveEntityIgnore]
public int LockVersion { get; set; }

[ActiveEntityIgnore(ActiveEntityFeatures.ConventionFinders)]
public DateTime? LastVisited { get; set; }

[ActiveEntityIgnore(ActiveEntityFeatures.ConventionFinders | ActiveEntityFeatures.Specifications)]
public int OrdersCount { get; set; }
```

`LastVisited` still gets specification helpers such as `LastVisitedGreaterThan(...)`. The other two properties skip both convention finders and specifications. `QueryDsl` and `Forwarders` generate entity-level members. Explicit queries can reference ignored properties.

An overriding property inherits the exclusion from its base declaration. Apply `[ActiveEntityIgnore(ActiveEntityFeatures.None)]` to an override to allow generation for it again.

### Generate a parent-scoped query

Declare the relationship on the child's foreign key to generate an extension such as `ForCustomer`. Enable `ParentQueries` and `QueryDsl` on the child to use the extension with `Order.Query()`.

```csharp
[TypedEntityId<Guid>]
public partial class Customer : ActiveEntity<Customer, CustomerId>
{
    public ICollection<Order> Orders { get; set; } = [];
}

[TypedEntityId<Guid>]
[ActiveEntityFeatures(ActiveEntityFeatures.QueryDsl | ActiveEntityFeatures.ParentQueries)]
public partial class Order : ActiveEntity<Order, OrderId>
{
    [ActiveEntityParentQuery(typeof(Customer), "ForCustomer")]
    public CustomerId CustomerId { get; set; }
}
```

Read `customer.Orders` to use the collection already loaded with the customer by your EF configuration. Query the orders directly when you only have the key or want a projection.

```csharp
var orderIds = await Order.Query(ctx)
    .ForCustomer(customerId)
    .OrderBy(o => o.Id)
    .Take(25)
    .ProjectAllPagedAsync(o => o.Id, ct);
```

`ForCustomer` takes a generated `CustomerId` and filters by `Order.CustomerId`. Apply `[ActiveEntityIgnore(ActiveEntityFeatures.ParentQueries)]` to suppress generation for a property. `BDKAE005` reports invalid declarations, including a key type mismatch. `BDKAE003` reports conflicts with another extension or with an instance method that would receive the call.

### Convention finders

`ConventionFinders` generates two methods for each supported property:

- `FindAllBy<PropertyName>Async(value)` returns all matching entities.
- `FindOneBy<PropertyName>Async(value)` returns the first matching entity.

The generator supports readable scalar properties on the model and its application base classes, including nullable values, value objects, enumerations, and typed IDs.

Smart-enum finders and equality specifications support `Enumeration`, `Enumeration<TValue>`, and `Enumeration<TId, TValue>`. Pass the typed member to generated APIs. In a `FilterModel`, equality and inequality also accept the member's ID. [Smart-enum filters](./features-filtering.md#smart-enum-ids)

```csharp
var customersResult = await Customer.FindAllByLastNameAsync("Doe");
if (customersResult.IsSuccess)
{
    foreach (var customer in customersResult.Value)
    {
        Console.WriteLine(customer.FirstName);
    }
}
```

### Generated specifications

`Specifications` generates a nested `Customer.Specifications` class. The generated methods cover equality and the comparisons supported by each property type.

```csharp
var specification = Customer.Specifications.LastNameEquals("Doe")
    .And(Customer.Specifications.VisitsGreaterThan(5));

var customersResult = await Customer.FindAllAsync(specification);
```

For the underlying specification model, see [Domain Specifications](./features-domain-specifications.md).

### Fluent query DSL

`QueryDsl` generates `Query()` and a typed query builder. The builder supports filters, specifications, includes, ordering, paging, counts, existence checks, and projections.

Each composition call returns a new query. Save the returned query or continue chaining it. Multiple `OrderBy` or `OrderByDescending` calls add sort keys in call order. Earlier keys remain primary.

```csharp
var pagedResult = await Customer.Query()
    .Where(Customer.Specifications.IsActiveEquals(true))
    .And(Customer.Specifications.LastNameEquals("Doe"))
    .OrderBy(c => c.FirstName)
    .Skip(0)
    .Take(10)
    .ToPagedListAsync();

if (pagedResult.IsSuccess)
{
    foreach (var customer in pagedResult.Value)
    {
        Console.WriteLine(customer.FirstName);
    }

    Console.WriteLine($"Total customers: {pagedResult.TotalCount}");
}
```

Use a named extension method when several callers share the same selection. The method can accept a typed argument and returns a query that callers can extend before executing it.

```csharp
public static class CustomerQueries
{
    public static ActiveEntityQueryBase<Customer, CustomerId> VisitedSince(
        this ActiveEntityQueryBase<Customer, CustomerId> query, DateTime since) =>
        query.Where(customer => customer.LastVisited >= since);
}
```

```csharp
var recent = Customer.Query(context).VisitedSince(since);
var count = await recent.CountAsync(cancellationToken);
var page = await recent
    .OrderByDescending(customer => customer.LastVisited)
    .OrderBy(customer => customer.Id)
    .Take(25)
    .ProjectAllPagedAsync(customer => customer.FirstName, cancellationToken);
```

The count and projected page share the filter and context. Ordering and paging belong to the page branch. A projected page reports the total selection before paging. EF Core translates mapped scalar projections to database columns when the selector can be translated.

### Apply a filter model to a query

Use `Apply(filter)` when a grid or API supplies a `FilterModel` and the application adds its own criteria. Reuse the query to request the same page as full entities, typed IDs, or a projection.

```csharp
var query = Customer.Query(ctx)
    .Where(c => c.IsActive)
    .Apply(filter);

var customers = await query.ToPagedListAsync(ct);
var customerIds = await query.ToPagedIdsAsync(ct);
var lastNames = await query.ProjectAllPagedAsync(c => c.LastName, ct);
```

`Apply` adds the model's criteria with `AND` and preserves grouping within the model. The model's sort keys and includes follow those already on the query. The model supplies the tracking setting and replaces an earlier hierarchy when it specifies one.

The model replaces earlier `Skip` and `Take` settings. Later `Skip` or `Take` calls override that part of the window. A positive `PageSize` limits both ordinary and paged results. With `PageSize` zero or less, `ToListAsync`, `ToIdsAsync`, and `ProjectAllAsync` have no model-derived limit. The paged methods use size 10 and honor the requested page. Page totals count matching rows before paging.

If the model's page and size produce an offset that overflows, the terminal returns an `ExceptionError` containing an `OverflowException` before invoking read hooks or the provider.

If `BDKAE001` points to `[ActiveEntityFeatures]`, check the class declaration against the requirements above. `BDKAE003` identifies a declaration that collides with a generated signature, including two properties that generate the same specification method. Rename the declaration or adjust the enabled features. To resolve a specification conflict for one property, use `[ActiveEntityIgnore(ActiveEntityFeatures.Specifications)]`.

### Static query forwarders

`Forwarders` exposes compatible extension methods as static methods on the entity class. Define the extension on `ActiveEntity<TEntity, TId>`, enable `Forwarders`, and keep the entity class `partial`.

```csharp
public static class CustomerQueryExtensions
{
    /// <summary>
    /// Finds customers who visited in the last 30 days.
    /// </summary>
    public static Task<Result<IEnumerable<Customer>>> FindAllRecentlyVisitedAsync(
        this ActiveEntity<Customer, CustomerId> _,
        CancellationToken cancellationToken = default)
    {
        var since = DateTime.UtcNow.AddDays(-30);
        return Customer.FindAllAsync(
            customer => customer.LastVisited >= since,
            null,
            cancellationToken);
    }
}

var customersResult = await Customer.FindAllRecentlyVisitedAsync();
```

### Lifecycle callbacks

`ActiveEntity<TEntity, TId>` defines callbacks such as `OnBeforeInsertAsync` and `OnAfterUpdateAsync`. Each callback receives the configured `IActiveEntityEntityProvider<TEntity, TId>` and a cancellation token. A failed result from a lifecycle callback vetoes the operation.

With EF Core, callbacks can read through the supplied provider. A nested ActiveEntity write or transaction completion on the same `DbContext` returns `InvalidOperationError`. To coordinate several writes, call them from a `WithTransactionAsync` delegate.

```csharp
[TypedEntityId<Guid>]
public partial class Order : ActiveEntity<Order, OrderId>
{
    public decimal Subtotal { get; set; }
    public decimal Shipping { get; set; }
    public decimal Tax { get; set; }
    public decimal Total => this.Subtotal + this.Shipping + this.Tax;

    protected override Task<Result> OnBeforeInsertAsync(
        IActiveEntityEntityProvider<Order, OrderId> _,
        CancellationToken cancellationToken)
    {
        return Task.FromResult(this.Total < 0
            ? Result.Failure("The order total cannot be negative.")
            : Result.Success());
    }
}
```

Use callbacks for rules that depend on the entity's own state. Use behaviors for concerns shared by several entity types. Use an application service or command when a process coordinates several entities or external services.

## Appendix A: limits

ActiveEntity has these boundaries:

- One provider is configured for each entity type.
- The EF Core provider still requires normal EF Core entity and relationship configuration.
- Provider capabilities determine transaction and batch-operation behavior.
- Cross-entity workflows belong in an application service, command, or orchestration.
- Database-specific queries can use a repository or the database API directly.

## Appendix B: Repository comparison

ActiveEntity places persistence methods on the entity type. This keeps common CRUD calls close to the model and makes those calls easy to discover. The provider and behavior abstractions keep the entity methods independent of one persistence implementation.

A repository keeps persistence behind a separate dependency. Prefer it when the application layer must control query composition, when several implementations need different contracts, or when a use case depends on database-specific operations.

Both patterns support typed IDs, domain events, specifications, paging, and EF Core aggregate mapping. A module can use ActiveEntity for one aggregate and repositories for another. For a longer design comparison, see [Repository versus ActiveEntity](./site/decisions-repository-vs-activeentity.md).

## Appendix C: `ActiveEntityContext` and `ActiveEntityContextScope`

### Scope ownership

`ActiveEntityContext<TEntity, TId>` exposes two read-only properties:

- `Provider` is the `IActiveEntityEntityProvider<TEntity, TId>` for the operation.
- `Behaviors` is the collection of `IActiveEntityBehavior<TEntity>` instances for the operation.

When `ActiveEntityContextScope` creates the context, it resolves both properties from the same dependency injection scope. Scoped dependencies such as an EF Core `DbContext` are therefore shared for the lifetime of that context.

Do not cache a context or use it after its delegate completes. The helper disposes a scope that it creates, and later access to services from that scope can throw `ObjectDisposedException`.

### Context reuse

`ActiveEntityContextScope.UseAsync` accepts an existing context or `null`:

```csharp
public static Task<TResult> UseAsync<TEntity, TId, TResult>(
    ActiveEntityContext<TEntity, TId> context,
    Func<ActiveEntityContext<TEntity, TId>, Task<TResult>> action)
    where TEntity : ActiveEntity<TEntity, TId>
```

If `context` is not null, `UseAsync` passes it to the action and does not create or dispose a scope. If `context` is null, `UseAsync` creates an asynchronous dependency injection scope, resolves the provider and behaviors, invokes the action, and disposes the scope in a `finally` block.

## Appendix D: Maintain a ticket with ActiveEntity

Run the walkthrough from the checkout root. It creates a temporary SQLite database, verifies both handlers, and deletes the file when it finishes.

```bash
dotnet run -c Release --project benchmarks/Application.Benchmarks -- --activeentity-walkthrough
```

The output reports two open tickets, one committed note, two batch updates, and the typed errors from a rejected transaction and a missing ticket.

### Register the entities

The domain model uses a generated GUID-backed ID and the query DSL.

```csharp
[TypedEntityId<Guid>]
[ActiveEntityFeatures(ActiveEntityFeatures.QueryDsl)]
public partial class MaintenanceTicket : ActiveEntity<MaintenanceTicket, MaintenanceTicketId>, IConcurrency
{
    public string Subject { get; set; }
    public int Status { get; set; }
    public DateTime OpenedAt { get; set; }
    public Guid ConcurrencyVersion { get; set; }
    public ICollection<TicketNote> Notes { get; } = new List<TicketNote>();
}
```

Register EF Core in the host and use the same scoped context for both entity providers.

```csharp
services.AddDbContext<MaintenanceDbContext>(options => options.UseSqlite(connectionString));
services.AddActiveEntity(c =>
{
    c.For<MaintenanceTicket, MaintenanceTicketId>()
        .AddLoggingBehavior()
        .UseEntityFrameworkProvider<MaintenanceDbContext>();
    c.For<TicketNote, TicketNoteId>()
        .UseEntityFrameworkProvider<MaintenanceDbContext>();
});
```

Map the typed ID through a GUID converter. The relationship uses a required typed parent ID. `AutoInclude()` loads notes when EF Core materializes a ticket aggregate. Accessing `ticket.Notes` then uses the data already loaded.

```csharp
ticket.Property(row => row.Id)
    .HasConversion(id => id.Value, value => MaintenanceTicketId.Create(value))
    .ValueGeneratedOnAdd();
ticket.Property(row => row.ConcurrencyVersion).IsConcurrencyToken();
ticket.HasMany(row => row.Notes).WithOne().HasForeignKey(note => note.TicketId);
ticket.Navigation(row => row.Notes).AutoInclude();
```

### Compose the open-ticket query

Use extension methods for named filters. Keep execution at the call site so count, entity, and projection branches can start from the same selection.

```csharp
var open = MaintenanceTicket.Query(ticketContext).Open().OpenedBefore(cutoff);
var count = await open.CountAsync(cancellationToken);
var escalations = await open.Where(ticket => ticket.Subject.StartsWith("Urgent"))
    .OrderBy(ticket => ticket.OpenedAt).OrderBy(ticket => ticket.Id)
    .Take(10).ToListAsync(cancellationToken);
var subjects = await open.OrderBy(ticket => ticket.Id).Take(25)
    .ProjectAllPagedAsync(ticket => ticket.Subject, cancellationToken);
```

The page's `TotalCount` counts the open selection before paging. The initial query remains reusable after either branch runs. To page notes directly, use their parent ID without requesting the parent aggregate.

```csharp
var notes = await TicketNote.Query(noteContext).ForTicket(ticketId).NewestFirst()
    .Take(25).ProjectAllPagedAsync(note => note.Text, cancellationToken);
```

### Make a two-entity change

Resolve both contexts through a single caller-owned scope and pass them to `WithTransactionAsync`. The helper checks that both providers share the same transaction scope before opening the transaction or invoking the delegate.

```csharp
var saved = await MaintenanceTicket.WithTransactionAsync(ticketContext, noteContext, async (tickets, notes) =>
{
    ticket.Subject = "Valve inspected";
    var changed = await ticket.UpdateAsync(tickets, cancellationToken);
    if (changed.IsFailure)
    {
        return changed;
    }

    return await new TicketNote
    {
        TicketId = ticket.Id,
        Text = "No leak detected",
        RecordedAt = DateTime.UtcNow
    }.InsertAsync(notes, cancellationToken);
}, cancellationToken);
```

A failed result rolls back the transaction. The walkthrough stages a second note and returns `ValidationError`. A fresh scope reads the changed ticket and the single committed note.

For a per-entity batch, inspect each returned result. For a database set update, supply a specification and an update expression, then read the affected count. A set update bypasses per-entity callbacks. Open a fresh context or reload any previously tracked ticket before editing it. [ActiveEntity set operations](#update-a-set-of-entities)

### Compare the repository form

Both creation handlers in the walkthrough accept a subject, persist a ticket, and return a `Result<MaintenanceTicket>`. The ActiveEntity handler uses one expression-bodied call and relies on host registration to resolve the provider. The repository handler adds an `IGenericRepository<MaintenanceTicket>` parameter and uses three statements to create the entity with its initial concurrency token, await insertion, and wrap the result. Both paths use the same EF mapping. The subsequent two-entity write passes the caller's context explicitly.

The repository query builds a specification, calls `CountAsync(specification)` for the total, and calls `ProjectAllAsync` with that specification, the selected field, and the page options. The generated query composes the selection once and returns page metadata with the projection.

### Read diagnostics

If a handwritten `Query()` collides with the generated method, `BDKAE003` points to the handwritten declaration. Rename the handwritten member or omit `QueryDsl` from that model's feature flags.

A well-formed missing ticket ID returns `NotFoundError`. When logging is registered, ActiveEntity records the entity type, operation, provider, and outcome. Logs omit the ID, filter values, entity data, and exception messages.

[Runnable walkthrough source](https://github.com/bridgingIT/bITdevKit/blob/main/benchmarks/Application.Benchmarks/ActiveEntity/ActiveEntityWalkthrough.cs) · [Benchmark commands and results](https://github.com/bridgingIT/bITdevKit/blob/main/benchmarks/Application.Benchmarks/ActiveEntity/README.md)
