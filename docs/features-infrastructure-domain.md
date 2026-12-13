# Domain Infrastructure

> Infrastructure support for domain models.

[TOC]

## EF Core aggregate merge

Stage a new aggregate or reconcile a detached aggregate with its tracked database representation before saving it.

### Overview

`GenericEntityMergeStrategy` is part of `BridgingIT.DevKit.Infrastructure.EntityFramework`. It accepts a `DbContext` and an EF Core–mapped `IEntity`. An unset generated root key starts an insert. An assigned root key identifies the row to update. Use the strategy directly in an EF Core persistence operation or enable it through the [ActiveEntity EF Core provider](./features-domain-activeentity.md#update-an-existing-entity).

### Challenges

A detached aggregate can contain changed children, new children, and collections from which children were removed. The write needs to distinguish an omitted collection from an intentionally cleared one. It also needs to keep shared relationships outside the parts of the graph that the operation owns.

### Solution

`MergeAsync` adds a new graph to the supplied context or loads the existing root and applies the incoming graph. For each loaded collection it merges, it matches children by EF Core primary key and marks omitted children `Deleted`. The caller saves the tracked changes with `SaveChangesAsync`.

### Key features

- Child matching uses EF Core key metadata and value comparers, including composite keys.
- Owned references and ordinary EF Core references can be added, updated, or cleared according to their relationship mappings.
- Merge options control recursion depth, exclude named navigations, and supply a logger.

### Architecture

```mermaid
flowchart TD
    accTitle: EF Core aggregate merge
    accDescr: The strategy stages a new graph or looks up an existing root to merge changes. The caller saves the tracked result.
    Input["MergeAsync receives an aggregate"] --> Key{"Root key is unset and generated?"}
    Key -->|Yes| Add["Add the graph to the context"]
    Add --> Tracked
    Key -->|No| Lookup["Look up the root by ID in a tracking query"]
    Lookup --> Found{"Root found?"}
    Found -->|No| Missing["Return NotFoundError"]
    Found -->|Yes| Scalars["Copy scalar values to the tracked root"]
    Scalars --> Depth{"Continue into navigations at this depth?"}
    Depth -->|No| Tracked["Return a successful result with the tracked root"]
    Depth -->|Yes| Relationships["Reconcile eligible references and loaded collections"]
    Relationships --> Children["Match children by key and stage adds, updates, and deletes"]
    Children --> Tracked
    Tracked --> Save["Caller persists changes with SaveChangesAsync"]
```

The root query uses the context's query filters. The strategy adds includes for immediate navigations that participate in the merge. EF Core model auto-includes still apply. Nested collections are reconciled when EF Core marks them loaded. Use model auto-includes or explicit loading when the operation updates nested collections.

The strategy traverses EF Core's ordinary references and collections. The caller handles changes to many-to-many skip navigations separately. [EF Core many-to-many relationships](https://learn.microsoft.com/en-us/ef/core/modeling/relationships/many-to-many#many-to-many-with-navigations-to-and-from-join-entity)

`MergeAsync` returns `Task<Result<TEntity>>`. A successful result contains the tracked root. An assigned key that matches no visible root returns `NotFoundError`. Invalid arguments return `InvalidInputError`, and a root without a queryable EF Core mapping returns `InvalidOperationError`. The caller saves the tracked graph only after success and handles conflicts at save time.

#### Merge and save sequence

```mermaid
sequenceDiagram
    accTitle: EF Core aggregate merge and save
    accDescr: The strategy loads and merges the aggregate in the context. The caller decides when to save the tracked changes.
    participant Caller
    participant Merge as GenericEntityMergeStrategy
    participant Context as DbContext
    participant Database

    Caller->>Merge: MergeAsync(context, incoming, options)
    alt Generated key is unset
        Merge->>Context: Add the graph
        Merge-->>Caller: Success with the tracked root
    else Assigned root key
        Merge->>Context: Look up the root by ID with tracking and includes
        Context->>Database: Read the root and related rows
        Database-->>Context: Query result
        Context-->>Merge: Tracked root or no match
        alt Root found
            Merge->>Context: Stage scalar and relationship changes
            Merge-->>Caller: Success with the tracked root
        else Root missing or filtered
            Merge-->>Caller: Failure with NotFoundError
        end
    end
    opt Merge succeeded and caller chooses to save
        Caller->>Context: SaveChangesAsync()
        Context->>Database: Write pending changes
        Database-->>Context: Write result
        Context-->>Caller: Save result
    end
```

### Use cases

- Save an edited purchase order where the submitted line collection contains the complete list of lines to retain.
- Update aggregate details and immediate children while preserving deeper relationships.
- Merge an aggregate that references shared entities by excluding the navigations managed by other operations.

#### Disconnected Web API update

The Web API server returns an order DTO and version. The browser edits the DTO and sends it back with the original version. The server handles the update in a fresh `DbContext` and maps the DTO to a detached aggregate before merging.

```mermaid
sequenceDiagram
    accTitle: Disconnected purchase order update
    accDescr: The browser displays and edits an order DTO. The server owns both DbContexts and handles version checks, merging, and saving.
    actor Browser
    participant API as Web API server

    Browser->>API: GET /orders/42
    activate API
    API->>API: Read the order in the read request's DbContext
    API-->>Browser: Order DTO and version
    deactivate API

    Note over Browser: Edit the DTO and keep the original version

    Browser->>API: PUT /orders/42<br/>Edited DTO and original version
    activate API
    API->>API: Use a fresh DbContext, authorize, and validate
    opt Request allowed
        API->>API: Map the DTO with its version, call MergeAsync, and save
    end
    alt Update saved
        API-->>Browser: Updated DTO and new version
    else Request rejected, concurrency conflict, or save failed
        API-->>Browser: Error response
    end
    deactivate API
```

Map the original version from the DTO onto `ConcurrencyVersion`. The merge uses that version at save time to detect stale updates, including writes that occur while the request is in progress. When the request replaces order lines, send the complete line collection that should remain.

### Basic usage

This model stores purchase orders and their lines in a relational database.

```csharp
public sealed class PurchaseOrder : Entity<int>, IConcurrency
{
    public string Reference { get; set; }
    public Guid ConcurrencyVersion { get; set; }
    public ICollection<PurchaseOrderLine> Lines { get; set; } = [];
}

public sealed class PurchaseOrderLine : Entity<int>
{
    public int PurchaseOrderId { get; set; }
    public int Quantity { get; set; }
}

public sealed class PurchasingContext(DbContextOptions<PurchasingContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<PurchaseOrder>().Property(o => o.ConcurrencyVersion).IsConcurrencyToken();
        b.Entity<PurchaseOrder>()
            .HasMany(o => o.Lines)
            .WithOne()
            .HasForeignKey(l => l.PurchaseOrderId);
    }
}
```

For a new order, leave its generated `Id` unset. To update an existing order, pass its `Id` and the client's version. A merge depth of one applies updates to the order and its immediate lines. The method passes merge failures back to the caller and returns the order with its ID and version after saving.

```csharp
public static class PurchaseOrderPersistence
{
    public static async Task<Result<PurchaseOrder>> SaveOrderAsync(PurchasingContext db, PurchaseOrder incoming, CancellationToken ct)
    {
        var merged = await GenericEntityMergeStrategy.MergeAsync(
            db, incoming, new GenericEntityMergeStrategy.Options { MaxDepth = 1 }, ct);

        if (merged.IsFailure)
        {
            return merged;
        }

        try
        {
            await db.SaveChangesAsync(ct);
            return merged;
        }
        catch (DbUpdateConcurrencyException)
        {
            return Result<PurchaseOrder>.Failure(new ConcurrencyError("The purchase order changed since it was loaded."));
        }
    }
}
```

#### Update with ActiveEntity

Use the same line entity and EF Core mapping with this ActiveEntity version of `PurchaseOrder`.

```csharp
public sealed class PurchaseOrder : ActiveEntity<PurchaseOrder, int>, IConcurrency
{
    public string Reference { get; set; }
    public Guid ConcurrencyVersion { get; set; }
    public ICollection<PurchaseOrderLine> Lines { get; set; } = [];
}
```

Register `PurchasingContext` with your EF Core provider, then enable the merge strategy for `PurchaseOrder`.

```csharp
services.AddActiveEntity(c => c.For<PurchaseOrder, int>()
    .UseEntityFrameworkProvider<PurchasingContext>(p => p.WithGenericMergeStrategy(o => o.MaxDepth = 1)));
```

In ASP.NET Core, call `app.UseActiveEntity()` after building the app. Pass the detached order with the client's original `ConcurrencyVersion` to `UpdateAsync`. The provider merges and saves the graph. [ActiveEntity documentation](./features-domain-activeentity.md#update-an-existing-entity)

```csharp
var saved = await incoming.UpdateAsync(ct);
```

#### Save with an EF Core repository

Register the repository for the directly mapped `PurchaseOrder` and its `PurchasingContext`. Enable the merge on that registration and inject `IGenericRepository<PurchaseOrder>` where you save detached orders. [Domain Repositories documentation](./features-domain-repositories.md#save-detached-aggregates-with-ef-core)

```csharp
services.AddEntityFrameworkRepository<PurchaseOrder, PurchasingContext>()
    .WithGenericMergeStrategy(o => o.MaxDepth = 1)
    .WithBehavior<RepositoryLoggingBehavior<PurchaseOrder>>();
```

`UpdateResultAsync` merges an existing order and returns the saved graph. Use `UpsertResultAsync` to allow a new order with an unset generated ID. For a new order with an application-assigned ID, call `InsertResultAsync`.

```csharp
var saved = await repository.UpdateResultAsync(incoming, ct);
```

### Merge rules

#### New roots

Leave the root key unset and configure EF Core to generate it. The strategy stages the incoming graph with EF Core's `AddAsync`, and `SaveChangesAsync` persists it. The merge depth and navigation exclusions apply to updates. When a new graph refers to an existing row, supply its foreign key or use an entity the context already tracks for that reference.

#### Collections

- A `null` collection preserves the existing relationship. Initialize it to `null` explicitly when the operation omits a collection whose entity property defaults to an empty list.
- A non-null collection replaces the contents of the loaded navigation. Matching keys are merged, incoming children without a match are added, and existing children missing from the input are marked `Deleted`. An empty collection marks every child in the loaded navigation `Deleted`.
- The collection sets its children's parent. The merge preserves the parent link on matching children and stages unmatched children for insertion. Supply an explicit value for a generated child key only when the model and database accept explicit values.
- Use complete collections for replacement. Exclude a navigation when the incoming list represents only a page or a subset of its children.

#### References

An incoming reference with the same key is merged into the tracked reference. When an owned reference already exists, the merge updates its tracked value. An optional reference can be cleared with a null reference and a cleared foreign key where one is present. An incoming foreign key can also select an existing principal.

#### Optimistic concurrency

Implement `IConcurrency` and map `ConcurrencyVersion` as an EF Core concurrency token. The strategy initializes the mapped token on a new root. On update, it uses the caller's tokens as the expected versions and assigns new versions to the tracked root and matching descendants. A version mismatch produces `DbUpdateConcurrencyException` when the caller saves.

When saving an already tracked graph, the merge uses EF Core's original token values. It advances the root token and the tokens of modified descendants reached through loaded relationships within the configured merge depth.

After saving, return the versions from the merged graph to the browser. The ActiveEntity EF Core provider returns that graph from a successful update or upsert and reports a version mismatch as a `ConcurrencyError`.

Removing a child by omission uses the aggregate's version check. Advance the root token on every write that changes the aggregate if clients replace its child collections. For children that are versioned and edited independently of the aggregate, use an explicit delete with the child's expected version.

#### Custom ActiveEntity strategies

Register a custom strategy with the typed EF Core provider builder's `MergeStrategy` method. The delegate returns `Task<Result<TEntity>>`. On failure, ActiveEntity returns the strategy's errors and messages and aborts the write. On success, the provider saves the returned entity.

#### Options

- `MaxDepth` defaults to `null`, which allows all levels. The root is depth zero. Depth zero copies only the root's scalar values. Depth one also reconciles the root's relationships and copies scalar values on matching children.
- `IgnoredNavigations` defaults to an empty set. It uses EF Core navigation names. A name applies wherever it appears in the traversed graph.
- `Logger` supplies an optional logger for merge diagnostics.
