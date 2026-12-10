<img class="bdk-doc-icon" src="assets/features/domain.svg" width="32" height="32" alt="" align="right">

# Domain Model

> Build a purchasing model with DevKit aggregates, entities, value objects, rules, policies, and domain events.

[TOC]

## Overview

The Domain packages supply the tactical building blocks used to express business concepts in
code. This guide uses aggregates, entities, value objects, typed IDs, enumerations, rules, policies,
and events together in one model.

Each section explains the business rule, the type that owns it, and the DevKit API used to enforce
it. Detailed API descriptions have their own feature pages:

- [Domain Aggregates](./features-domain-aggregates.md) for consistency boundaries, owned entities, and aggregate references
- [Domain Value Objects](./features-domain-valueobjects.md) for equality, factories, ordering, and built-in domain values
- [Domain Events](./features-domain-events.md) for aggregate-raised events and the domain-event outbox
- [Event Sourcing](./features-event-sourcing.md) for aggregate-event streams and event-store-based modeling
- [Domain Specifications](./features-domain-specifications.md) for reusable query and selection criteria
- [Domain Policies](./features-domain-policies.md) for contextual business decisions over a domain context
- [Domain Repositories](./features-domain-repositories.md) for repository abstractions, find options, includes, and behaviors
- [ActiveEntity](./features-domain-activeentity.md) for the optional active-record-style alternative

## Challenges

Domain models need stable identity, equality semantics, consistency boundaries, domain events, and
types that express business meaning. Primitive identifiers, repeated mutation checks, and plain C#
enums can make invalid combinations easier to construct and state transitions harder to audit.

## Solution

The Domain packages provide entity and aggregate-root base classes, value objects, typed entity IDs,
enumerations, domain events, and an ordered change builder. These types are infrastructure-neutral
and can be composed without exposing persistence concerns to the domain model.

## Key Features

- Identity-based equality through `Entity<TId>`
- Aggregate boundaries and event registration through `AggregateRoot<TId>`
- Structural equality, comparable scalars, nonempty lists, and inclusive ranges
- Enumeration base types with optional partial-class source generation
- Typed entity ID generation for `Guid`, `int`, `long`, and `string` values
- Ordered entity changes with change detection, guards, result propagation, and event registration
- Reusable rules and contextual domain policies with explicit failure results
- Audit state, optimistic-concurrency markers, and soft-deletion contracts
- Repository and specification abstractions for loading complete aggregates

## Architecture

`Entity<TId>` supplies identity and equality behavior. `AggregateRoot<TId>` adds a `DomainEvents`
collection. Value objects and enumerations model concepts without entity identity. The
`[TypedEntityId<T>]` generator creates an `EntityId<T>` subclass for an attributed class. The
`Change()` extension creates an `EntityChangeBuilder<TEntity>` that applies queued operations in
declaration order.

Domain types define valid state and decisions. Application handlers load aggregates, call their
operations, and save successful changes. Infrastructure supplies repository implementations,
audit and concurrency enforcement, and event publication. A domain service such as pricing
computes a business answer without choosing a repository or opening a transaction.

## Use Cases

- Model entities and aggregate roots with explicit identity semantics.
- Prevent identifiers for different entity types from being mixed accidentally.
- Represent domain states that need data or behavior beyond a C# `enum`.
- Apply several aggregate mutations and raise events only when values change.
- Propagate recoverable validation failures through `Result<TEntity>`.

## Basic Usage

`BridgingIT.DevKit.Domain` provides the entity and value-object base types, rules, events, and
repository abstractions. `BridgingIT.DevKit.Domain.CodeGen` generates the typed IDs and smart
enumeration helpers used below.

## Model the domain

A buyer creates a purchase order for one supplier. Each line records a catalog item, the
quantity ordered, and the agreed unit price in EUR. A draft can be submitted for approval
once it has at least one line and its total fits the active supplier's order limits.
An approver can approve the order or reject it with a reason. The buyer can revise a rejected order.

An approved order can be received in multiple deliveries. Each receipt records units against
specific order lines. The order tracks the remaining quantities and moves to Received when every
line is complete. Cancellation is possible before receiving begins.

The catalog maintains product names and stock-keeping codes. A stable catalog item ID
identifies each product independently of its current SKU. Suppliers have their own nonblank names.
Inventory counts the units on hand for those same products. It uses a reorder band to flag
when stock is low. A buyer can also capture a supplier offer and delivery instructions on the
order. The offer snapshots its reference, document link, discount, EUR freight, and invoice
conversion rate. Delivery instructions capture the destination, country, coordinates, receiving
window, and contact. Later supplier changes do not rewrite an order's agreed values.

### Building blocks in this model

| Building block | Concrete role | Where to look |
| --- | --- | --- |
| `Entity<TId>`, `IEntity` | `PurchaseOrderLine` has identity and a receipt balance inside its order | [Identity and creation](#identity-and-creation) |
| `AggregateRoot<TId>`, `IAggregateRoot` | Order, supplier, catalog item, and stock define separate consistency boundaries | [Class diagram](#class-diagram) |
| Typed IDs and aggregate references | Order and line use GUIDs; supplier and catalog use stable string keys | [Identity and creation](#identity-and-creation) |
| `ValueObject` | `DeliveryDetails` and `SupplierOffer` compare all their immutable components | [Delivery and agreed commercial terms](#delivery-and-agreed-commercial-terms) |
| `SingleValueObject<T>` and `ComparableSingleValueObject<T>` | SKU and supplier mailbox normalization, plus distinct quantity rules | [Value objects and status](#value-objects-and-status) |
| `DecimalValueObject`, `Money`, `Currency` | `FreightCharge` is a nonnegative EUR amount; quotes carry their currency | [Delivery and agreed commercial terms](#delivery-and-agreed-commercial-terms) |
| `NonBlankString`, `WebAddress`, `EmailAddress` | Supplier name, quote reference, document link, delivery address, and receiving contact | [Delivery and agreed commercial terms](#delivery-and-agreed-commercial-terms) |
| `Percentage`, `ExchangeRate` | Agreed discount and explicit invoice-currency conversion | [Pricing, supplier policy, and specifications](#pricing-supplier-policy-and-specifications) |
| `CountryCode`, `GeoCoordinate`, `TimeInterval` | Receiving country, location, and half-open delivery window | [Delivery and agreed commercial terms](#delivery-and-agreed-commercial-terms) |
| `InclusiveRange<T>`, `NonEmptyList<T>` | Supplier limits, reorder band, and nonempty receipt batches | [Aggregate rules and events](#aggregate-rules-and-events) |
| Smart enumerations | `PurchaseOrderStatus` couples stable lifecycle IDs with descriptions | [Value objects and status](#value-objects-and-status) |
| Factories and `Result<T>` | Creation and mutations reject invalid proposals before changing state | [Aggregate rules and events](#aggregate-rules-and-events) |
| `RuleBase`, `Rule.Check` | The root enforces the nonempty-draft submission invariant | [Rules, policies, and selection criteria](#rules-policies-and-selection-criteria) |
| `DomainPolicyBase<T>`, `DomainPolicies` | Submission checks the current supplier snapshot against the EUR quote | [Rules, policies, and selection criteria](#rules-policies-and-selection-criteria) |
| `Specification<T>` and composition | Select by status and supplier with the same predicate in memory and in repositories | [Compose specifications](#compose-specifications) |
| `IGenericRepository<T>` and requester handlers | Load, submit, query, and persist the order through application use cases | [Submit through the requester](#submit-through-the-requester) |
| `Change()` and pending change sets | Replace validated offer/delivery values and change supplier limits | [Fluent changes and history](#fluent-changes-and-history) |
| Domain events and event handlers | Receipt facts trigger application work after persistence | [React to recorded facts](#react-to-recorded-facts) |
| `AuditableAggregateRoot<T>`, `IAuditable` | Audit metadata on every aggregate root | [Audit state and concurrent edits](#audit-state-and-concurrent-edits) |
| `IConcurrency` | Version each aggregate to reject stale order receipts, stock counts, supplier terms, and catalog edits | [Audit state and concurrent edits](#audit-state-and-concurrent-edits) |
| `ISoftDeletable` | Alternative retention marker for entities without audit metadata; the audited roots use `IAuditable` alone | [Standalone soft-delete behavior](features-domain-activeentity.md#standalone-soft-delete-behavior) |

Overlapping base classes and alternative persistence styles are covered in
[Choose the appropriate variant](#choose-the-appropriate-variant). A model chooses one identity
and persistence style for each aggregate.

### Class diagram

The order owns its lines and references its supplier by `SupplierId`. A purchase-order line
and a `Stock` record can reference the same `CatalogItem` aggregate by `CatalogItemId`.
A receipt addresses a specific line by `PurchaseOrderLineId`.

```mermaid
classDiagram
    direction LR

    class PurchaseOrder {
        <<AggregateRoot>>
        +PurchaseOrderId Id
        +Guid ConcurrencyVersion
        +AuditState AuditState
        +SupplierId SupplierId
        +PurchaseOrderStatus Status
        +DeliveryDetails Delivery
        +SupplierOffer Offer
        +Receive(NonEmptyList~ReceiptLine~ receipt) Result
    }

    class PurchaseOrderLine {
        <<Entity>>
        +PurchaseOrderLineId Id
        +CatalogItemId CatalogItemId
        +OrderedQuantity Quantity
        +int RemainingUnits
        +int Position
    }

    class CatalogItem {
        <<AggregateRoot>>
        +CatalogItemId Id
        +Guid ConcurrencyVersion
        +Sku Sku
        +string Name
        +AuditState AuditState
        +Rename(string name) Result
    }

    class Stock {
        <<AggregateRoot>>
        +StockId Id
        +Guid ConcurrencyVersion
        +AuditState AuditState
        +CatalogItemId CatalogItemId
        +StockOnHand OnHand
        +RecordCount(int units) Result
    }

    class Supplier {
        <<AggregateRoot>>
        +SupplierId Id
        +NonBlankString Name
        +AuditState AuditState
        +Guid ConcurrencyVersion
        +SupplierEmailAddress ContactEmail
        +ChangeLimit(decimal limitEur) Result~Supplier~
    }

    class SupplierTerms {
        +bool IsActive
        +InclusiveRange~decimal~ OrderLimitsEur
    }

    class PurchaseOrderStatus {
        <<SmartEnumeration>>
        +string Description
    }

    class ReceiptLine {
        +PurchaseOrderLineId LineId
        +int Units
    }

    class DeliveryDetails {
        <<ValueObject>>
        +NonBlankString Address
        +CountryCode Country
        +GeoCoordinate Location
        +TimeInterval Window
        +EmailAddress Contact
    }

    class SupplierOffer {
        <<ValueObject>>
        +NonBlankString Reference
        +WebAddress Document
        +Percentage Discount
        +FreightCharge Freight
        +ExchangeRate InvoiceRate
    }

    PurchaseOrder *-- DeliveryDetails : captures destination
    PurchaseOrder *-- SupplierOffer : captures agreed terms
    PurchaseOrder "1" *-- "0..*" PurchaseOrderLine : owns
    PurchaseOrder ..> Supplier : references by SupplierId
    PurchaseOrder --> PurchaseOrderStatus : tracks status
    PurchaseOrder ..> ReceiptLine : validates receipt entries
    ReceiptLine ..> PurchaseOrderLine : identifies by ID
    PurchaseOrderLine ..> CatalogItem : references by CatalogItemId
    Stock ..> CatalogItem : references by CatalogItemId
    Supplier --> SupplierTerms : holds current terms
```

### Identity and creation

The order is the aggregate root. `PurchaseOrderId` identifies the order and `PurchaseOrderLineId`
identifies a line within it. Both are GUID-backed and generated from `[TypedEntityId<Guid>]`.
`CreateDraft` requires an assigned order ID and a typed supplier reference. The order starts in
Draft. A private constructor lets a persistence provider materialize an existing order.

An entity remains the same business object when its attributes change. Renaming a catalog item
does not create another product. `Entity<TId>` uses the concrete type and assigned identity for
equality. A value object answers a different question: two independently created quantities of
two units are equal because their concrete type and value are equal.

Choose an aggregate boundary around values that must remain consistent together. A line cannot
receive more than its ordered quantity, and the order's status depends on every line's balance,
so the root controls both. Save the root through one repository; do not give each line an
independent repository. A supplier serves many orders and changes independently, so it has its
own aggregate and repository. References between aggregates carry IDs rather than mutable object
graphs that invite one root to modify another.

`Supplier.Register` requires a name as well as an ID and order limit. It stores a trimmed,
case-preserving `NonBlankString`. `Supplier.Rename` validates the replacement and records an
event when the name changes; it keeps the supplier's ID and terms.

`CatalogItem` owns the product's name and `Sku`. `CatalogItemId` is the stable reference, such as
`CAT-1024`; the current stock-keeping code is a separate value, such as `SKU-1024`. Changing a
name or SKU leaves the IDs held by order lines and stock records intact. Two lines can refer to
the same catalog item and still have their own receipt balances. See
[Catalog item reference](features-domain-aggregates.md#catalog-item-reference) for the aggregate
definition and repository lookup.

Keep creation on the root while a factory can assemble a valid draft from its inputs. A separate
factory can assemble several entities from data loaded by the caller.
Input validation in an application command can improve error feedback, but it does not replace
these model factories and invariants. Domain operations must also protect callers outside that
command handler.

### Product codes with domain semantics

`Sku` is a domain-specific `SingleValueObject<string>`. This catalog trims surrounding whitespace
and normalizes codes to uppercase. A valid code has 1 to 32 ASCII letters or digits, with optional
single hyphens between nonempty groups. `tape-clear-50` and ` TAPE-CLEAR-50 ` represent the same
SKU; blank codes, embedded spaces, and empty groups such as `TAPE--50` are invalid. These are
this catalog's rules, not a universal SKU format.

<!-- purchasing-source: Sku.cs -->
```csharp
public sealed class Sku : SingleValueObject<string>
{
    private Sku(string value) : base(value) { }

    public static Result<Sku> Create(string input)
    {
        var value = input?.Trim().ToUpperInvariant();
        return string.IsNullOrEmpty(value) || value.Length > 32 || value[0] == '-' || value[^1] == '-' ||
            value.Contains("--", StringComparison.Ordinal) || value.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-')
                ? Result<Sku>.Failure("A SKU needs 1 to 32 ASCII letters or digits, with single hyphens between groups.")
                : Result<Sku>.Success(new Sku(value));
    }

    public override string ToString() => this.Value;
}
```

The value object defines normalization, validation, equality, and hashing. Its inherited JSON
factory contract applies those same rules to values and dictionary keys when reading JSON.
It does not check whether another catalog item already uses the code. Application code can
check that through a specification, and Infrastructure must enforce a unique index on the
canonical SKU to protect concurrent writes.

<!-- purchasing-usage: CatalogSkuUsage.cs -->
```csharp
var sku = Sku.Create(" sku-1024 ");
var catalogItem = CatalogItem.Register(
    CatalogItemId.Create("CAT-1024"), sku.Value, "Packing tape").Value;
var originalId = catalogItem.Id;
var codeChanged = catalogItem.ChangeSku(Sku.Create("tape-clear-50").Value);
// catalogItem.Sku.Value is TAPE-CLEAR-50; catalogItem.Id is still CAT-1024.
```

`ChangeSku` accepts a validated value and records `CatalogItemSkuChanged` only when it changes.
Orders and stock continue to reference `CatalogItemId`, so a SKU change does not require updating
those aggregates. If an order must display the exact SKU printed at ordering time, capture it as
an additional line snapshot alongside the catalog item ID.

### Value objects and status

`ValueObject` compares the concrete unproxied type and the components returned by
`GetAtomicValues()`, in order. For a multi-property value object, return exactly the immutable
properties that define equality. `SingleValueObject<TValue>` implements that pattern for one
immutable scalar. The derived type owns its validation and normalization.

`OrderedQuantity.Create(2)` returns a positive quantity. It extends
`ComparableSingleValueObject<TValue>`, which adds ordering between instances of the same
concrete type. The default scalar comparer defines the order, with ordinal comparison for
strings. Choose a scalar whose ordering agrees with its equality. `EmailAddress` is a built-in
`SingleValueObject<string>` for one mailbox. `SupplierEmailAddress` reuses it and applies the
supplier directory's lowercase policy. `Money` combines an amount with a `Currency`.
See [Domain Value Objects](features-domain-valueobjects.md) for the value contracts and the full
set of built-in types.

`PurchaseOrderStatus` assigns stable integer IDs from 1 through 7 for Draft, Submitted, Approved,
Rejected, Partially received, Received, and Cancelled. Keep those IDs stable once stored. Each
declared status also has a `Description` for display. A lookup such as
`PurchaseOrderStatus.GetById(2)` returns the declared instance with that description. See
[Smart Enumerations](common-smart-enumerations.md) for declaration and lookup rules.

<!-- purchasing-source: PurchaseOrderTypes.cs -->
```csharp
public sealed partial class PurchaseOrderStatus : Enumeration
{
    public static readonly PurchaseOrderStatus Draft = new(1, "Draft", "Open for editing.");

    public static readonly PurchaseOrderStatus Submitted = new(2, "Submitted", "Awaiting an approval decision.");

    public static readonly PurchaseOrderStatus Approved = new(3, "Approved", "Ready to receive deliveries.");

    public static readonly PurchaseOrderStatus Rejected = new(4, "Rejected", "Rejected with a reason and available for revision.");

    public static readonly PurchaseOrderStatus PartiallyReceived = new(5, "Partially received", "Some ordered units are still outstanding.");

    public static readonly PurchaseOrderStatus Received = new(6, "Received", "All ordered units have been received.");

    public static readonly PurchaseOrderStatus Cancelled = new(7, "Cancelled", "Closed before any receipt.");

    public string Description { get; private set; }
}

public sealed class OrderedQuantity : ComparableSingleValueObject<int>
{
    private OrderedQuantity(int value) : base(value) { }

    public static Result<OrderedQuantity> Create(int value) => value > 0
        ? Result<OrderedQuantity>.Success(new OrderedQuantity(value))
        : Result<OrderedQuantity>.Failure("Quantity must be positive.");
}

public sealed class SupplierEmailAddress : SingleValueObject<string>
{
    private SupplierEmailAddress(string value) : base(value) { }

    public static Result<SupplierEmailAddress> Create(string input)
    {
        var address = EmailAddress.Create(input?.ToLowerInvariant());
        return address.IsSuccess
            ? Result<SupplierEmailAddress>.Success(new SupplierEmailAddress(address.Value.Value))
            : Result<SupplierEmailAddress>.Failure("Enter a supplier email address.");
    }
}

public sealed record ProposedLine(PurchaseOrderLineId Id, CatalogItemId CatalogItemId, int Units, decimal UnitPriceEur);

public sealed record ReceiptLine(PurchaseOrderLineId LineId, int Units);

[TypedEntityId<Guid>]
public sealed partial class PurchaseOrderLine : Entity<PurchaseOrderLineId>
{
    private PurchaseOrderLine() { }

    internal PurchaseOrderLine(
        PurchaseOrderLineId id, CatalogItemId catalogItemId, OrderedQuantity quantity, decimal unitPriceEur, int position)
    {
        this.Id = id;
        this.CatalogItemId = catalogItemId;
        this.Quantity = quantity;
        this.UnitPriceEur = unitPriceEur;
        this.Position = position;
    }

    public int Position { get; private set; }

    public CatalogItemId CatalogItemId { get; private set; }

    public OrderedQuantity Quantity { get; private set; }

    public decimal UnitPriceEur { get; private set; }

    public int ReceivedUnits { get; private set; }

    public int RemainingUnits => this.Quantity.Value - this.ReceivedUnits;

    internal void Receive(int units) => this.ReceivedUnits += units;
}

public sealed class PurchaseOrderChanged(PurchaseOrderId id, string action) : DomainEventBase
{
    public PurchaseOrderId OrderId { get; } = id;

    public string Action { get; } = action;
}

public sealed class PurchaseOrderReceiptPosted(PurchaseOrderId orderId, PurchaseOrderLineId lineId, int units)
    : DomainEventBase
{
    public PurchaseOrderId OrderId { get; } = orderId;

    public PurchaseOrderLineId LineId { get; } = lineId;

    public int Units { get; } = units;
}
```

### Email addresses

The supplier directory treats local-part casing as insignificant. Its `SupplierEmailAddress`
factory therefore lowercases input before calling the shared `EmailAddress` factory. The shared
type validates one mailbox and preserves local-part case unless a domain policy changes it.
`Supplier.ChangeContactEmail` stores that value on the supplier and records a contact-change
event only when the normalized address changes.
See [Email addresses](features-domain-valueobjects.md#email-addresses) for normalization, supported
syntax, length limits, and equality.

### Delivery and agreed commercial terms

An aggregate reference and a value snapshot answer different questions. `SupplierId` identifies
the supplier to load. `SupplierOffer` records what this order agreed, even if the supplier later
publishes a different offer. The order owns that snapshot and its delivery instructions.
Neither value object has an ID, a repository, or independent mutable children.

`DeliveryDetails` uses the shared types for nonblank text, countries, finite coordinates, a
positive delivery interval, and one mailbox. The interval includes its start and excludes its
end. Country names come from the bundled catalog, while `CountryCode.Value` remains the code.
A coordinate is a location, not proof that the supplied address exists.

`SupplierOffer` adds a rule that the general `Percentage` type cannot assume: discounts on this
order must be between zero and 100 percent. Its invoice rate must start in EUR because the lines
and freight are priced in EUR. `FreightCharge` demonstrates `DecimalValueObject`; the type itself
defines its nonnegative amount and fixed currency. Use `Money` when the currency is variable.

<!-- purchasing-source: PurchaseOrderArrangements.cs -->
```csharp
[JsonFactory(nameof(Address), nameof(Country), nameof(Location), nameof(Window), nameof(Contact))]
public sealed class DeliveryDetails : ValueObject
{
    private DeliveryDetails(NonBlankString address, CountryCode country, GeoCoordinate location, TimeInterval window, EmailAddress contact) =>
        (this.Address, this.Country, this.Location, this.Window, this.Contact) = (address, country, location, window, contact);

    public NonBlankString Address { get; }

    public CountryCode Country { get; }

    public GeoCoordinate Location { get; }

    public TimeInterval Window { get; }

    public EmailAddress Contact { get; }

    public static Result<DeliveryDetails> Create(
        NonBlankString address, CountryCode country, GeoCoordinate location, TimeInterval window, EmailAddress contact) =>
        address is null || country is null || location is null || window is null || contact is null
            ? Result<DeliveryDetails>.Failure("Supply the complete delivery destination, window, and contact.")
            : Result<DeliveryDetails>.Success(new DeliveryDetails(address, country, location, window, contact));

    protected override IEnumerable<object> GetAtomicValues() => [this.Address, this.Country, this.Location, this.Window, this.Contact];

    public override int GetHashCode() => HashCode.Combine(this.Address, this.Country, this.Location, this.Window, this.Contact);
}

public sealed class FreightCharge : DecimalValueObject
{
    private FreightCharge(decimal amount) : base(amount) { }

    public static Result<FreightCharge> Create(decimal amount) => amount < 0m
        ? Result<FreightCharge>.Failure("Freight must be nonnegative.")
        : Result<FreightCharge>.Success(new FreightCharge(amount));
}

[JsonFactory(nameof(Reference), nameof(Document), nameof(Discount), nameof(Freight), nameof(InvoiceRate))]
public sealed class SupplierOffer : ValueObject
{
    private SupplierOffer(NonBlankString reference, WebAddress document, Percentage discount, FreightCharge freight, ExchangeRate invoiceRate) =>
        (this.Reference, this.Document, this.Discount, this.Freight, this.InvoiceRate) = (reference, document, discount, freight, invoiceRate);

    public NonBlankString Reference { get; }

    public WebAddress Document { get; }

    public Percentage Discount { get; }

    public FreightCharge Freight { get; }

    public ExchangeRate InvoiceRate { get; }

    public static Result<SupplierOffer> Create(
        NonBlankString reference, WebAddress document, Percentage discount, FreightCharge freight, ExchangeRate invoiceRate) =>
        reference is null || document is null || discount is null || freight is null || invoiceRate is null ||
        discount.Value is < 0m or > 100m || invoiceRate.FromCurrency != Currency.Euro
            ? Result<SupplierOffer>.Failure("Supply a complete EUR offer with a discount from zero through 100 percent.")
            : Result<SupplierOffer>.Success(new SupplierOffer(reference, document, discount, freight, invoiceRate));

    protected override IEnumerable<object> GetAtomicValues() => [this.Reference, this.Document, this.Discount, this.Freight, this.InvoiceRate];

    public override int GetHashCode() => HashCode.Combine(this.Reference, this.Document, this.Discount, this.Freight, this.InvoiceRate);
}

public sealed partial class PurchaseOrder
{
    public DeliveryDetails Delivery { get; private set; }

    public SupplierOffer Offer { get; private set; }

    public Result<PurchaseOrder> PlanDelivery(DeliveryDetails delivery) =>
        this.Status != PurchaseOrderStatus.Draft || delivery is null
            ? Result<PurchaseOrder>.Failure("A draft and complete delivery details are required.")
            : this.Change().Set(order => order.Delivery, delivery)
                .Register(order => new PurchaseOrderChanged(order.Id, "Delivery planned")).Apply();

    public Result<PurchaseOrder> AcceptOffer(SupplierOffer offer) =>
        this.Status != PurchaseOrderStatus.Draft || offer is null
            ? Result<PurchaseOrder>.Failure("A draft and a complete supplier offer are required.")
            : this.Change().Set(order => order.Offer, offer)
                .Register(order => new PurchaseOrderChanged(order.Id, "Offer accepted")).Apply();
}
```

Both values list every equality component in `GetAtomicValues()`. Replacing a value replaces the
whole immutable object. `PlanDelivery` and `AcceptOffer` belong to the order because the order
owns when these changes are allowed. They accept drafts only and use `Change()` after validation.
Delivery details and offers are optional here; without an offer, pricing uses undiscounted EUR
line totals. A domain that requires a scheduled destination must add that requirement to its
submission rule.

The following model operations use fixed, valid inputs. Factories still return `Result`; check
user-supplied results before reading `Value`.

<!-- purchasing-usage: ModelWalkthrough.cs -->
```csharp
var delivery = DeliveryDetails.Create(
    NonBlankString.Create("42 Example Street").Value,
    CountryCode.Create("de").Value,
    GeoCoordinate.FromDegrees(52.52, 13.405).Value,
    TimeInterval.Create(
        new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero),
        new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero)).Value,
    EmailAddress.Create("Receiving@EXAMPLE.COM").Value);

var offer = SupplierOffer.Create(
    NonBlankString.Create("Q-2048").Value,
    WebAddress.Create("https://supplier.example/quotes/2048").Value,
    Percentage.Create(10m).Value,
    FreightCharge.Create(2.50m).Value,
    ExchangeRate.Create(Currency.Euro, Currency.UsDollar, 1.08m).Value);

var supplierId = SupplierId.Create("SUP-2048");
var order = PurchaseOrder.CreateDraft(PurchaseOrderId.Create(Guid.NewGuid()), supplierId).Value;
var linesChanged = order.ReplaceLines([
    new(PurchaseOrderLineId.Create(Guid.NewGuid()), catalogItem.Id, 2, 12.50m)]);

if (delivery.IsSuccess && offer.IsSuccess && linesChanged.IsSuccess)
{
    var deliveryPlanned = order.PlanDelivery(delivery.Value);
    var offerAccepted = order.AcceptOffer(offer.Value);
    var totalEur = PurchaseOrderPricing.Quote(order);        // 25.00 EUR
    var invoice = PurchaseOrderPricing.QuoteInvoice(order); // 27.00 USD
}
```

Two units cost 25 EUR. A 10-percent discount removes 2.50 EUR, and freight adds 2.50 EUR.
The agreed rate of 1.08 converts the 25 EUR total to 27 USD. The supplier's order limit still
compares the EUR total. Two decimal places and `MidpointRounding.ToEven` are explicit invoice
rounding choices in `QuoteInvoice`, not defaults imposed by `Money` or `ExchangeRate`.

### Use a range of stock levels

The inventory aggregate `Stock` has its own `StockId` and references the product by
`CatalogItemId`. It owns the counted units as a `StockOnHand` value object. Zero is valid for
stock and invalid for an order line. Each quantity type enforces its own rule in its factory.
See [Stock reference](features-domain-aggregates.md#stock-reference) for the aggregate definition.

<!-- purchasing-source: StockOnHand.cs -->
```csharp
public sealed class StockOnHand : ComparableSingleValueObject<int>
{
    private StockOnHand(int value) : base(value) { }

    public static Result<StockOnHand> Create(int value) => value >= 0
        ? Result<StockOnHand>.Success(new StockOnHand(value))
        : Result<StockOnHand>.Failure("Stock on hand must be nonnegative.");
}
```

`InclusiveRange<T>` requires a minimum at or below its maximum. `Contains` includes both bounds,
and `Overlaps` returns true for ranges that share a bound. The reorder band below covers stock
levels from zero through five.

```csharp
var emptyStock = StockOnHand.Create(0).Value;
var reorderPoint = StockOnHand.Create(5).Value;
var reorderBand = InclusiveRange<StockOnHand>.Create(emptyStock, reorderPoint).Value;
var catalogItemId = CatalogItemId.Create("CAT-1024");
var stock = Stock.Register(StockId.Create(Guid.NewGuid()), catalogItemId).Value;
var countRecorded = stock.RecordCount(3);
var shouldReorder = countRecorded.IsSuccess && reorderBand.Contains(stock.OnHand);
```

### Aggregate rules and events

The root validates state transitions and protects receipt balances. `Submit` invokes
`PurchaseOrderCanSubmitRule` itself, so every caller receives the same invariant check. Drafts can replace lines, and
submission requires at least one line. An approver can approve or reject a submitted order.
Rejected orders can return to draft. Orders can be cancelled before receipts begin. Receipts move
an approved order to Partially received or Received depending on the remaining balance.

A one-unit receipt against a two-unit line leaves one unit outstanding and sets the order to
Partially received. Receiving the final unit brings the balance to zero and sets it to Received.

`NonEmptyList<ReceiptLine>` copies the proposed entries in order and requires at least one.
List equality compares the entries in sequence. Use immutable entries to keep that equality
stable. The root checks that every entry refers to a distinct line on the order and fits its
outstanding balance before applying the receipt.

`ReplaceLines` prepares a full replacement collection, checking item IDs, quantities, and
duplicate line IDs before installing it. A rejected proposal leaves the same line objects in the
same order and preserves the recorded events. A successful replacement records a change event. A successful receipt
records the order ID, line ID, and received units for each entry. Apply this preparation pattern for other
multi-step mutations that must leave the aggregate intact on failure.

See [Domain Aggregates](features-domain-aggregates.md) for the root implementation, owned
entities, and the supplier reference.

The following operations continue the arranged order from the previous example. They show the
contextual supplier decision followed by the order's own lifecycle guards:

<!-- purchasing-usage: ReceiptWalkthrough.cs -->
```csharp
var supplier = Supplier.Register(order.SupplierId, "Harbor Supplies", 25m).Value;
var contactChanged = supplier.ChangeContactEmail(" Buyer@Supplier.Example ");
var quote = PurchaseOrderPricing.Quote(order);
var eligible = await DomainPolicies.ApplyAsync(
    new SupplierEligibilityContext(order.SupplierId, supplier.Terms, quote.Value),
    new SupplierEligibilityPolicy());

if (eligible.IsSuccess && order.Submit().IsSuccess && order.Approve().IsSuccess)
{
    var lineId = order.Lines[0].Id;
    var receipt = NonEmptyList<ReceiptLine>.Create([new(lineId, 1)]);
    var firstReceipt = order.Receive(receipt.Value); // one unit remains
    if (firstReceipt.IsSuccess)
    {
        var finalReceipt = order.Receive(lineId, 1); // Received when all lines are complete
    }
}
```

### Pricing, supplier policy, and specifications

`PurchaseOrderPricing` is a plain C# domain service. `Quote` computes the EUR line total,
subtracts any agreed line discount, then adds freight. `QuoteInvoice` converts that total through
the captured rate. Both return `Result<Money>` and perform no I/O.

`SupplierEligibilityPolicy` evaluates the current supplier snapshot and the EUR quote through
`DomainPolicyBase<SupplierEligibilityContext>`. A supplier limit of €25.00 accepts a €25.00
quote exactly at the upper bound. The root still owns the transition to Submitted.

`PurchaseOrdersByStatusSpecification` selects orders in a lifecycle state. It works with
in-memory and EF Core repositories.

<!-- purchasing-source: PurchasingServices.cs -->
```csharp
public sealed record SupplierTerms(SupplierId SupplierId, bool IsActive, InclusiveRange<decimal> OrderLimitsEur);

public static class PurchaseOrderPricing
{
    public static Result<Money> Quote(PurchaseOrder order)
    {
        if (order.Lines.Count == 0)
        {
            return Result<Money>.Failure("Add a line before quoting.");
        }

        try
        {
            var amount = order.Lines.Sum(line => line.Quantity.Value * line.UnitPriceEur);
            if (order.Offer is { } offer)
            {
                amount = offer.Discount.Decrease(amount) + offer.Freight.Amount;
            }

            return Result<Money>.Success(Money.Create(amount, Currency.Euro));
        }
        catch (OverflowException)
        {
            return Result<Money>.Failure("The quoted total is too large.");
        }
    }

    public static Result<Money> QuoteInvoice(PurchaseOrder order)
    {
        var quote = Quote(order);
        return quote.IsFailure || order.Offer is null
            ? quote
            : order.Offer.InvoiceRate.Convert(quote.Value, 2, MidpointRounding.ToEven);
    }
}

public sealed class PurchaseOrderCanSubmitRule(PurchaseOrder order) : RuleBase
{
    public override string Message => "Only a nonempty draft can be submitted.";

    public override Result Execute() => order is { Status: var status, Lines.Count: > 0 } && status == PurchaseOrderStatus.Draft
        ? Result.Success()
        : Result.Failure(this.Message);
}

public sealed record SupplierEligibilityContext(SupplierId SupplierId, SupplierTerms Terms, Money Quote);

public sealed class SupplierEligibilityPolicy : DomainPolicyBase<SupplierEligibilityContext>
{
    public override Task<IResult> ApplyAsync(SupplierEligibilityContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var terms = context.Terms;
        var quote = context.Quote;
        var allowed = terms?.OrderLimitsEur is { } limits && terms.SupplierId == context.SupplierId && terms.IsActive &&
            quote is not null && quote.Currency == Currency.Euro && limits.Contains(quote.Amount);
        return Task.FromResult<IResult>(allowed
            ? Result.Success()
            : Result.Failure("The supplier does not allow this order total."));
    }
}

public sealed class PurchaseOrdersByStatusSpecification(PurchaseOrderStatus status)
    : Specification<PurchaseOrder>(order => order.Status == status);

public sealed class PurchaseOrdersForSupplierSpecification(SupplierId supplierId)
    : Specification<PurchaseOrder>(order => order.SupplierId == supplierId);
```

### Rules, policies, and selection criteria

Use a rule for a named invariant. `PurchaseOrderCanSubmitRule` describes whether this order can
be submitted, and the root calls `Rule.Check` before mutating state. Simple local guards can stay
ordinary C# conditions. `RuleSet` supplies common checks and `Rule.Add(...).Check()` combines them
when a reusable chain helps. See [Rules](features-rules.md) for rule composition and async rules.

Use a policy when a decision needs contextual facts. `SupplierEligibilityPolicy` consumes
supplier terms already loaded by the application. It must remain enabled for all submissions,
including those with missing supplier terms; skipping it would silently accept an invalid order.
`DomainPolicies.ApplyAsync` reports its `IsSuccess`, messages, errors, and policy-specific values.
For several independent policies, choose continue-on-failure or stop-on-failure deliberately.
See [Domain Policies](features-domain-policies.md) for conditional policies and processing modes.

Use a specification for selection. It expresses an executable predicate that a repository can
translate to its query provider. It does not mutate an order, publish an event, or replace the
root's invariant checks.

### Compose specifications

The same criteria can select an approval queue without repeating a predicate:

```csharp
var queue = new PurchaseOrdersByStatusSpecification(PurchaseOrderStatus.Submitted)
    .And(new PurchaseOrdersForSupplierSpecification(supplierId));
var matches = await orders.FindAllAsync(queue, cancellationToken: cancellationToken);
```

`And`, `Or`, and `Not` compose criteria, while `IsSatisfiedBy(order)` evaluates them in memory.
Keep provider-bound expressions translatable. Uniqueness specifications can check whether a
supplier quote reference already exists, but a database uniqueness constraint is still needed
when concurrent writes can race. See [Domain Specifications](features-domain-specifications.md).

### Submit through the requester

`PurchaseOrderSubmitCommand` identifies the draft to submit. Its application handler loads the order
and the supplier it references, quotes the order, and applies `SupplierEligibilityPolicy` to the current terms. It
calls `Submit` on the aggregate and saves the order when the transition succeeds.

<!-- purchasing-source: PurchaseOrderSubmitCommand.cs -->
```csharp
public sealed class PurchaseOrderSubmitCommand(PurchaseOrderId orderId) : RequestBase<Unit>
{
    public PurchaseOrderId OrderId { get; } = orderId;
}

public sealed class PurchaseOrderSubmitCommandHandler(
    IGenericRepository<PurchaseOrder> orders,
    IGenericRepository<Supplier> suppliers)
    : RequestHandlerBase<PurchaseOrderSubmitCommand, Unit>
{
    protected override async Task<Result<Unit>> HandleAsync(
        PurchaseOrderSubmitCommand request, SendOptions options, CancellationToken cancellationToken)
    {
        if (request.OrderId is null || request.OrderId.IsEmpty)
        {
            return Result<Unit>.Failure("Assign a purchase order ID.");
        }

        var order = await orders.FindOneAsync(request.OrderId, cancellationToken: cancellationToken);
        if (order is null)
        {
            return Result<Unit>.Failure("Purchase order was not found.");
        }

        var quote = PurchaseOrderPricing.Quote(order);
        if (quote.IsFailure)
        {
            return quote.Wrap<Unit>();
        }

        var supplier = await suppliers.FindOneAsync(order.SupplierId, cancellationToken: cancellationToken);
        var eligible = await DomainPolicies.ApplyAsync(
            new SupplierEligibilityContext(order.SupplierId, supplier?.Terms, quote.Value),
            new SupplierEligibilityPolicy(), cancellationToken);
        if (eligible.IsFailure)
        {
            return Result<Unit>.Failure().WithMessages(eligible.Messages).WithErrors(eligible.Errors);
        }

        var submitted = order.Submit();
        if (submitted.IsSuccess)
        {
            await orders.UpdateAsync(order, cancellationToken);
        }

        return submitted.ToResult<Unit>();
    }
}
```

Register the order and supplier repositories with dependency injection. Add both handlers to the
DevKit requester and dispatch the command through `IRequester`. The command returns
`Result<Unit>` because submission has no response payload. See
[Requester and Notifier](features-requester-notifier.md) for registration and behaviors.

```csharp
services.AddRequester()
    .AddHandler<PurchaseOrderSubmitCommand, Unit, PurchaseOrderSubmitCommandHandler>()
    .AddHandler<PurchaseOrderFindQuery, IReadOnlyList<PurchaseOrder>, PurchaseOrderFindQueryHandler>();
```

```csharp
var result = await requester.SendAsync(
    new PurchaseOrderSubmitCommand(orderId), cancellationToken: cancellationToken);
```

### Find orders through the requester

`PurchaseOrderFindQuery` takes a status ID. The handler resolves it and applies
`PurchaseOrdersByStatusSpecification` to the order repository. An unknown ID produces a failed
result. A known status with no matching orders returns an empty list.

<!-- purchasing-source: PurchaseOrderFindQuery.cs -->
```csharp
public sealed class PurchaseOrderFindQuery(int statusId) : RequestBase<IReadOnlyList<PurchaseOrder>>
{
    public int StatusId { get; } = statusId;
}

public sealed class PurchaseOrderFindQueryHandler(IGenericRepository<PurchaseOrder> orders)
    : RequestHandlerBase<PurchaseOrderFindQuery, IReadOnlyList<PurchaseOrder>>
{
    protected override async Task<Result<IReadOnlyList<PurchaseOrder>>> HandleAsync(
        PurchaseOrderFindQuery request, SendOptions options, CancellationToken cancellationToken)
    {
        var status = PurchaseOrderStatus.GetById(request.StatusId);
        if (status is null)
        {
            return Result<IReadOnlyList<PurchaseOrder>>.Failure("Unknown purchase order status.");
        }

        var specification = new PurchaseOrdersByStatusSpecification(status);
        var matches = await orders.FindAllAsync(specification, cancellationToken: cancellationToken);
        return Result<IReadOnlyList<PurchaseOrder>>.Success(matches.ToArray());
    }
}
```

```csharp
var drafts = await requester.SendAsync(
    new PurchaseOrderFindQuery(PurchaseOrderStatus.Draft.Id), cancellationToken: cancellationToken);
```

### Persist the aggregate

Keep these mappings in Infrastructure. The context below stores all four aggregate types, while
each aggregate keeps its own identity and repository. Order lines are owned by their order.
Supplier and catalog references are foreign keys with restricted deletion, so deleting a parent
cannot silently remove historical orders or stock records.

The mappings use assigned typed IDs, a unique canonical SKU, scalar conversions for validated
quantities and names, and JSON columns for complete immutable values. JSON reconstruction uses
the declared factories, including the nested percentage, currency, rate, address, and range rules.
Every aggregate's `AuditState` uses the DevKit's owned JSON mapping. The audit behavior and provider
use the mapped `AuditState.Deleted` value directly. The roots need no `ISoftDeletable` interface or
forwarding members. The audit JSON includes deletion metadata without a separate deletion column. None of these
values needs a separate repository.

Line unit prices use `decimal(28,12)`. The conversion guard rejects values outside that storage
contract rather than letting SQL Server round them. Choose a different precision and guard
together if the domain requires it. Commercial values inside the offer JSON retain their full
decimal representation. String identity columns use the usual 450-character key bound.

The order stores each line's `Position` and returns lines in that order. SQL row order does not
supply domain ordering. `AutoInclude` loads the complete owned collection for the aggregate's
receipt invariants. `DomainEvents` is ignored because pending notifications are not stored state.
Owned audit state and converted values load with each root, without extra `Include` calls.

Each aggregate maps its `IConcurrency.ConcurrencyVersion` with `IsConcurrencyToken()` and
`ValueGeneratedNever()`. The provider assigns and replaces this GUID. The order's version also
protects its owned lines, including a receipt that changes balances while status remains
`PartiallyReceived`. Owned lines do not need independent versions.

Select SQL Server, PostgreSQL, or SQLite when configuring the context with `UseSqlServer`,
`UseNpgsql`, or `UseSqlite`. The key, ownership, value conversion, audit JSON, and concurrency
mappings below are shared across these providers. The unit-price conversion guard enforces the
same precision contract even when a provider does not enforce declared precision in its schema.

#### DbContext

<!-- persistence-source: PurchasingDbContext.cs -->
```csharp
public sealed class PurchasingDbContext(DbContextOptions<PurchasingDbContext> options) : DbContext(options)
{
    public DbSet<PurchaseOrder> PurchaseOrders => this.Set<PurchaseOrder>();

    public DbSet<Supplier> Suppliers => this.Set<Supplier>();

    public DbSet<CatalogItem> CatalogItems => this.Set<CatalogItem>();

    public DbSet<Stock> Stocks => this.Set<Stock>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        builder.ApplyConfiguration(new PurchaseOrderConfiguration());
        builder.ApplyConfiguration(new SupplierConfiguration());
        builder.ApplyConfiguration(new CatalogItemConfiguration());
        builder.ApplyConfiguration(new StockConfiguration());
    }
}
```

#### Validated value conversions

<!-- persistence-source: PurchasingValueConversions.cs -->
```csharp
public static class PurchasingValueConversions
{
    private static readonly JsonSerializerOptions JsonOptions = DefaultJsonSerializerOptions.Create();

    public static OrderedQuantity ReadQuantity(int value) => Require(OrderedQuantity.Create(value));

    public static StockOnHand ReadStock(int value) => Require(StockOnHand.Create(value));

    public static Sku ReadSku(string value) => Require(Sku.Create(value));

    public static NonBlankString ReadName(string value) => Require(NonBlankString.Create(value));

    public static SupplierEmailAddress ReadEmail(string value) => Require(SupplierEmailAddress.Create(value));

    public static decimal UnitPrice(decimal value) => value >= 0m && value < 10000000000000000m && decimal.Round(value, 12) == value
        ? value : throw new InvalidOperationException("Unit prices must fit decimal(28,12) without rounding.");

    public static string WriteJson<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);

    public static T ReadJson<T>(string value) => JsonSerializer.Deserialize<T>(value, JsonOptions)
        ?? throw new InvalidOperationException($"A stored {typeof(T).Name} cannot be null.");

    private static T Require<T>(Result<T> result) => result.IsSuccess ? result.Value
        : throw new InvalidOperationException($"Invalid stored {typeof(T).Name}: {string.Join(" ", result.Messages)}");
}
```

#### Order and owned lines

<!-- persistence-source: PurchaseOrderConfiguration.cs -->
```csharp
public sealed class PurchaseOrderConfiguration : IEntityTypeConfiguration<PurchaseOrder>
{
    public void Configure(EntityTypeBuilder<PurchaseOrder> builder)
    {
        builder.ToTable("PurchaseOrders");
        builder.HasKey(order => order.Id);
        builder.Property(order => order.ConcurrencyVersion).IsConcurrencyToken().ValueGeneratedNever();
        builder.Property(order => order.Id).HasConversion(id => id.Value, id => PurchaseOrderId.Create(id)).ValueGeneratedNever();
        builder.Property(order => order.SupplierId).HasConversion(id => id.Value, id => SupplierId.Create(id)).HasMaxLength(450).IsRequired();
        builder.HasOne<Supplier>().WithMany().HasForeignKey(order => order.SupplierId).OnDelete(DeleteBehavior.Restrict);
        builder.Property(order => order.Status).HasConversion(new EnumerationConverter<PurchaseOrderStatus>()).IsRequired();
        builder.Property(order => order.Delivery).HasConversion(
            value => PurchasingValueConversions.WriteJson(value), value => PurchasingValueConversions.ReadJson<DeliveryDetails>(value));
        builder.Property(order => order.Offer).HasConversion(
            value => PurchasingValueConversions.WriteJson(value), value => PurchasingValueConversions.ReadJson<SupplierOffer>(value));
        builder.OwnsOneAuditStateToJson();

        builder.Ignore(order => order.DomainEvents);

        builder.OwnsMany(order => order.Lines, line =>
        {
            line.ToTable("PurchaseOrderLines");
            line.WithOwner().HasForeignKey("PurchaseOrderId");
            line.Property<PurchaseOrderId>("PurchaseOrderId").HasConversion(id => id.Value, id => PurchaseOrderId.Create(id));
            line.HasKey("PurchaseOrderId", nameof(PurchaseOrderLine.Id));
            line.Property(item => item.Id).HasConversion(id => id.Value, id => PurchaseOrderLineId.Create(id)).ValueGeneratedNever();
            line.Property(item => item.CatalogItemId).HasConversion(id => id.Value, id => CatalogItemId.Create(id)).HasMaxLength(450).IsRequired();
            line.HasOne<CatalogItem>().WithMany().HasForeignKey(item => item.CatalogItemId).OnDelete(DeleteBehavior.Restrict);
            line.Property(item => item.Quantity).HasConversion(value => value.Value, value => PurchasingValueConversions.ReadQuantity(value)).IsRequired();
            line.Property(item => item.UnitPriceEur).HasConversion(
                value => PurchasingValueConversions.UnitPrice(value), value => PurchasingValueConversions.UnitPrice(value)).HasPrecision(28, 12);
            line.Property(item => item.Position).IsRequired();
            line.Ignore(item => item.RemainingUnits);
        });
        builder.Navigation(order => order.Lines).HasField("lines").UsePropertyAccessMode(PropertyAccessMode.Field).AutoInclude();
    }
}
```

#### Supplier terms, audit state, and concurrency

<!-- persistence-source: SupplierConfiguration.cs -->
```csharp
public sealed class SupplierConfiguration : IEntityTypeConfiguration<Supplier>
{
    public void Configure(EntityTypeBuilder<Supplier> builder)
    {
        builder.ToTable("Suppliers");
        builder.HasKey(supplier => supplier.Id);
        builder.Property(supplier => supplier.Id).HasConversion(id => id.Value, id => SupplierId.Create(id)).HasMaxLength(450).ValueGeneratedNever();
        builder.Property(supplier => supplier.Name).HasConversion(value => value.Value, value => PurchasingValueConversions.ReadName(value)).IsRequired();
        builder.Property(supplier => supplier.ContactEmail).HasConversion(value => value.Value, value => PurchasingValueConversions.ReadEmail(value));
        builder.Property(supplier => supplier.Terms).HasConversion(
            value => PurchasingValueConversions.WriteJson(value), value => PurchasingValueConversions.ReadJson<SupplierTerms>(value)).IsRequired();
        builder.Property(supplier => supplier.ConcurrencyVersion).IsConcurrencyToken().ValueGeneratedNever();
        builder.OwnsOneAuditStateToJson();

        builder.Ignore(supplier => supplier.DomainEvents);
    }
}
```

#### Catalog identity and unique SKU

<!-- persistence-source: CatalogItemConfiguration.cs -->
```csharp
public sealed class CatalogItemConfiguration : IEntityTypeConfiguration<CatalogItem>
{
    public void Configure(EntityTypeBuilder<CatalogItem> builder)
    {
        builder.ToTable("CatalogItems");
        builder.HasKey(item => item.Id);
        builder.Property(item => item.ConcurrencyVersion).IsConcurrencyToken().ValueGeneratedNever();
        builder.Property(item => item.Id).HasConversion(id => id.Value, id => CatalogItemId.Create(id)).HasMaxLength(450).ValueGeneratedNever();
        builder.Property(item => item.Sku).HasConversion(value => value.Value, value => PurchasingValueConversions.ReadSku(value)).HasMaxLength(32).IsUnicode(false).IsRequired();
        builder.HasIndex(item => item.Sku).IsUnique();
        builder.Property(item => item.Name).IsRequired();
        builder.OwnsOneAuditStateToJson();

        builder.Ignore(item => item.DomainEvents);
    }
}
```

#### Inventory references and counts

<!-- persistence-source: StockConfiguration.cs -->
```csharp
public sealed class StockConfiguration : IEntityTypeConfiguration<Stock>
{
    public void Configure(EntityTypeBuilder<Stock> builder)
    {
        builder.ToTable("Stocks");
        builder.HasKey(stock => stock.Id);
        builder.Property(stock => stock.ConcurrencyVersion).IsConcurrencyToken().ValueGeneratedNever();
        builder.Property(stock => stock.Id).HasConversion(id => id.Value, id => StockId.Create(id)).ValueGeneratedNever();
        builder.Property(stock => stock.CatalogItemId).HasConversion(id => id.Value, id => CatalogItemId.Create(id)).HasMaxLength(450).IsRequired();
        builder.HasOne<CatalogItem>().WithMany().HasForeignKey(stock => stock.CatalogItemId).OnDelete(DeleteBehavior.Restrict);
        builder.Property(stock => stock.OnHand).HasConversion(value => value.Value, value => PurchasingValueConversions.ReadStock(value)).IsRequired();
        builder.OwnsOneAuditStateToJson();

        builder.Ignore(stock => stock.DomainEvents);
    }
}
```

#### Repository CRUD

Configure the chosen provider on `PurchasingDbContext`, and apply the same context lifetime to each
repository participating in a use case. Persist the supplier and catalog item before inserting
an order or stock record that references them.

```csharp
var options = new DbContextOptionsBuilder<PurchasingDbContext>()
    .UseSqlServer(connectionString).Options;
await using var context = new PurchasingDbContext(options);
IGenericRepository<PurchaseOrder> orders = new RepositoryAuditStateBehavior<PurchaseOrder>(
    loggerFactory,
    new EntityFrameworkGenericRepository<PurchaseOrder>(
        settings => settings.DbContext(context).LoggerFactory(loggerFactory).GenericMergeStrategy()),
    new RepositoryAuditStateBehaviorOptions { SoftDeleteEnabled = true },
    currentUserAccessor);

var draft = PurchaseOrder.CreateDraft(PurchaseOrderId.Create(Guid.NewGuid()), supplierId).Value;
await orders.InsertAsync(draft, cancellationToken);
var loaded = await orders.FindOneAsync(draft.Id, cancellationToken: cancellationToken);
var changed = loaded.PlanDelivery(delivery.Value);
if (changed.IsSuccess)
{
    await orders.UpdateAsync(loaded, cancellationToken);
}

await orders.DeleteAsync(loaded, cancellationToken);
```

`GenericMergeStrategy` reconciles a detached aggregate with its stored owned graph. This matters
when replacing lines removes old IDs and adds newly assigned IDs. Without a graph merge, attaching
a detached collection does not by itself establish which owned rows must be inserted or deleted.
Use a fresh context to read persisted state and confirm that the aggregate can continue its
business operations after reconstruction. Repositories handle expected write failures according
to their configured result or exception contract; application code decides how to present them.

Wrap each aggregate repository in `RepositoryAuditStateBehavior` with soft deletion enabled.
The behavior populates creation and update metadata, marks `AuditState` during `DeleteAsync`,
and excludes deleted roots from ordinary reads. The current-user accessor supplies the audit
identity. The same configuration applies to every root:

```csharp
IGenericRepository<CatalogItem> catalogItems = new RepositoryAuditStateBehavior<CatalogItem>(
    loggerFactory,
    new EntityFrameworkGenericRepository<CatalogItem>(
        settings => settings.DbContext(context).LoggerFactory(loggerFactory).GenericMergeStrategy()),
    new RepositoryAuditStateBehaviorOptions { SoftDeleteEnabled = true },
    currentUserAccessor);

await catalogItems.DeleteAsync(catalogItemId, cancellationToken);
```

Configure the same behavior for `PurchaseOrder`, `Stock`, and `Supplier`. The rows and owned order
lines remain available for historical references, and the audit JSON retains the deletion user
and timestamp. Soft deletion preserves the order's lifecycle status and receipt balances.

#### ActiveEntity persistence

An ActiveEntity version uses `ActiveEntity<TEntity, TId>` for its roots and exposes the same typed
IDs, values, fields, invariants, and owned lines. Every root implements `IAuditable` and
`IConcurrency`, owns its `AuditState`, and exposes `ConcurrencyVersion`.
Use ActiveEntity's native `RegisterDomainEvent` API for
business facts. When using `Change()`, queue native event registration with `OnChanged`.

Apply the same column, key, conversion, ownership, and precision mappings to the corresponding
ActiveEntity types. For example, `ActivePurchaseOrderConfiguration` maps `ActivePurchaseOrder`
and references `ActiveSupplier` and `ActiveCatalogItem`. Its line and value types retain the same
contracts. A separate `ActivePurchasingDbContext` applies those configurations.

The persistence calls then operate on the entity itself:

```csharp
var activeContext = new ActiveEntityContext<ActivePurchaseOrder, PurchaseOrderId>(
    new EntityFrameworkActiveEntityProvider<ActivePurchaseOrder, PurchaseOrderId, ActivePurchasingDbContext>(
        context, settings => settings.GenericMergeStrategy()),
    [new ActiveEntityAuditStateBehavior<ActivePurchaseOrder>(new ActiveEntityAuditStateBehaviorOptions
    {
        AuditUserIdentity = currentUserAccessor.UserName,
        SoftDeleteEnabled = true
    })]);

var inserted = await order.InsertAsync(activeContext, cancellationToken);
var loaded = await ActivePurchaseOrder.FindOneAsync(activeContext, order.Id,
    cancellationToken: cancellationToken);
if (loaded.IsSuccess)
{
    var changed = loaded.Value.PlanDelivery(delivery.Value);
    if (changed.IsSuccess)
    {
        var updated = await loaded.Value.UpdateAsync(activeContext, cancellationToken);
    }

    var deleted = await loaded.Value.DeleteAsync(activeContext, cancellationToken);
}
```

ActiveEntity methods return `Result` values. Check writes and reads before continuing. Use a
context scoped to one unit of work, or resolve the provider and behaviors from the same DI scope.
Configure `ActiveEntityAuditStateBehavior` with soft deletion enabled for every root.
All ActiveEntity roots use `IAuditable` as their deletion-related interface. The provider filters
through the mapped `AuditState.Deleted` value without requiring a second marker or forwarding property.
Configure `ActiveEntityAuditStateBehavior` to supply the audit user:

```csharp
var catalogContext = new ActiveEntityContext<ActiveCatalogItem, CatalogItemId>(
    new EntityFrameworkActiveEntityProvider<ActiveCatalogItem, CatalogItemId, ActivePurchasingDbContext>(
        context, settings => settings.GenericMergeStrategy()),
    [new ActiveEntityAuditStateBehavior<ActiveCatalogItem>(new ActiveEntityAuditStateBehaviorOptions
    {
        AuditUserIdentity = currentUserAccessor.UserName,
        SoftDeleteEnabled = true
    })]);

var retired = await ActiveCatalogItem.DeleteAsync(catalogContext, catalogItemId,
    cancellationToken: cancellationToken);
```

Use the corresponding behavior for all four roots. They retain their rows and audit deletion
metadata while ordinary ActiveEntity reads hide them. The enabled audit behavior selects retention;
`IAuditable` supplies the state that the provider persists and filters.
See [ActiveEntity](features-domain-activeentity.md) for registration, behaviors, and transactions.

Repository behaviors or an outbox publish the facts recorded by the aggregates. See
[Domain Repositories](features-domain-repositories.md) for provider registration,
[Domain Specifications](features-domain-specifications.md) for selection criteria, and
[Domain Events](features-domain-events.md) for publishing recorded events.

### React to recorded facts

A receipt event describes a fact that has already passed aggregate validation. Recording it in
`DomainEvents` does not publish it. The application persists the order, and the configured
repository behavior or outbox dispatches the recorded events to handlers.

The handler below belongs to Application. It forwards receipt facts to an application port.
Infrastructure implements the journal and deduplicates entries by `EventId` so retrying the same
event does not count units twice. Keep database and message transport details out of the order.

<!-- purchasing-source: PurchaseOrderReceiptPostedHandler.cs -->
```csharp
public interface IReceiptJournal
{
    Task RecordAsync(Guid eventId, PurchaseOrderId orderId, PurchaseOrderLineId lineId, int units, CancellationToken cancellationToken);
}

public sealed class PurchaseOrderReceiptPostedHandler(ILoggerFactory loggerFactory, IReceiptJournal journal)
    : DomainEventHandlerBase<PurchaseOrderReceiptPosted>(loggerFactory)
{
    public override bool CanHandle(PurchaseOrderReceiptPosted notification) => notification is not null;

    public override Task Process(PurchaseOrderReceiptPosted notification, CancellationToken cancellationToken) =>
        journal.RecordAsync(notification.EventId, notification.OrderId, notification.LineId, notification.Units, cancellationToken);
}
```

Updating inventory is a separate consistency boundary. A receiving workflow resolves the catalog
item from the order line and invokes the stock aggregate through its owning use case. It does
not let the order mutate `Stock` directly. Across module boundaries, publish the receiving facts
through an integration contract and let Inventory update its own model. An outbox makes that
handoff durable; it does not make both aggregates one transaction.

See [Domain Events](features-domain-events.md) for publishers, handlers, and outbox options.

### Fluent changes and history

`Supplier.ChangeLimit`, `PurchaseOrder.PlanDelivery`, and `PurchaseOrder.AcceptOffer` show
`Change().Set(...).Register(...).Apply()`. An equal replacement produces no change event. A real
change records the event and a pending `EntityChangeSet` describing the property changes.

Validate a complete proposed value before entering the change chain. Operations execute in
declaration order. A failure in a later operation does not undo an earlier mutation. The order's
`ReplaceLines` and `Receive` therefore prepare every change before applying any of them.
See [Domain Aggregates](features-domain-aggregates.md#declaration-order-execution).

```csharp
var supplier = Supplier.Register(SupplierId.Create("SUP-2048"), "Harbor Supplies", 25m).Value;
var changed = supplier.ChangeLimit(100m);
var pending = EntityChangeHistoryAccessor.GetPendingChangeSets(supplier);
```

A pending change set is an in-memory description. Persisted [Change History](features-domain-change-history.md)
requires repository configuration and an appropriate capture strategy. Change history answers
which stored values changed; domain events answer which business fact occurred.

### Audit state and concurrent edits

All four roots derive from `AuditableAggregateRoot<TId>`, which implements `IAuditable` and adds
`AuditState` while retaining event registration. Each root also implements `IConcurrency`.
Use `AuditableEntity<TId>`
for an owned entity that needs the same metadata. Audit state records who created, updated,
deactivated, or deleted a record. It does not replace `PurchaseOrderStatus` or business events.

All four aggregate roots implement `IConcurrency` and expose `ConcurrencyVersion`. Each token
protects one aggregate against stale updates: order receipts, supplier terms, catalog changes,
or physical stock counts. The order's token covers its owned lines even when its status does not
change. Every root's audit deletion uses the same concurrency check as its updates.

For EF Core, map the token with `IsConcurrencyToken().ValueGeneratedNever()`. The configured
repository or ActiveEntity provider assigns the initial GUID and replaces it on a successful
update, while checking the caller's original version. A stale repository write throws
`DbUpdateConcurrencyException`; an ActiveEntity write returns a failed result with
`ConcurrencyError`. Reload the aggregate and reassess the operation before retrying it.
Audit and concurrency interfaces alone do not configure a provider or enforce this contract.
See [repository concurrency support](features-domain-repositories.md#concurrency-overview).

### Soft-delete aggregates

Every root stores deletion state and metadata in `AuditState`. Both persistence variants enable
audit soft deletion explicitly. Deleting an order retains its lines and receipt balances; deleting stock retains
its last count. Retiring a catalog item or supplier preserves the identities referenced by
historical orders. A new-order selection must exclude deleted items and suppliers. Existing
orders retain their agreed line values and aggregate references.

```csharp
var activeItems = new Specification<CatalogItem>(item => item.AuditState.Deleted != true);
var selectableItems = await catalogItems.FindAllAsync(activeItems, cancellationToken: cancellationToken);
```

Configure `RepositoryAuditStateBehavior` as shown in [Persist the aggregate](#persist-the-aggregate).

Use ordinary `UpdateAsync` and `DeleteAsync` operations for these audited aggregates. The audit
behaviors reject provider-native set updates and soft-delete set operations before persistence,
because those operations bypass the audit changes made for each entity.
The interfaces alone do not configure query filtering or forbid new references. The application
must verify that a selected catalog item and supplier are usable when adding them to a new order.

Restoration is an explicit update. Obtain the retained aggregate through an authorized administrative
read, call `AuditState.SetUndeleted()`, and save through the regular repository or ActiveEntity
`UpdateAsync`. Keep its concurrency version so a stale restore cannot overwrite a newer decision.
Restoring clears deletion metadata and preserves the aggregate's original creation metadata.

### Choose the appropriate variant

The model above demonstrates each tactical responsibility. The toolkit also provides overlapping
APIs and alternative persistence styles. Choose them for their semantics:

- `ComparableValueObject` supports ordering over several comparable components. Delivery details
  need equality, so they use `ValueObject`; quantities need ordering and use
  `ComparableSingleValueObject<T>`. `DecimalValueObject` remains useful for existing amount-based
  types such as `FreightCharge`. See [Domain Value Objects](features-domain-valueobjects.md).
- `Enumeration<TValue>` and `Enumeration<TId, TValue>` support different payload and ID types.
  The order status needs integer IDs and string labels, so it uses `Enumeration`.
  `EnumerationValueObject` variants remain available for existing fixed value-object sets.
  See [Smart Enumerations](common-smart-enumerations.md) and
  [existing enumeration values](features-domain-valueobjects.md#existing-enumeration-value-objects).
- `EntityRecord<TId>` offers a record-based entity shape. The mutable order and its children use
  class-based entities to expose controlled state-changing operations. Handwritten
  `EntityId<T>`, `GuidTypedId`, `IntTypedId`, `LongTypedId`, `StringTypedId`, and legacy
  `AggregateRootId<T>` are identity alternatives; the model uses generated typed IDs.
  See [Strongly Typed Entity IDs](features-domain-typedids.md).
- `IGenericReadOnlyRepository<T>` is sufficient for a query-only consumer. Repository find options,
  includes, paging, and query builders extend selection and loading without changing aggregate
  rules. See [Domain Repositories](features-domain-repositories.md).
- [ActiveEntity](features-domain-activeentity.md) is an alternative for CRUD-focused catalog
  maintenance. It couples entity operations to configured providers. The order model uses
  repository orchestration to keep persistence outside its business operations.
- [Event Sourcing](features-event-sourcing.md) could persist the order as a stream of business
  transitions and rebuild its state by replay. This model persists current state and records
  events for downstream reactions. Adding an event to `DomainEvents` does not make an aggregate
  event-sourced.

The domain service and factory roles are ordinary C# types and methods. They do not need a
framework base class. The same applies to the receipt journal's application port. Reuse the
DevKit where it supplies a contract; keep the business vocabulary in the model's own types.
