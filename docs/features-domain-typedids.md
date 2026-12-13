<img class="bdk-doc-icon" src="assets/features/typed-ids.svg" width="32" height="32" alt="" align="right">

# Strongly Typed Entity IDs

> Give each entity its own identifier type and store its underlying value.

[TOC]

## Overview

A purchase order and its lines can both use GUIDs for identity. `PurchaseOrderId` and
`PurchaseOrderLineId` let the compiler distinguish the identifiers in method signatures, while
both retain `Guid` as their storage type. Each generated ID derives from `EntityId<TId>` and uses
value-object equality based on its concrete type and backing value.

## Generate an ID type

`BridgingIT.DevKit.Domain.CodeGen` generates the ID during compilation. Apply
`[TypedEntityId<T>]` to an entity or aggregate and use the generated ID in its base type.
The generator adds the `Id` suffix to the annotated type name and keeps its namespace.
The attribute and `EntityId<TId>` are in `BridgingIT.DevKit.Domain.Model`.

```csharp
[TypedEntityId<Guid>]
public sealed partial class PurchaseOrder : AggregateRoot<PurchaseOrderId>
{
    // Aggregate state and behavior
}
```

To declare an ID separately from its entity, use a top-level partial class whose name ends in `Id`.
The generator adds the implementation to that class. An order line and a stock record use
this ID to reference a catalog item. Its string value is a stable internal key such as `CAT-1024`.
The item's `Sku` is a separate validated business code and can change without changing this ID.

<!-- typed-id-source: CatalogItemId.cs -->
```csharp
[TypedEntityId<string>]
public partial class CatalogItemId;
```

## Create and use typed IDs

`Create(value)` wraps a supplied value. Only a GUID-backed ID supports parameterless `Create()`
to generate a value. The generated parameterless factory on other backings throws
`NotImplementedException`. Assign those values with `Create(value)`.

The generated ID exposes `Value`, implicit conversions to and from the backing type, and
`IsEmpty`. `Create(string)` parses GUID and numeric IDs or accepts a nonempty string for a
string-backed ID. Validate business rules on identity in the entity's factory. For example,
`PurchaseOrder.CreateDraft` rejects an empty order ID.

<!-- typed-id-source: TypedIdUsage.cs -->
```csharp
PurchaseOrderId orderId = PurchaseOrderId.Create(Guid.NewGuid());
var supplierId = SupplierId.Create("SUP-2048");
var draft = PurchaseOrder.CreateDraft(orderId, supplierId);

PurchaseOrderLineId lineId = Guid.NewGuid();
Guid storedLineId = lineId;
var catalogItemId = CatalogItemId.Create("CAT-1024");
var catalogItem = CatalogItem.Register(catalogItemId, Sku.Create("SKU-1024").Value, "Packing tape").Value;
var line = new ProposedLine(lineId, catalogItem.Id, 2, 12.50m);

var stockId = StockId.Create(Guid.NewGuid());
var stock = Stock.Register(stockId, catalogItem.Id);
```

The first parameter of `PurchaseOrder.CreateDraft` accepts `PurchaseOrderId`. Passing `lineId`
in that position causes a compile-time type error.

## Store and serialize typed IDs

The generated System.Text.Json converter writes the backing value as a scalar.

| Backing type | JSON shape | `IsEmpty` condition |
| --- | --- | --- |
| `Guid` | String | `Guid.Empty` |
| `int`, `long` | Number | Zero |
| `string` | String | Null or empty |

In EF Core, map the backing value to the column and reconstruct the ID when reading.
`ValueGeneratedNever()` tells EF Core that the IDs are assigned before persistence.
The purchase order and line IDs form the owned line's composite key.

```csharp
var order = builder.Entity<PurchaseOrder>();
order.Property(entity => entity.Id)
    .HasConversion(id => id.Value, id => PurchaseOrderId.Create(id))
    .ValueGeneratedNever();

order.OwnsMany(entity => entity.Lines, line =>
{
    line.WithOwner().HasForeignKey("PurchaseOrderId");
    line.HasKey("PurchaseOrderId", nameof(PurchaseOrderLine.Id));
    line.Property(entity => entity.Id)
        .HasConversion(id => id.Value, id => PurchaseOrderLineId.Create(id))
        .ValueGeneratedNever();
});
```

See the [purchase-order domain model](features-domain.md#model-the-domain) for the aggregate
and line definitions and [Common Serialization](common-serialization.md) for serializer options.
