// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Fictional.Purchasing;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain.Model;

/// <summary>Groups the destination, promised time window, and contact for a delivery.</summary>
/// <example><code>var delivery = DeliveryDetails.Create(address, country, location, window, contact);</code></example>
[JsonFactory(nameof(Address), nameof(Country), nameof(Location), nameof(Window), nameof(Contact))]
public sealed class DeliveryDetails : ValueObject
{
    private DeliveryDetails(NonBlankString address, CountryCode country, GeoCoordinate location, TimeInterval window, EmailAddress contact) =>
        (this.Address, this.Country, this.Location, this.Window, this.Contact) = (address, country, location, window, contact);

    /// <summary>Gets the delivery address as validated nonblank text.</summary>
    /// <example><code>var address = delivery.Address.Value;</code></example>
    public NonBlankString Address { get; }

    /// <summary>Gets the destination's country code and English name.</summary>
    /// <example><code>var country = delivery.Country.Name;</code></example>
    public CountryCode Country { get; }

    /// <summary>Gets the receiving location in degrees.</summary>
    /// <example><code>var latitude = delivery.Location.Latitude;</code></example>
    public GeoCoordinate Location { get; }

    /// <summary>Gets the promised half-open delivery window.</summary>
    /// <example><code>var expected = delivery.Window.Contains(arrival);</code></example>
    public TimeInterval Window { get; }

    /// <summary>Gets the receiving contact's email address.</summary>
    /// <example><code>var mailbox = delivery.Contact.Value;</code></example>
    public EmailAddress Contact { get; }

    /// <summary>Creates complete delivery details from already validated components.</summary>
    /// <example><code>var result = DeliveryDetails.Create(address, country, location, window, contact);</code></example>
    public static Result<DeliveryDetails> Create(
        NonBlankString address, CountryCode country, GeoCoordinate location, TimeInterval window, EmailAddress contact) =>
        address is null || country is null || location is null || window is null || contact is null
            ? Result<DeliveryDetails>.Failure("Supply the complete delivery destination, window, and contact.")
            : Result<DeliveryDetails>.Success(new DeliveryDetails(address, country, location, window, contact));

    /// <inheritdoc/>
    protected override IEnumerable<object> GetAtomicValues() => [this.Address, this.Country, this.Location, this.Window, this.Contact];

    /// <summary>Combines the delivery components without discarding their order.</summary>
    /// <example><code>var uniqueDestinations = deliveries.ToHashSet();</code></example>
    public override int GetHashCode() => HashCode.Combine(this.Address, this.Country, this.Location, this.Window, this.Contact);
}

/// <summary>Represents a nonnegative EUR freight charge.</summary>
/// <example><code>var freight = FreightCharge.Create(2.50m);</code></example>
public sealed class FreightCharge : DecimalValueObject
{
    private FreightCharge(decimal amount) : base(amount) { }

    /// <summary>Creates a nonnegative freight charge without rounding.</summary>
    /// <example><code>var freeDelivery = FreightCharge.Create(0m);</code></example>
    public static Result<FreightCharge> Create(decimal amount) => amount < 0m
        ? Result<FreightCharge>.Failure("Freight must be nonnegative.")
        : Result<FreightCharge>.Success(new FreightCharge(amount));
}

/// <summary>Captures agreed supplier terms independently of a later change to the supplier's website.</summary>
/// <example><code>var offer = SupplierOffer.Create(reference, document, discount, freight, invoiceRate);</code></example>
[JsonFactory(nameof(Reference), nameof(Document), nameof(Discount), nameof(Freight), nameof(InvoiceRate))]
public sealed class SupplierOffer : ValueObject
{
    private SupplierOffer(NonBlankString reference, WebAddress document, Percentage discount, FreightCharge freight, ExchangeRate invoiceRate) =>
        (this.Reference, this.Document, this.Discount, this.Freight, this.InvoiceRate) = (reference, document, discount, freight, invoiceRate);

    /// <summary>Gets the supplier's quote reference.</summary>
    /// <example><code>var reference = offer.Reference.Value;</code></example>
    public NonBlankString Reference { get; }

    /// <summary>Gets the HTTP or HTTPS link identifying the offer document.</summary>
    /// <example><code>var document = offer.Document.Value;</code></example>
    public WebAddress Document { get; }

    /// <summary>Gets the negotiated discount on line totals.</summary>
    /// <example><code>var saving = offer.Discount.Of(25m);</code></example>
    public Percentage Discount { get; }

    /// <summary>Gets the EUR freight charged after the line discount.</summary>
    /// <example><code>var amount = offer.Freight.Amount;</code></example>
    public FreightCharge Freight { get; }

    /// <summary>Gets the agreed conversion from EUR into the invoice currency.</summary>
    /// <example><code>var invoice = offer.InvoiceRate.Convert(totalEur);</code></example>
    public ExchangeRate InvoiceRate { get; }

    /// <summary>Requires complete terms, a discount from zero through 100 percent, and a rate sourced in EUR.</summary>
    /// <example><code>var result = SupplierOffer.Create(reference, document, discount, freight, invoiceRate);</code></example>
    public static Result<SupplierOffer> Create(
        NonBlankString reference, WebAddress document, Percentage discount, FreightCharge freight, ExchangeRate invoiceRate) =>
        reference is null || document is null || discount is null || freight is null || invoiceRate is null ||
        discount.Value is < 0m or > 100m || invoiceRate.FromCurrency != Currency.Euro
            ? Result<SupplierOffer>.Failure("Supply a complete EUR offer with a discount from zero through 100 percent.")
            : Result<SupplierOffer>.Success(new SupplierOffer(reference, document, discount, freight, invoiceRate));

    /// <inheritdoc/>
    protected override IEnumerable<object> GetAtomicValues() => [this.Reference, this.Document, this.Discount, this.Freight, this.InvoiceRate];

    /// <summary>Combines the agreed commercial components in order.</summary>
    /// <example><code>var uniqueOffers = offers.ToHashSet();</code></example>
    public override int GetHashCode() => HashCode.Combine(this.Reference, this.Document, this.Discount, this.Freight, this.InvoiceRate);
}

/// <summary>Adds delivery and commercial arrangements to the purchase-order consistency boundary.</summary>
/// <example><code>var planned = order.PlanDelivery(delivery);</code></example>
public sealed partial class PurchaseOrder
{
    /// <summary>Gets the delivery details captured on this order, if supplied.</summary>
    /// <example><code>var window = order.Delivery?.Window;</code></example>
    public DeliveryDetails Delivery { get; private set; }

    /// <summary>Gets the negotiated supplier offer, if supplied.</summary>
    /// <example><code>var discount = order.Offer?.Discount;</code></example>
    public SupplierOffer Offer { get; private set; }

    /// <summary>Replaces delivery details while the order is a draft.</summary>
    /// <example><code>var result = order.PlanDelivery(delivery);</code></example>
    public Result<PurchaseOrder> PlanDelivery(DeliveryDetails delivery) =>
        this.Status != PurchaseOrderStatus.Draft || delivery is null
            ? Result<PurchaseOrder>.Failure("A draft and complete delivery details are required.")
            : this.Change().Set(order => order.Delivery, delivery)
                .Register(order => new PurchaseOrderChanged(order.Id, "Delivery planned")).Apply();

    /// <summary>Captures a validated offer while the order is a draft.</summary>
    /// <example><code>var result = order.AcceptOffer(offer);</code></example>
    public Result<PurchaseOrder> AcceptOffer(SupplierOffer offer) =>
        this.Status != PurchaseOrderStatus.Draft || offer is null
            ? Result<PurchaseOrder>.Failure("A draft and a complete supplier offer are required.")
            : this.Change().Set(order => order.Offer, offer)
                .Register(order => new PurchaseOrderChanged(order.Id, "Offer accepted")).Apply();
}
