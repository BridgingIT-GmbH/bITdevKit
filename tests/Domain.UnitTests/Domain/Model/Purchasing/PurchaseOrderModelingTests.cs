// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Domain.UnitTests.Domain.Model;

using System.Text.Json;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using Fictional.Catalog;
using Fictional.Purchasing;
using Fictional.Purchasing.Application;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Verifies the domain-modeling guide's composed values, rules, policies, and event boundary.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~PurchaseOrderModelingTests</code></example>
public class PurchaseOrderModelingTests
{
    /// <summary>Requires a name when creating a supplier.</summary>
    /// <example><code>Supplier.Register(id, " ", 25m).IsFailure</code></example>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void SupplierName_MissingName_RejectsCreation(string name)
    {
        Supplier.Register(SupplierId.Create("SUP-2048"), name, 25m).IsFailure.ShouldBeTrue();
    }

    /// <summary>Trims names and protects identity, terms, and events from invalid or equal replacements.</summary>
    /// <example><code>supplier.Rename("Harbor Industrial Supplies");</code></example>
    [Fact]
    public void SupplierName_Rename_PreservesIdentityAndValidatesChanges()
    {
        var id = SupplierId.Create("SUP-2048");
        var sut = Supplier.Register(id, " Harbor Supplies ", 25m).Value;
        var terms = sut.Terms;
        sut.Name.Value.ShouldBe("Harbor Supplies");
        sut.Rename(" ").IsFailure.ShouldBeTrue();
        sut.Rename(" Harbor Supplies ").IsSuccess.ShouldBeTrue();
        sut.DomainEvents.GetAll().ShouldBeEmpty();

        sut.Rename(" Harbor Industrial Supplies ").IsSuccess.ShouldBeTrue();

        sut.Id.ShouldBe(id);
        sut.Terms.ShouldBeSameAs(terms);
        sut.Name.Value.ShouldBe("Harbor Industrial Supplies");
        sut.DomainEvents.GetAll().OfType<SupplierRenamed>().ShouldHaveSingleItem().Name.ShouldBe(sut.Name);
    }

    /// <summary>Applies directory normalization on the supplier and preserves state after invalid or equal replacements.</summary>
    /// <example><code>supplier.ChangeContactEmail(" Buyer@Supplier.Example ");</code></example>
    [Fact]
    public void SupplierContact_ValidatedReplacement_NormalizesAndPreservesEvents()
    {
        var sut = Supplier.Register(SupplierId.Create("SUP-2048"), "Harbor Supplies", 25m).Value;

        sut.ChangeContactEmail(" Buyer@Supplier.Example ").IsSuccess.ShouldBeTrue();
        sut.ContactEmail.Value.ShouldBe("buyer@supplier.example");
        var events = sut.DomainEvents.GetAll().ToArray();
        sut.ChangeContactEmail("BUYER@SUPPLIER.EXAMPLE").IsSuccess.ShouldBeTrue();
        sut.ChangeContactEmail("not an email").IsFailure.ShouldBeTrue();

        sut.ContactEmail.Value.ShouldBe("buyer@supplier.example");
        sut.DomainEvents.GetAll().ShouldBe(events);
    }

    /// <summary>Uses the shared value objects as order state and prices the captured commercial terms.</summary>
    /// <example><code>var invoice = PurchaseOrderPricing.QuoteInvoice(order);</code></example>
    [Fact]
    public void Arrangements_ValidatedValues_PreserveEqualityPricingAndJson()
    {
        var sut = CreateOrder();
        var delivery = CreateDelivery();
        var offer = CreateOffer();

        sut.PlanDelivery(delivery).IsSuccess.ShouldBeTrue();
        sut.AcceptOffer(SupplierOffer.Create(offer.Reference, offer.Document, offer.Discount,
            FreightCharge.Create(0m).Value, offer.InvoiceRate).Value).IsSuccess.ShouldBeTrue();
        PurchaseOrderPricing.Quote(sut).Value.ShouldBe(Money.Create(22.50m, Currency.Euro));
        PurchaseOrderPricing.QuoteInvoice(sut).Value.ShouldBe(Money.Create(24.30m, Currency.UsDollar));
        sut.AcceptOffer(offer).IsSuccess.ShouldBeTrue();

        sut.Delivery.Country.Name.ShouldBe("Germany");
        sut.Delivery.Contact.Value.ShouldBe("Receiving@example.com");
        sut.Delivery.Window.Duration.ShouldBe(TimeSpan.FromHours(2));
        sut.Offer.Reference.Value.ShouldBe("Q-2048");
        sut.Offer.Document.Value.ShouldBe("https://supplier.example/quotes/2048");
        PurchaseOrderPricing.Quote(sut).Value.ShouldBe(Money.Create(25m, Currency.Euro));
        PurchaseOrderPricing.QuoteInvoice(sut).Value.ShouldBe(Money.Create(27m, Currency.UsDollar));
        var options = DefaultJsonSerializerOptions.Create();
        var restoredDelivery = JsonSerializer.Deserialize<DeliveryDetails>(JsonSerializer.Serialize(delivery, options), options);
        var restoredOffer = JsonSerializer.Deserialize<SupplierOffer>(JsonSerializer.Serialize(offer, options), options);
        restoredDelivery.ShouldBe(delivery);
        restoredDelivery.GetHashCode().ShouldBe(delivery.GetHashCode());
        restoredOffer.ShouldBe(offer);
        restoredOffer.GetHashCode().ShouldBe(offer.GetHashCode());
        var events = sut.DomainEvents.GetAll().ToArray();
        sut.PlanDelivery(CreateDelivery()).IsSuccess.ShouldBeTrue();
        sut.AcceptOffer(CreateOffer()).IsSuccess.ShouldBeTrue();
        sut.DomainEvents.GetAll().ShouldBe(events);
    }

    /// <summary>Prevents invalid commercial combinations even when each scalar is valid on its own.</summary>
    /// <example><code>SupplierOffer.Create(reference, document, Percentage.Create(101m).Value, freight, rate);</code></example>
    [Theory]
    [InlineData(-1)]
    [InlineData(101)]
    public void SupplierOffer_InvalidDiscount_ReturnsFailure(int discount)
    {
        var sut = CreateOffer();

        SupplierOffer.Create(sut.Reference, sut.Document, Percentage.Create(discount).Value, sut.Freight, sut.InvoiceRate)
            .IsFailure.ShouldBeTrue();
    }

    /// <summary>Requires complete values, a nonnegative freight charge, and a EUR-sourced invoice conversion.</summary>
    /// <example><code>FreightCharge.Create(-1m).IsFailure</code></example>
    [Fact]
    public void Arrangements_MissingOrIncompatibleComponents_ReturnFailures()
    {
        var sut = CreateOffer();
        var delivery = CreateDelivery();

        FreightCharge.Create(-1m).IsFailure.ShouldBeTrue();
        DeliveryDetails.Create(delivery.Address, null, delivery.Location, delivery.Window, delivery.Contact).IsFailure.ShouldBeTrue();
        SupplierOffer.Create(null, sut.Document, sut.Discount, sut.Freight, sut.InvoiceRate).IsFailure.ShouldBeTrue();
        SupplierOffer.Create(sut.Reference, sut.Document, sut.Discount, sut.Freight,
            ExchangeRate.Create(Currency.UsDollar, Currency.Euro, 1m).Value).IsFailure.ShouldBeTrue();
        var options = DefaultJsonSerializerOptions.Create();
        var invalidJson = JsonSerializer.SerializeToNode(sut, options);
        invalidJson["discount"]["value"] = 101m;
        Should.Throw<JsonException>(() => invalidJson.Deserialize<SupplierOffer>(options));
    }

    /// <summary>Protects arrangements and recorded events after the order leaves Draft.</summary>
    /// <example><code>order.PlanDelivery(delivery).IsFailure</code></example>
    [Fact]
    public void Arrangements_SubmittedOrder_LeavesStateAndEventsUnchanged()
    {
        var sut = CreateOrder();
        sut.PlanDelivery(CreateDelivery()).IsSuccess.ShouldBeTrue();
        sut.AcceptOffer(CreateOffer()).IsSuccess.ShouldBeTrue();
        sut.Submit().IsSuccess.ShouldBeTrue();
        var delivery = sut.Delivery;
        var offer = sut.Offer;
        var events = sut.DomainEvents.GetAll().ToArray();

        sut.PlanDelivery(CreateDelivery()).IsFailure.ShouldBeTrue();
        sut.AcceptOffer(CreateOffer()).IsFailure.ShouldBeTrue();

        sut.Delivery.ShouldBeSameAs(delivery);
        sut.Offer.ShouldBeSameAs(offer);
        sut.DomainEvents.GetAll().ShouldBe(events);
    }

    /// <summary>Evaluates root invariants, supplier policy, and composed specifications against the same order.</summary>
    /// <example><code>var decision = await DomainPolicies.ApplyAsync(context, new SupplierEligibilityPolicy());</code></example>
    [Fact]
    public async Task Decisions_RulesPoliciesAndSpecifications_UseTheSameModel()
    {
        var sut = CreateOrder();
        var supplier = Supplier.Register(sut.SupplierId, "Harbor Supplies", 25m).Value;
        var quote = PurchaseOrderPricing.Quote(sut).Value;
        var context = new SupplierEligibilityContext(sut.SupplierId, supplier.Terms, quote);

        Rule.Check(new PurchaseOrderCanSubmitRule(sut), throwOnRuleFailure: false).IsSuccess.ShouldBeTrue();
        (await DomainPolicies.ApplyAsync(context, new SupplierEligibilityPolicy())).IsSuccess.ShouldBeTrue();
        (await DomainPolicies.ApplyAsync(context with { Terms = supplier.Terms with { IsActive = false } },
            new SupplierEligibilityPolicy())).IsFailure.ShouldBeTrue();
        (await DomainPolicies.ApplyAsync(context with { Quote = Money.Create(25m, Currency.UsDollar) },
            new SupplierEligibilityPolicy())).IsFailure.ShouldBeTrue();
        var specification = new PurchaseOrdersByStatusSpecification(PurchaseOrderStatus.Draft)
            .And(new PurchaseOrdersForSupplierSpecification(supplier.Id));
        specification.IsSatisfiedBy(sut).ShouldBeTrue();
        sut.Submit().IsSuccess.ShouldBeTrue();
        specification.IsSatisfiedBy(sut).ShouldBeFalse();
        Rule.Check(new PurchaseOrderCanSubmitRule(sut), throwOnRuleFailure: false).IsFailure.ShouldBeTrue();
    }

    /// <summary>Passes the receipt identity and units to an application port without mutating the order.</summary>
    /// <example><code>await handler.Process(receipt, cancellationToken);</code></example>
    [Fact]
    public async Task ReceiptEvent_Handler_PassesFactsToTheApplicationPort()
    {
        var order = CreateOrder();
        order.Submit().IsSuccess.ShouldBeTrue();
        order.Approve().IsSuccess.ShouldBeTrue();
        order.Receive(order.Lines[0].Id, 1).IsSuccess.ShouldBeTrue();
        var receipt = order.DomainEvents.GetAll().OfType<PurchaseOrderReceiptPosted>().Single();
        var journal = Substitute.For<IReceiptJournal>();
        var sut = new PurchaseOrderReceiptPostedHandler(NullLoggerFactory.Instance, journal);
        using var cancellation = new CancellationTokenSource();

        await sut.Process(receipt, cancellation.Token);

        await journal.Received(1).RecordAsync(receipt.EventId, order.Id, order.Lines[0].Id, 1, cancellation.Token);
        order.Lines[0].RemainingUnits.ShouldBe(1);
    }

    /// <summary>Keeps technical audit state, recorded changes, and catalog retirement separate from order lifecycle.</summary>
    /// <example><code>var changes = EntityChangeHistoryAccessor.GetPendingChangeSets(supplier);</code></example>
    [Fact]
    public void Metadata_AuditHistoryAndSoftDeletion_PreserveAggregateIdentity()
    {
        var sut = Supplier.Register(SupplierId.Create("SUP-2048"), "Harbor Supplies", 25m).Value;
        sut.ShouldBeAssignableTo<IAuditable>();
        sut.ShouldBeAssignableTo<IConcurrency>();
        var item = CatalogItem.Register(CatalogItemId.Create("CAT-1024"), Sku.Create("SKU-1024").Value, "Packing tape").Value;
        var id = item.Id;

        sut.ChangeLimit(100m).IsSuccess.ShouldBeTrue();
        item.AuditState.SetDeleted("buyer", "Replaced by a new catalog item");

        EntityChangeHistoryAccessor.GetPendingChangeSets(sut).ShouldHaveSingleItem();
        item.ShouldBeAssignableTo<IAuditable>();
        item.AuditState.IsDeleted().ShouldBeTrue();
        item.AuditState.DeletedBy.ShouldBe("buyer");
        item.AuditState.DeletedReason.ShouldContain("Replaced by a new catalog item");
        item.AuditState.DeletedDate.ShouldNotBeNull();
        item.AuditState.Deleted.ShouldBe(true);
        item.Id.ShouldBe(id);
        item.AuditState.SetUndeleted();
        item.AuditState.IsDeleted().ShouldBeFalse();
        item.AuditState.DeletedBy.ShouldBeNull();
        item.AuditState.DeletedDate.ShouldBeNull();
        item.AuditState.Deleted.ShouldBe(false);
        item.AuditState.SetDeleted();
        item.AuditState.IsDeleted().ShouldBeTrue();
        item.AuditState.DeletedDate.ShouldNotBeNull();
        sut.AuditState.SetDeleted();
        typeof(ISoftDeletable).IsAssignableFrom(typeof(Supplier)).ShouldBeFalse();
        sut.AuditState.DeletedDate.ShouldNotBeNull();
        sut.AuditState.SetUndeleted();
        sut.AuditState.IsDeleted().ShouldBeFalse();
        sut.AuditState.DeletedDate.ShouldBeNull();
    }

    private static PurchaseOrder CreateOrder()
    {
        var order = PurchaseOrder.CreateDraft(PurchaseOrderId.Create(Guid.NewGuid()), SupplierId.Create("SUP-2048")).Value;
        order.ReplaceLines([new(PurchaseOrderLineId.Create(Guid.NewGuid()), CatalogItemId.Create("CAT-1024"), 2, 12.50m)]);
        return order;
    }

    private static DeliveryDetails CreateDelivery() => DeliveryDetails.Create(
        NonBlankString.Create(" 42 Example Street ").Value, CountryCode.Create("de").Value,
        GeoCoordinate.FromDegrees(52.52, 13.405).Value,
        TimeInterval.Create(new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero)).Value,
        EmailAddress.Create("Receiving@EXAMPLE.COM").Value).Value;

    private static SupplierOffer CreateOffer() => SupplierOffer.Create(
        NonBlankString.Create(" Q-2048 ").Value, WebAddress.Create("HTTPS://SUPPLIER.EXAMPLE/quotes/2048").Value,
        Percentage.Create(10m).Value, FreightCharge.Create(2.50m).Value,
        ExchangeRate.Create(Currency.Euro, Currency.UsDollar, 1.08m).Value).Value;
}
