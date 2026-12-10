<img class="bdk-doc-icon" src="assets/features/entity-changes.svg" width="32" height="32" alt="" align="right">

# Domain Aggregates

> Define a consistency boundary, expose business operations through its root, and reference separate aggregates by ID.

[TOC]

## Choose the consistency boundary

Start with the rules that must hold after every successful change. A purchase order must control
which lines may change, which states it can enter, and how much can be received against each
line. A receipt can change both a line's balance and the order's status, so those two pieces of
state belong in the same aggregate.

| Concept | Design |
| --- | --- |
| `PurchaseOrder` | Aggregate root. Owns the lifecycle, lines, and recorded order events. |
| `PurchaseOrderLine` | Owned child entity. Receipts address it by line ID, and its catalog item is referenced by catalog item ID. |
| `OrderedQuantity` and `Money` | Value objects. Represent values that can be compared or replaced as a whole. |
| `Supplier` | Separate aggregate. Owns the terms that govern orders placed with it. Its lifecycle is independent of any order. |
| `CatalogItem` | Separate aggregate. Owns the product's identity and current catalog name. |
| `Stock` | Separate aggregate. Owns the units counted for its referenced catalog item. |

A child entity needs identity inside its aggregate. It can still be created, updated, and loaded
through the root. The order exposes a read-only lines collection and provides named operations
such as `ReplaceLines` and `Receive`. The latter calls the line's internal receipt operation after
checking the order state and the remaining units. See the [line and value-object definitions](features-domain.md#value-objects-and-status).
See [Domain Value Objects](features-domain-valueobjects.md) for the value types' equality,
validation, and replacement rules.

## Reference other aggregates by ID

### Supplier reference

A purchase order stores a `SupplierId`. Each supplier has its own identity, terms, and lifecycle.
A change to the supplier's limit belongs on `Supplier`, and the order retains the unit price
already agreed for each line. Store a value snapshot when a rule depends on historical data and
keep the typed ID when the relationship needs to identify the other aggregate.

The submit command handler loads the supplier by the order's `SupplierId` and passes its current
terms to `SupplierEligibilityPolicy`. The policy checks whether the supplier is active and the quote
fits its limit. The purchase-order root decides whether its own state allows submission. See
[Submit through the requester](features-domain.md#submit-through-the-requester).

<!-- purchasing-source: Supplier.cs -->
```csharp
[TypedEntityId<string>]
public sealed partial class Supplier : AuditableAggregateRoot<SupplierId>, IConcurrency
{
    private Supplier() { }

    public NonBlankString Name { get; private set; }

    public SupplierTerms Terms { get; private set; }

    public SupplierEmailAddress ContactEmail { get; private set; }

    public Guid ConcurrencyVersion { get; set; }

    public static Result<Supplier> Register(SupplierId id, string name, decimal limitEur)
    {
        var supplierName = NonBlankString.Create(name);
        var limits = InclusiveRange<decimal>.Create(0m, limitEur);
        return id is null || id.IsEmpty || supplierName.IsFailure || limits.IsFailure
            ? Result<Supplier>.Failure("Assign a supplier ID, a name, and a nonnegative limit.")
            : Result<Supplier>.Success(new Supplier { Id = id, Name = supplierName.Value, Terms = new(id, true, limits.Value) });
    }

    public Result<Supplier> Rename(string input)
    {
        var name = NonBlankString.Create(input);
        return name.IsFailure
            ? name.Wrap<Supplier>()
            : this.Change().Set(supplier => supplier.Name, name.Value)
                .Register(supplier => new SupplierRenamed(supplier.Id, name.Value)).Apply();
    }

    public Result<Supplier> ChangeLimit(decimal limitEur)
    {
        var limits = InclusiveRange<decimal>.Create(0m, limitEur);
        if (limits.IsFailure)
        {
            return Result<Supplier>.Failure("The order limit must be nonnegative.");
        }

        return this.Change()
            .Set(supplier => supplier.Terms, this.Terms with { OrderLimitsEur = limits.Value })
            .Register(supplier => new SupplierLimitChanged(supplier.Id, limitEur))
            .Apply();
    }

    public Result<Supplier> ChangeContactEmail(string input)
    {
        var address = SupplierEmailAddress.Create(input);
        return address.IsFailure
            ? address.Wrap<Supplier>()
            : this.Change().Set(supplier => supplier.ContactEmail, address.Value)
                .Register(supplier => new SupplierContactChanged(supplier.Id)).Apply();
    }
}

public sealed class SupplierRenamed(SupplierId supplierId, NonBlankString name) : DomainEventBase
{
    public SupplierId SupplierId { get; } = supplierId;

    public NonBlankString Name { get; } = name;
}

public sealed class SupplierContactChanged(SupplierId supplierId) : DomainEventBase
{
    public SupplierId SupplierId { get; } = supplierId;
}

public sealed class SupplierLimitChanged(SupplierId supplierId, decimal limitEur) : DomainEventBase
{
    public SupplierId SupplierId { get; } = supplierId;

    public decimal LimitEur { get; } = limitEur;
}
```

### Catalog item reference

`CatalogItem` controls its name and `Sku`. Its stable `CatalogItemId` identifies the product,
while `Sku` is a validated, normalized business code. Renaming the item or changing its SKU leaves
its aggregate identity intact. Each purchase-order line and stock record retains that identity.
See [SKU semantics](features-domain.md#product-codes-with-domain-semantics) for the code's rules.

<!-- purchasing-source: CatalogItem.cs -->
```csharp
public sealed class CatalogItem : AuditableAggregateRoot<CatalogItemId>, IConcurrency
{
    private CatalogItem() { }

    private CatalogItem(CatalogItemId id, Sku sku, string name)
    {
        this.Id = id;
        this.Sku = sku;
        this.Name = name;
    }

    public Sku Sku { get; private set; }

    public string Name { get; private set; }

    public Guid ConcurrencyVersion { get; set; }

    public static Result<CatalogItem> Register(CatalogItemId id, Sku sku, string name) =>
        string.IsNullOrWhiteSpace(id?.Value) || sku is null || string.IsNullOrWhiteSpace(name)
            ? Result<CatalogItem>.Failure("Assign a catalog item ID, SKU, and name.")
            : Result<CatalogItem>.Success(new CatalogItem(id, sku, name.Trim()));

    public Result<CatalogItem> ChangeSku(Sku sku) => sku is null
        ? Result<CatalogItem>.Failure("Supply a validated SKU.")
        : this.Change().Set(item => item.Sku, sku)
            .Register(item => new CatalogItemSkuChanged(item.Id, sku)).Apply();

    public Result Rename(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return Result.Failure("Supply a catalog item name.");
        }

        this.Name = name.Trim();
        return Result.Success();
    }
}

public sealed class CatalogItemSkuChanged(CatalogItemId catalogItemId, Sku sku) : DomainEventBase
{
    public CatalogItemId CatalogItemId { get; } = catalogItemId;

    public Sku Sku { get; } = sku;
}
```

In the application layer, use an `IGenericRepository<CatalogItem>` to load the catalog item
before replacing the lines on a draft. Pass the item's ID to the order in the proposed line.

```csharp
var itemId = CatalogItemId.Create("CAT-1024");
var catalogItem = await catalogItems.FindOneAsync(itemId, cancellationToken: cancellationToken);
if (catalogItem is null)
{
    return Result.Failure("Catalog item was not found.");
}

return order.ReplaceLines([new(lineId, catalogItem.Id, 2, 12.50m)]);
```

### Stock reference

`Stock` owns the physical count for a catalog item. It has a GUID-backed `StockId` and
holds the same `CatalogItemId` a purchase-order line can reference. The catalog item supplies
the product identity. Inventory records counts on its own aggregate.

<!-- purchasing-source: Stock.cs -->
```csharp
[TypedEntityId<Guid>]
public sealed partial class Stock : AuditableAggregateRoot<StockId>, IConcurrency
{
    private Stock() { }

    private Stock(StockId id, CatalogItemId catalogItemId)
    {
        this.Id = id;
        this.CatalogItemId = catalogItemId;
    }

    public CatalogItemId CatalogItemId { get; private set; }

    public StockOnHand OnHand { get; private set; } = StockOnHand.Create(0).Value;

    public Guid ConcurrencyVersion { get; set; }

    public static Result<Stock> Register(StockId id, CatalogItemId catalogItemId) =>
        id is null || id.IsEmpty || string.IsNullOrWhiteSpace(catalogItemId?.Value)
            ? Result<Stock>.Failure("Assign a stock ID and a catalog item.")
            : Result<Stock>.Success(new Stock(id, catalogItemId));

    public Result RecordCount(int units)
    {
        var count = StockOnHand.Create(units);
        if (count.IsFailure)
        {
            return count;
        }

        this.OnHand = count.Value;
        return Result.Success();
    }
}
```

Registration starts the stock record at zero. `RecordCount` applies a nonnegative count.
The [stock range example](features-domain.md#use-a-range-of-stock-levels) shows how to check the
recorded count against a reorder band.

## Aggregate rules and events

A factory gives the root a valid initial state. `CreateDraft` requires an order ID and a supplier
reference. An empty draft is valid. Submission requires at least one line and the Draft status.
A receipt requires an approved or partially received order and a `NonEmptyList<ReceiptLine>`.
Each entry must reference a distinct order line and fit its outstanding balance.

For a change that must succeed as a unit, prepare the new state before assigning it. `ReplaceLines`
builds a candidate collection and rejects missing catalog item IDs, duplicate line IDs, or invalid
quantities before it replaces the current lines. Failed validation preserves the existing lines and recorded events.
`Receive` prepares all line updates before applying any. Once it updates the lines and order status,
the root records a `PurchaseOrderReceiptPosted` event for each entry.

This declaration shows the lifecycle and owned lines. The
[delivery and offer declaration](features-domain.md#delivery-and-agreed-commercial-terms) adds
value snapshots and guarded operations to the same partial `PurchaseOrder` class.

<!-- purchasing-source: PurchaseOrder.cs -->
```csharp
[TypedEntityId<Guid>]
public sealed partial class PurchaseOrder : AuditableAggregateRoot<PurchaseOrderId>, IConcurrency
{
    private readonly List<PurchaseOrderLine> lines = [];

    private PurchaseOrder() { }

    public Guid ConcurrencyVersion { get; set; }

    public SupplierId SupplierId { get; private set; }

    public PurchaseOrderStatus Status { get; private set; } = PurchaseOrderStatus.Draft;

    public string RejectionReason { get; private set; }

    public IReadOnlyList<PurchaseOrderLine> Lines
    {
        get => this.lines.OrderBy(line => line.Position).ToArray();
        private set
        {
            this.lines.Clear();
            this.lines.AddRange(value ?? []);
        }
    }

    public static Result<PurchaseOrder> CreateDraft(PurchaseOrderId id, SupplierId supplierId) =>
        id is null || id.IsEmpty || supplierId is null || supplierId.IsEmpty
            ? Result<PurchaseOrder>.Failure("Assign an order ID and select a supplier.")
            : Result<PurchaseOrder>.Success(new PurchaseOrder { Id = id, SupplierId = supplierId });

    public Result ReplaceLines(IEnumerable<ProposedLine> proposed)
    {
        if (this.Status != PurchaseOrderStatus.Draft)
        {
            return Result.Failure("Only drafts can be edited.");
        }

        if (proposed is null)
        {
            return Result.Failure("Supply the proposed lines.");
        }

        var replacement = new List<PurchaseOrderLine>();
        var ids = new HashSet<PurchaseOrderLineId>();
        foreach (var line in proposed)
        {
            if (line is null)
            {
                return Result.Failure("Supply a proposal for every line.");
            }

            var quantity = OrderedQuantity.Create(line.Units);
            if (line.Id is null || line.Id.Value == Guid.Empty || !ids.Add(line.Id) ||
                string.IsNullOrWhiteSpace(line.CatalogItemId?.Value) ||
                quantity.IsFailure || line.UnitPriceEur < 0)
            {
                return Result.Failure("Each line needs a unique ID, catalog item, positive quantity, and nonnegative price.");
            }

            replacement.Add(new PurchaseOrderLine(line.Id, line.CatalogItemId, quantity.Value, line.UnitPriceEur, replacement.Count));
        }

        this.lines.Clear();
        this.lines.AddRange(replacement);
        return this.Record("Lines replaced");
    }

    public Result Submit()
    {
        var allowed = Rule.Check(new PurchaseOrderCanSubmitRule(this), throwOnRuleFailure: false);
        return allowed.IsFailure ? allowed : this.Transition(PurchaseOrderStatus.Draft, PurchaseOrderStatus.Submitted);
    }

    public Result Approve() => this.Transition(PurchaseOrderStatus.Submitted, PurchaseOrderStatus.Approved);

    public Result Reject(string reason)
    {
        if (this.Status != PurchaseOrderStatus.Submitted || string.IsNullOrWhiteSpace(reason))
        {
            return Result.Failure("Only submitted orders can be rejected, with a reason.");
        }

        this.RejectionReason = reason.Trim();
        this.Status = PurchaseOrderStatus.Rejected;
        return this.Record("Rejected");
    }

    public Result Revise()
    {
        if (this.Status != PurchaseOrderStatus.Rejected)
        {
            return Result.Failure("Only rejected orders can be revised.");
        }

        this.RejectionReason = null;
        return this.Transition(PurchaseOrderStatus.Rejected, PurchaseOrderStatus.Draft);
    }

    public Result Receive(PurchaseOrderLineId lineId, int units) =>
        this.Receive(NonEmptyList<ReceiptLine>.Create([new(lineId, units)]).Value);

    public Result Receive(NonEmptyList<ReceiptLine> receipt)
    {
        if (receipt is null || (this.Status != PurchaseOrderStatus.Approved &&
            this.Status != PurchaseOrderStatus.PartiallyReceived))
        {
            return Result.Failure("Supply a receipt for an approved or partially received order.");
        }

        var updates = new List<(PurchaseOrderLine Line, int Units)>(receipt.Count);
        var ids = new HashSet<PurchaseOrderLineId>();
        foreach (var entry in receipt)
        {
            if (entry?.LineId is null || !ids.Add(entry.LineId))
            {
                return Result.Failure("Each receipt entry requires a distinct order line.");
            }

            var line = this.lines.Find(item => item.Id == entry.LineId);
            if (line is null || entry.Units <= 0 || entry.Units > line.RemainingUnits)
            {
                return Result.Failure("Receipt quantities must fit the remaining balance on each order line.");
            }

            updates.Add((line, entry.Units));
        }

        foreach (var (line, units) in updates)
        {
            line.Receive(units);
        }

        this.Status = this.lines.All(item => item.RemainingUnits == 0)
            ? PurchaseOrderStatus.Received
            : PurchaseOrderStatus.PartiallyReceived;
        this.DomainEvents.Register(updates.Select(update =>
            new PurchaseOrderReceiptPosted(this.Id, update.Line.Id, update.Units)));
        return Result.Success();
    }

    public Result Cancel()
    {
        if (this.Status == PurchaseOrderStatus.PartiallyReceived || this.Status == PurchaseOrderStatus.Received ||
            this.Status == PurchaseOrderStatus.Cancelled)
        {
            return Result.Failure("Only open orders without receipts can be cancelled.");
        }

        this.RejectionReason = null;
        this.Status = PurchaseOrderStatus.Cancelled;
        return this.Record("Cancelled");
    }

    private Result Transition(PurchaseOrderStatus expected, PurchaseOrderStatus next)
    {
        if (this.Status != expected)
        {
            return Result.Failure($"Expected {expected.Value}.");
        }

        this.Status = next;
        return this.Record(next.Value);
    }

    private Result Record(string action)
    {
        this.DomainEvents.Register(new PurchaseOrderChanged(this.Id, action));
        return Result.Success();
    }
}
```

## Persistence and publication

Store and reload the order through `IGenericRepository<PurchaseOrder>`. Save its lines in the same
transaction. In EF Core, map them as owned children with a key composed of the order ID and line
ID. Map `SupplierId` to its scalar value on the order. A repository for `Supplier` loads and saves
supplier state separately.

```csharp
builder.Property(order => order.SupplierId)
    .HasConversion(id => id.Value, value => SupplierId.Create(value))
    .IsRequired();
```

Publish the root's recorded events through repository behaviors or an outbox after the state
change persists. Event handlers can coordinate work across roots when the domain permits it to
complete separately. If a business rule itself must hold atomically across two pieces of state,
review the consistency boundary before relying on an event to enforce it.

See [Domain Repositories](features-domain-repositories.md) for persistence and
[Domain Events](features-domain-events.md) for publication.

## Fluent aggregate updates

`Change()` runs a sequence of checks, mutations, and event registrations on an entity. Keep the
sequence inside a named domain method. `Supplier.ChangeLimit` builds an `InclusiveRange<decimal>`
from zero to the proposed limit before calling `Change()`. `Set` installs the validated terms,
and `Register` records `SupplierLimitChanged` when the limit changes.

If an operation fails, earlier mutations remain on the entity. A false `When` skips later steps
and registers events queued before it. For an update that must leave the entire aggregate intact
on failure, validate the proposed state before applying it, as in [ReplaceLines](#aggregate-rules-and-events).

### Declaration-order execution

Checks and changes execute in the order they are declared.

```csharp
return this.Change()
    .Set(c => c.Name, "John")       // 1. Executes first
    .Check(c => c.Name != null, "") // 2. Validates immediately after Set
    .When(c => c.Age >= 18)         // 3. Circuit breaker - cancels remaining if false
    .Set(c => c.Status, Adult)      // 4. Only executes if When succeeded
    .Register(c => new Event())     // 5. Queues event if changes occurred
    .Apply();
```

```mermaid
sequenceDiagram
    participant Dev as Developer
    participant Builder as ChangeBuilder
    participant Agg as AggregateRoot
    participant Events as DomainEvents

    Dev->>Builder: this.Change()<br/>.Set(Property1)<br/>.Check(Rule1)<br/>.When(Guard)<br/>.Set(Property2)<br/>.Register(Event)<br/>.Apply()

    Note over Builder: Execute in declaration order

    Builder->>Agg: Set Property1
    Builder->>Builder: Check Rule1 (immediate)

    alt When Guard Passes
        Builder->>Agg: Set Property2
        Builder->>Builder: Queue Event
        Builder->>Events: Register Events at Apply() end
        Builder-->>Dev: Success Result
    else When guard fails
        Note over Builder: Skip remaining operations<br/>Property1 changed, Property2 unchanged
        Builder->>Events: Register events for changes before When
        Builder-->>Dev: Success Result (partial changes)
    end
```

### Usage

#### Basic property update

```csharp
public Result<Customer> ChangeName(string firstName, string lastName)
{
    return this.Change()
        .Set(c => c.FirstName, firstName)
        .Set(c => c.LastName, lastName)
        .Register(c => new CustomerNameChangedEvent(c.Id))
        .Apply();
}
```

#### Conditional logic with `When`

The `When` method acts as a circuit breaker at its declared position. Operations **before** When execute normally, operations **after** When only execute if the condition is true.

```csharp
public Result<Customer> PromoteToVIP()
{
    return this.Change()
        .Set(c => c.LastReviewed, DateTime.UtcNow)  // Always executes
        .When(c => c.TotalSpend > 1000)             // Circuit breaker - only proceed if true
        .Ensure(c => c.HasValidEmail(), "VIPs must have valid email")
        .Set(c => c.Status, CustomerStatus.VIP)     // Only if When passed
        .Register(c => new CustomerPromotedEvent(c.Id))
        .Apply();
}
```

**Important:** If When fails, `LastReviewed` is still updated, but `Status` remains unchanged and no promotion event is registered. This allows for partial updates with conditional logic.

#### Side effects with `OnChanged`

`OnChanged` queues actions that run only when state changed, such as updating the entity's audit state.

```csharp
public Result<Customer> ChangeStatus(CustomerStatus status)
{
    return this.Change()
        .When(_ => status != null)
        .Set(e => e.Status, status)
        .Register(e => new CustomerUpdatedDomainEvent(e))
        .OnChanged(e => e.AuditState.SetUpdated()) // Executes only if changes occurred
        .Apply();
}
```

#### Validation with `Check` and `Ensure`

- **`Ensure`**: Guard that runs at its declared position. Place it before mutations when it must be
  a precondition.
- **`Check`**: Validation that runs immediately at its declared position.

Both methods return a failure and skip later operations when their predicate is false. Neither
method rolls back mutations made by earlier operations. In this example, a failed name check
leaves the name assignment in place. Validate supplied values before mutation when the check
protects an invariant.

```csharp
public Result<Customer> UpdateProfile(string name, int age)
{
    return this.Change()
        .Ensure(c => c.IsActive, "Cannot update inactive customer")  // Pre-check
        .Set(c => c.Name, name)
        .Check(c => !string.IsNullOrEmpty(c.Name), "Name required")  // Validates immediately
        .Set(c => c.Age, age)
        .Check(c => c.Age >= 0, "Age must be positive")              // Validates immediately
        .Apply();
}
```

#### Using Result-returning factories

If the value generation itself can fail (e.g., creating a Value Object), the builder handles the `Result` automatically. If `EmailAddress.Create` returns a Failure, the chain stops, and `Apply()` returns that failure.

```csharp
public Result<Customer> ChangeEmail(string emailString)
{
    return this.Change()
        // If Create returns Failure, the chain aborts here
        .Set(c => c.Email, EmailAddress.Create(emailString))
        .Register((c, ctx) => new EmailChangedEvent(
             ctx.GetOldValue<EmailAddress>(nameof(Email)),
             c.Email))
        .Apply();
}
```

#### Collection management

```csharp
// Add/Remove items
public Result<Customer> AddTag(string tag)
{
    return this.Change()
        .Ensure(c => c.Tags.Count < 10, "Tag limit reached")
        .Add(c => c.Tags, tag)
        .Apply();
}

// Remove by ID (fails with NotFoundError if not found)
public Result<Customer> RemoveAddress(AddressId addressId)
{
    return this.Change()
        .Remove(c => c.Addresses, addressId, errorMessage: "Address not found")
        .Register(c => new CustomerUpdatedEvent(c.Id))
        .Apply();
}

// Apply action to all collection items
public Result<Customer> ClearAllPrimaryFlags()
{
    return this.Change()
        .Set(c => c.Addresses, a => a.ClearPrimary())  // Applies to all
        .Apply();
}

// Apply action to filtered items
public Result<Customer> ActivateExpiredSubscriptions()
{
    return this.Change()
        .Set(c => c.Subscriptions, s => s.IsExpired, s => s.Renew())  // Filter + action
        .Apply();
}

// Select a new primary address by ID.
public Result<Customer> SetPrimaryAddress(AddressId addressId)
{
    return this.Change()
        .Ensure(c => c.Addresses.Any(a => a.Id == addressId), "Address not found")
        .Set(c => c.Addresses, a => a.ClearPrimary())                               // Clear all
        .Set(c => c.Addresses, addressId, a => a.SetPrimary(), "Address not found") // Set one
        .Register(c => new CustomerUpdatedEvent(c.Id))
        .Apply();
}
```

#### Executing methods with Result propagation

When you need to call other domain methods that return `Result`, use `Set` to chain them. If any method fails, the entire chain stops and returns that failure.

```csharp
public Result<Customer> UpdateContactInfo(string firstName, string lastName, int age, string email)
{
    return this.Change()
        .Set(c => c.ChangeName(firstName, lastName))  // If fails, chain stops
        .Set(c => c.ChangeAge(age))                   // Only runs if previous succeeded
        .Set(c => c.ChangeEmail(email))               // Only runs if previous succeeded
        .Apply();
}

// Individual methods that return Results
public Result<Customer> ChangeName(string firstName, string lastName)
{
    return this.Change()
        .Set(c => c.FirstName, firstName)
        .Set(c => c.LastName, lastName)
        .Check(c => !string.IsNullOrEmpty(c.FirstName), "First name required")
        .Apply();
}
```

For void actions (like clearing collections), use `Execute`. If the action throws an exception, it's automatically caught and the chain stops with a failure:

```csharp
public Result<Customer> ResetData()
{
    return this.Change()
        .Execute(c => c.Tags.Clear())  // If throws exception, chain stops with failure
        .Execute(c => c.Notes.Clear())
        .Apply();
}
```

#### Result transformations with `Execute`

`Execute` can transform a `Result<TEntity>` through extensions such as `Map`, `Bind`, or `Ensure`.
Each transformation runs at its declared position. A failure skips later steps, and a preceding
false `When` skips the transformation itself. An `Execute` step can also run on its own.

```csharp
public Result<Customer> PromoteToAdult(DateTime promotedAt)
{
    return this.Change()
        .Ensure(c => c.Age >= 18 && c.HasValidEmail(), "An adult customer needs a valid email")
        .Set(c => c.Status, CustomerStatus.Adult)
        .Execute(r => r.Map(c =>
        {
            c.PromotedDate = promotedAt;
            return c;
        }))
        .Apply();
}
```

### Features

| Operation | Description |
| ----------- | ------------- |
| **`Set`** | Updates a property at its declaration position. Supports direct values, computed factories, `Result<T>` factories (fail-fast), and Result-returning methods for chaining domain logic. Only updates if value differs (automatic change detection). **Also applies actions to collection items:** all items, filtered items, or single item by ID. |
| **`Add` / `Remove` / `Clear`** | Manages collection properties with automatic change detection. `Remove` fails with `NotFoundError` if item not found. Executes at declaration position. |
| **`Ensure`** | Runs a guard at its declaration position. A false predicate returns a failure and skips later operations; earlier mutations remain. |
| **`Check`** | Post-condition validation that executes **immediately at its position** after preceding operations. If false, returns Failure result. Use for immediate validation after specific changes. |
| **`When`** | **Circuit breaker** that executes at its declaration position. If condition is false, **cancels all remaining operations** after it. Operations before When execute normally. Enables conditional operation chains. |
| **`Execute`** | Two overloads: (1) Runs arbitrary void actions at declaration position with automatic exception handling. (2) Applies Result transformations (Map, Bind, Tap, Ensure) at declaration position. Both short-circuit on failure. |
| **`Register`** | Queues a Domain Event at declaration position for registration at the end of `Apply` when changes occurred. Events queued before a false `When` are still registered. Provides `EntityChangeContext` access to old values. |
| **`OnChanged`** | Queues an action for the end of `Apply` when changes occurred. Actions run after event registration. An exception returns a failure but does not undo state or registered events. |
| **`Apply`** | Executes operations in declaration order, registers queued events, runs `OnChanged` actions when changes occurred, and returns a `Result<TEntity>`. |

