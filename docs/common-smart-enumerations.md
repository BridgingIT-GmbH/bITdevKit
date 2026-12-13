<img class="bdk-doc-icon" src="assets/features/enumerations.svg" width="32" height="32" alt="" align="right">

# Smart Enumerations

> Model a fixed set of domain values as named instances with stable IDs.

[TOC]

## Overview

A smart enumeration gives each member an ID, a value, and room for metadata or behavior. Use one
when a fixed set of choices carries information such as a delivery method's lead time or a
purchase order's status. DevKit supplies the base classes in `BridgingIT.DevKit.Common.Abstractions`
under the `BridgingIT.DevKit.Common` namespace.
The [delivery-method example](#metadata-and-behavior) combines lead-time and pricing metadata
with behavior that calculates an arrival date and shipping fee.

## Define members

Choose a base that matches the types of the ID and value.

| Base | ID | Value |
| --- | --- | --- |
| `Enumeration` | `int` | `string` |
| `Enumeration<TValue>` | `int` | `TValue` |
| `Enumeration<TId, TValue>` | `TId`, which implements `IComparable` | `TValue` |

<!-- enumeration-source: EnumerationTypes.cs -->
```csharp
public sealed class OrderStatus : Enumeration
{
    public static readonly OrderStatus Draft = new(1, "Draft");
    public static readonly OrderStatus Submitted = new(2, "Submitted");

    private OrderStatus() { }

    private OrderStatus(int id, string value) : base(id, value) { }
}

public sealed class ApprovalLimit : Enumeration<decimal>
{
    public static readonly ApprovalLimit Standard = new(1, 100m);

    private ApprovalLimit() { }

    private ApprovalLimit(int id, decimal value) : base(id, value) { }
}

public sealed class ReceivingLane : Enumeration<string, string>
{
    public static readonly ReceivingLane Bulk = new("bulk", "Bulk");

    private ReceivingLane() { }

    private ReceivingLane(string id, string value) : base(id, value) { }
}
```

Declare members as public static fields on the concrete type. Prefer `readonly` fields and
keep IDs stable once they enter storage or a wire format. Discovery skips null slots and
unrelated field values. It includes aliases to the same instance and preserves discovery order.

Distinct instances with the same ID cause `InvalidOperationException`. Lookup validates the full
declaration even when the requested match appears before the conflicting fields. Materialize
`GetAll<TEnumeration>().ToArray()` to check the declaration in a test or during startup.

## Metadata and behavior

A supplier offers Standard and Express delivery. Each method carries a lead time, a base fee,
and a price per kilogram. Its methods use that metadata to calculate a shipping quote and an
estimated arrival date. In this simplified policy, lead times are calendar days.

This partial class uses `BridgingIT.DevKit.Domain.CodeGen` to generate its private constructors
and lookup helpers. Each field supplies the metadata after its ID and display value.

<!-- enumeration-source: DeliveryMethod.cs -->
```csharp
public sealed partial class DeliveryMethod : Enumeration
{
    public static readonly DeliveryMethod Standard = new(1, "Standard", 3, 4m, 1m);

    public static readonly DeliveryMethod Express = new(2, "Express", 1, 10m, 3m);

    public int LeadTimeDays { get; private set; }

    public decimal BaseFeeEur { get; private set; }

    public decimal PricePerKilogramEur { get; private set; }

    public decimal Quote(decimal weightKg)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(weightKg);
        return this.BaseFeeEur + (weightKg * this.PricePerKilogramEur);
    }

    public DateOnly EstimateArrival(DateOnly dispatchedOn) => dispatchedOn.AddDays(this.LeadTimeDays);
}
```

Resolve the chosen delivery method and ask it to perform those calculations.

<!-- enumeration-source: DeliveryMethodUsage.cs -->
```csharp
var dispatchedOn = new DateOnly(2026, 12, 9);
var delivery = Enumeration.FromId<DeliveryMethod>(2);
var shippingFee = delivery.Quote(2m); // 16 EUR
var expectedArrival = delivery.EstimateArrival(dispatchedOn); // 2026-12-10
var standardFee = DeliveryMethod.Standard.Quote(2m); // 6 EUR
```

For Express, the quote is €10 plus two kilograms at €3 each. Standard uses its own rates to
quote €6 for the same shipment. Both members share the calculation, while their metadata
defines the outcome. Callers use the selected member's behavior without duplicating its rates
or switching on its ID.

## Look up members

<!-- enumeration-source: EnumerationLookups.cs -->
```csharp
var status = Enumeration.FromValue<OrderStatus>("submitted");
var limit = Enumeration<decimal>.FromId<ApprovalLimit>(1);
var lane = Enumeration<string, string>.FromId<ReceivingLane>("bulk");

var found = Enumeration.TryFromId<OrderStatus>(99, out var missing);
var statuses = Enumeration.GetAll<OrderStatus>().ToArray();
```

- `FromId` and `FromValue` throw `InvalidOperationException` on a miss. `TryFromId` and `TryFromValue`
  return `false` and the default output. Both method families validate the declaration.
- String IDs compare ordinally. `Enumeration.FromValue` matches strings ordinally ignoring case.
  The generic bases use the value type's default equality comparer. A value lookup returns the
  first matching member.
- In-memory lookup can resolve a member with a null reference ID. A null value formats as an empty
  string through `ToString()`.

## Equality and ordering

Default equality and hashing use the concrete runtime type and ID. `CompareTo` orders members
within a concrete type and throws `ArgumentException` when the types differ. A member compares
greater than `null`. String IDs use ordinal ordering. Custom IDs need consistent equality, hashing,
and ordering.

## Generated helpers

The generator in `BridgingIT.DevKit.Domain.CodeGen` supports top-level, non-generic partial
classes that derive directly from `Enumeration`. It emits private constructors, `GetAll()`,
`GetById(int)`, and implicit conversions from `int` and `string`. Extra constructor parameters
come from eligible instance auto-properties in declaration order. The generator reuses compatible
handwritten members and reports `BDKENUM001` for nested, generic, and file-local targets.

Omitting an extra constructor argument preserves the property's initializer. Constant defaults
also permit explicit zero, `false`, or empty-string overrides. For runtime initializers such as
arrays or dates, an omitted or `null` argument retains the initialized value.

The [delivery-method example](#metadata-and-behavior) uses the generated constructor to assign
its three metadata properties. Its calculation methods are handwritten domain behavior.

`GetById(int)` and the integer conversion return the declared member or `null` on a miss.
The generated string conversion uses ordinal case-sensitive value matching and returns `null`
on a miss. For example, `DeliveryMethod? method = "Express"` resolves `Express`.

## Store and serialize members

Store the ID when the record or wire format needs to identify a declared member. Use a non-null
ID for persistence and scalar JSON.

In EF Core, `EnumerationConverter<TEnumeration>` maps an integer ID to the declared member.
Use `EnumerationConverter<TValue, TEnumeration>` for the single-generic base or
`EnumerationConverter<TId, TValue, TEnumeration>` for the fully generic base.

```csharp
builder.Property(order => order.Status)
    .HasConversion(new EnumerationConverter<OrderStatus>())
    .IsRequired();
```

The default JSON options use an object shape. Give additional metadata properties a private
setter so the object resolver can restore them. The generated parameterless constructor alone
cannot hydrate a getter-only metadata property.
Handwritten declarations in this guide include a private parameterless constructor for the
object resolver. The generator supplies it for generated declarations.

Register an `EnumerationJsonConverter` when the
wire format calls for a scalar ID that resolves to the declared member. See
[Common Serialization](common-serialization.md#smart-enumerations) for registration, nulls,
collection shapes, and unknown IDs.

See [Domain Model](features-domain.md#model-the-domain) for `PurchaseOrderStatus` within
an aggregate, including its transitions and persistence mapping.
