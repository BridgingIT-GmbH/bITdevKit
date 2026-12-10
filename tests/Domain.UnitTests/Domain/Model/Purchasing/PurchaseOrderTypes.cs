// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Fictional.Purchasing;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using Fictional.Catalog;

/// <summary>Names the persisted lifecycle values used by purchasing.</summary>
/// <example><code>var state = PurchaseOrderStatus.GetById(3);</code></example>
public sealed partial class PurchaseOrderStatus : Enumeration
{
    /// <summary>Open for editing.</summary>
    public static readonly PurchaseOrderStatus Draft = new(1, "Draft", "Open for editing.");

    /// <summary>Awaiting an approval decision.</summary>
    public static readonly PurchaseOrderStatus Submitted = new(2, "Submitted", "Awaiting an approval decision.");

    /// <summary>Approved for receipt.</summary>
    public static readonly PurchaseOrderStatus Approved = new(3, "Approved", "Ready to receive deliveries.");

    /// <summary>Rejected with a reason.</summary>
    public static readonly PurchaseOrderStatus Rejected = new(4, "Rejected", "Rejected with a reason and available for revision.");

    /// <summary>Received in part.</summary>
    public static readonly PurchaseOrderStatus PartiallyReceived = new(5, "Partially received", "Some ordered units are still outstanding.");

    /// <summary>Received in full.</summary>
    public static readonly PurchaseOrderStatus Received = new(6, "Received", "All ordered units have been received.");

    /// <summary>Closed before any receipt.</summary>
    public static readonly PurchaseOrderStatus Cancelled = new(7, "Cancelled", "Closed before any receipt.");

    /// <summary>Gets the display text that explains this stage of the order lifecycle.</summary>
    /// <example><code>var description = PurchaseOrderStatus.Submitted.Description;</code></example>
    public string Description { get; private set; }
}

/// <summary>Represents a positive quantity of units.</summary>
/// <example><code>var quantity = OrderedQuantity.Create(2);</code></example>
public sealed class OrderedQuantity : ComparableSingleValueObject<int>
{
    private OrderedQuantity(int value) : base(value) { }

    /// <summary>Creates a quantity if the input is positive.</summary>
    /// <example><code>OrderedQuantity.Create(2).Value.Value</code></example>
    public static Result<OrderedQuantity> Create(int value) => value > 0
        ? Result<OrderedQuantity>.Success(new OrderedQuantity(value))
        : Result<OrderedQuantity>.Failure("Quantity must be positive.");
}

/// <summary>Represents the normalized email address used by the supplier directory.</summary>
/// <example><code>var address = SupplierEmailAddress.Create(" Buyer@Supplier.Example ");</code></example>
public sealed class SupplierEmailAddress : SingleValueObject<string>
{
    private SupplierEmailAddress(string value) : base(value) { }

    /// <summary>Trims and lowercases an address with a local part and a domain.</summary>
    /// <example><code>SupplierEmailAddress.Create(" Buyer@Supplier.Example ").Value.Value</code></example>
    public static Result<SupplierEmailAddress> Create(string input)
    {
        var address = EmailAddress.Create(input?.ToLowerInvariant());
        return address.IsSuccess
            ? Result<SupplierEmailAddress>.Success(new SupplierEmailAddress(address.Value.Value))
            : Result<SupplierEmailAddress>.Failure("Enter a supplier email address.");
    }
}

/// <summary>A proposed order line submitted by the caller.</summary>
/// <param name="Id">The line identity within the order.</param>
/// <param name="CatalogItemId">The identity of the catalog item to order.</param>
/// <param name="Units">The quantity to order.</param>
/// <param name="UnitPriceEur">The agreed EUR price per unit.</param>
/// <example><code>var line = new ProposedLine(lineId, itemId, 2, 12.50m);</code></example>
public sealed record ProposedLine(PurchaseOrderLineId Id, CatalogItemId CatalogItemId, int Units, decimal UnitPriceEur);

/// <summary>Proposes a quantity to receive against one purchase-order line.</summary>
/// <example><code>var entry = new ReceiptLine(lineId, 2);</code></example>
public sealed record ReceiptLine(PurchaseOrderLineId LineId, int Units);

/// <summary>Tracks the quantity and receipt balance of an order line.</summary>
/// <example><code>var remaining = order.Lines[0].RemainingUnits;</code></example>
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

    /// <summary>Gets the line's zero-based position in the order.</summary>
    /// <example><code>var position = line.Position;</code></example>
    public int Position { get; private set; }

    /// <summary>Identifies the separate catalog item aggregate for this line.</summary>
    /// <example><code>var itemId = line.CatalogItemId.Value;</code></example>
    public CatalogItemId CatalogItemId { get; private set; }

    /// <summary>Gets the quantity ordered.</summary>
    /// <example><code>var ordered = line.Quantity.Value;</code></example>
    public OrderedQuantity Quantity { get; private set; }

    /// <summary>Gets the EUR price per unit.</summary>
    /// <example><code>var unitPrice = line.UnitPriceEur;</code></example>
    public decimal UnitPriceEur { get; private set; }

    /// <summary>Gets the total number of units received.</summary>
    /// <example><code>var received = line.ReceivedUnits;</code></example>
    public int ReceivedUnits { get; private set; }

    /// <summary>Gets the number of units still to be received.</summary>
    /// <example><code>if (line.RemainingUnits == 0) { /* line complete */ }</code></example>
    public int RemainingUnits => this.Quantity.Value - this.ReceivedUnits;

    internal void Receive(int units) => this.ReceivedUnits += units;
}

/// <summary>Records a purchase order lifecycle or line change.</summary>
/// <example><code>var changes = order.DomainEvents.GetAll().OfType&lt;PurchaseOrderChanged&gt;();</code></example>
public sealed class PurchaseOrderChanged(PurchaseOrderId id, string action) : DomainEventBase
{
    /// <summary>Gets the order identifier.</summary>
    /// <example><code>var id = change.OrderId;</code></example>
    public PurchaseOrderId OrderId { get; } = id;

    /// <summary>Gets the action recorded on the order.</summary>
    /// <example><code>var action = change.Action;</code></example>
    public string Action { get; } = action;
}

/// <summary>Records the quantity received against one order line.</summary>
/// <example><code>var receipts = order.DomainEvents.GetAll().OfType&lt;PurchaseOrderReceiptPosted&gt;();</code></example>
public sealed class PurchaseOrderReceiptPosted(PurchaseOrderId orderId, PurchaseOrderLineId lineId, int units)
    : DomainEventBase
{
    /// <summary>Gets the order identifier.</summary>
    /// <example><code>var id = receipt.OrderId;</code></example>
    public PurchaseOrderId OrderId { get; } = orderId;

    /// <summary>Gets the line identifier.</summary>
    /// <example><code>var lineId = receipt.LineId;</code></example>
    public PurchaseOrderLineId LineId { get; } = lineId;

    /// <summary>Gets the number of units received.</summary>
    /// <example><code>var units = receipt.Units;</code></example>
    public int Units { get; } = units;
}
