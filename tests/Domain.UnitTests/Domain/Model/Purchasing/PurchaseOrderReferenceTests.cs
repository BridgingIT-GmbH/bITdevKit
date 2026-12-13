// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Domain.UnitTests.Domain.Model;

using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Repositories;
using Fictional.Catalog;
using Fictional.Inventory;
using Fictional.Purchasing;
using Fictional.Purchasing.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Exercises the purchase-order model used by the Domain Model guide.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~PurchaseOrderReferenceTests</code></example>
public class PurchaseOrderReferenceTests
{
    private static readonly SupplierId DefaultSupplierId = SupplierId.Create("SUP-2048");
    private static readonly CatalogItemId DefaultCatalogItemId = CatalogItemId.Create("CAT-1024");

    /// <summary>Orders a separately loaded catalog item and receives the line in two steps.</summary>
    /// <example><code>await suite.Walkthrough_UsesRepositoryAndReceivesInTwoSteps();</code></example>
    [Fact]
    public async Task Walkthrough_UsesRepositoryAndReceivesInTwoSteps()
    {
        IGenericRepository<PurchaseOrder> repository = new InMemoryRepository<PurchaseOrder>(
            NullLoggerFactory.Instance, new InMemoryContext<PurchaseOrder>());
        IGenericRepository<CatalogItem> catalogItems = new InMemoryRepository<CatalogItem>(
            NullLoggerFactory.Instance, new InMemoryContext<CatalogItem>());
        IGenericRepository<Supplier> suppliers = new InMemoryRepository<Supplier>(
            NullLoggerFactory.Instance, new InMemoryContext<Supplier>());
        var services = new ServiceCollection().AddLogging().AddSingleton(repository).AddSingleton(suppliers);
        services.AddRequester()
            .AddHandler<PurchaseOrderSubmitCommand, Unit, PurchaseOrderSubmitCommandHandler>()
            .AddHandler<PurchaseOrderFindQuery, IReadOnlyList<PurchaseOrder>, PurchaseOrderFindQueryHandler>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var requester = scope.ServiceProvider.GetRequiredService<IRequester>();
        var orderId = PurchaseOrderId.Create(Guid.NewGuid());
        var lineId = PurchaseOrderLineId.Create(Guid.NewGuid());
        var supplier = Supplier.Register(DefaultSupplierId, "Harbor Supplies", 100m).Value;
        var sut = PurchaseOrder.CreateDraft(orderId, supplier.Id).Value;
        var ct = CancellationToken.None;

        await repository.InsertAsync(sut, ct);
        var draftOrders = await requester.SendAsync(
            new PurchaseOrderFindQuery(PurchaseOrderStatus.Draft.Id), cancellationToken: ct);
        draftOrders.IsSuccess.ShouldBeTrue();
        draftOrders.Value.ShouldBe([sut]);
        var submittedOrders = await requester.SendAsync(
            new PurchaseOrderFindQuery(PurchaseOrderStatus.Submitted.Id), cancellationToken: ct);
        submittedOrders.IsSuccess.ShouldBeTrue();
        submittedOrders.Value.ShouldBeEmpty();
        (await requester.SendAsync(new PurchaseOrderFindQuery(99), cancellationToken: ct)).IsFailure.ShouldBeTrue();
        (await requester.SendAsync(new PurchaseOrderSubmitCommand(orderId), cancellationToken: ct))
            .IsFailure.ShouldBeTrue();
        sut.DomainEvents.GetAll().ShouldBeEmpty();

        await catalogItems.InsertAsync(CatalogItem.Register(DefaultCatalogItemId, Sku.Create("SKU-1024").Value, "Packing tape").Value, ct);
        var catalogItem = await catalogItems.FindOneAsync(DefaultCatalogItemId, cancellationToken: ct);
        sut.ReplaceLines([new(lineId, catalogItem.Id, 2, 12.50m)]).IsSuccess.ShouldBeTrue();
        await repository.UpdateAsync(sut, ct);
        var quote = PurchaseOrderPricing.Quote(sut).Value;
        ((decimal)quote).ShouldBe(25m);
        quote.Currency.ShouldBe(Currency.Euro);

        var changes = sut.DomainEvents.GetAll().ToArray();
        catalogItem.Rename(" ").IsFailure.ShouldBeTrue();
        catalogItem.Name.ShouldBe("Packing tape");
        catalogItem.Rename("Clear packing tape").IsSuccess.ShouldBeTrue();
        await catalogItems.UpdateAsync(catalogItem, ct);
        catalogItem.Name.ShouldBe("Clear packing tape");
        sut.Lines[0].CatalogItemId.ShouldBe(catalogItem.Id);
        sut.Lines[0].UnitPriceEur.ShouldBe(12.50m);
        sut.DomainEvents.GetAll().ShouldBe(changes);

        var otherTerms = supplier.Terms with { SupplierId = SupplierId.Create("SUP-4096") };
        (await DomainPolicies.ApplyAsync(new SupplierEligibilityContext(sut.SupplierId, otherTerms, quote),
            new SupplierEligibilityPolicy())).IsFailure.ShouldBeTrue();
        (await requester.SendAsync(new PurchaseOrderSubmitCommand(orderId), cancellationToken: ct))
            .IsFailure.ShouldBeTrue();
        supplier.ChangeLimit(20m).IsSuccess.ShouldBeTrue();
        await suppliers.InsertAsync(supplier, ct);
        (await requester.SendAsync(new PurchaseOrderSubmitCommand(orderId), cancellationToken: ct))
            .IsFailure.ShouldBeTrue();
        sut.Status.ShouldBeSameAs(PurchaseOrderStatus.Draft);
        sut.DomainEvents.GetAll().ShouldBe(changes);
        supplier.ChangeLimit(25m).IsSuccess.ShouldBeTrue();
        await suppliers.UpdateAsync(supplier, ct);
        (await requester.SendAsync(new PurchaseOrderSubmitCommand(orderId), cancellationToken: ct))
            .IsSuccess.ShouldBeTrue();

        sut.Approve().IsSuccess.ShouldBeTrue();
        sut.Receive(lineId, 1).IsSuccess.ShouldBeTrue();
        sut.Status.ShouldBeSameAs(PurchaseOrderStatus.PartiallyReceived);
        sut.Lines[0].RemainingUnits.ShouldBe(1);

        var receipts = sut.DomainEvents.GetAll().OfType<PurchaseOrderReceiptPosted>().ToArray();
        sut.Cancel().IsFailure.ShouldBeTrue();
        sut.Receive(lineId, 2).IsFailure.ShouldBeTrue();
        sut.Lines[0].RemainingUnits.ShouldBe(1);
        sut.DomainEvents.GetAll().OfType<PurchaseOrderReceiptPosted>().ShouldBe(receipts);

        sut.Receive(lineId, 1).IsSuccess.ShouldBeTrue();
        await repository.UpdateAsync(sut, ct);
        var reloaded = await repository.FindOneAsync(orderId, cancellationToken: ct);
        reloaded.SupplierId.ShouldBe(DefaultSupplierId);
        reloaded.Lines[0].CatalogItemId.ShouldBe(DefaultCatalogItemId);
        reloaded.Status.ShouldBeSameAs(PurchaseOrderStatus.Received);
        reloaded.Lines[0].RemainingUnits.ShouldBe(0);
        reloaded.DomainEvents.GetAll().OfType<PurchaseOrderReceiptPosted>()
            .ShouldAllBe(receipt => receipt.LineId == lineId && receipt.OrderId == orderId && receipt.Units == 1);
        reloaded.DomainEvents.GetAll().OfType<PurchaseOrderReceiptPosted>().Count().ShouldBe(2);
    }

    /// <summary>Checks that supplier limits validate before changing and publish an event only on change.</summary>
    /// <example><code>supplier.ChangeLimit(250m);</code></example>
    [Fact]
    public void ChangeLimit_ValidatesAndRecordsOnlyAnAcceptedChange()
    {
        var sut = Supplier.Register(DefaultSupplierId, "Harbor Supplies", 100m).Value;
        var original = sut.Terms;

        sut.ChangeLimit(-1m).IsFailure.ShouldBeTrue();
        sut.ChangeLimit(100m).IsSuccess.ShouldBeTrue();
        sut.Terms.ShouldBe(original);
        sut.DomainEvents.GetAll().ShouldBeEmpty();

        sut.ChangeLimit(250m).IsSuccess.ShouldBeTrue();

        original.OrderLimitsEur.Max.ShouldBe(100m);
        sut.Terms.OrderLimitsEur.Max.ShouldBe(250m);
        var change = sut.DomainEvents.GetAll().OfType<SupplierLimitChanged>().ShouldHaveSingleItem();
        change.SupplierId.ShouldBe(DefaultSupplierId);
        change.LimitEur.ShouldBe(250m);
    }

    /// <summary>Checks that rejected proposals preserve line identities, order, quantities and events.</summary>
    /// <example><code>await suite.Walkthrough_UsesRepositoryAndReceivesInTwoSteps();</code></example>
    [Theory]
    [InlineData(true, "CAT-1024", 1)]
    [InlineData(false, "CAT-1024", 0)]
    [InlineData(false, null, 1)]
    [InlineData(false, " ", 1)]
    public void ReplaceLines_InvalidProposal_PreservesExistingState(bool duplicateId, string catalogItemIdValue, int units)
    {
        var sut = PurchaseOrder.CreateDraft(PurchaseOrderId.Create(Guid.NewGuid()), DefaultSupplierId).Value;
        var firstId = PurchaseOrderLineId.Create(Guid.NewGuid());
        var secondId = PurchaseOrderLineId.Create(Guid.NewGuid());
        var otherItemId = CatalogItemId.Create("CAT-2048");
        sut.ReplaceLines([new(firstId, DefaultCatalogItemId, 2, 12.50m), new(secondId, otherItemId, 3, 5m)])
            .IsSuccess.ShouldBeTrue();
        var original = sut.Lines.ToArray();
        var changes = sut.DomainEvents.GetAll().ToArray();
        var itemId = catalogItemIdValue is null ? null : CatalogItemId.Create(catalogItemIdValue);
        var proposal = new ProposedLine(duplicateId ? firstId : secondId, itemId, units, 12.50m);

        var result = sut.ReplaceLines([new(firstId, otherItemId, 1, 1m), proposal]);

        result.IsFailure.ShouldBeTrue();
        sut.Lines.Count.ShouldBe(2);
        sut.Lines[0].ShouldBeSameAs(original[0]);
        sut.Lines[1].ShouldBeSameAs(original[1]);
        sut.Lines.Select(line => line.Quantity.Value).ShouldBe([2, 3]);
        sut.Lines.Select(line => line.CatalogItemId).ShouldBe([DefaultCatalogItemId, otherItemId]);
        sut.DomainEvents.GetAll().ShouldBe(changes);
    }

    /// <summary>Verifies factory, lifecycle, and scalar equality on the two reference types.</summary>
    /// <example><code>OrderedQuantity.Create(2).Value.Value</code></example>
    [Fact]
    public void ValuesAndLifecycle_EnforceTheirInvariants()
    {
        PurchaseOrder.CreateDraft(PurchaseOrderId.Create(Guid.Empty), DefaultSupplierId).IsFailure.ShouldBeTrue();
        PurchaseOrder.CreateDraft(null, DefaultSupplierId).IsFailure.ShouldBeTrue();
        var orderId = PurchaseOrderId.Create(Guid.NewGuid());
        PurchaseOrder.CreateDraft(orderId, null).IsFailure.ShouldBeTrue();
        var sut = PurchaseOrder.CreateDraft(orderId, DefaultSupplierId).Value;
        var units = OrderedQuantity.Create(2).Value;
        units.Equals(OrderedQuantity.Create(2).Value).ShouldBeTrue();
        units.GetHashCode().ShouldBe(OrderedQuantity.Create(2).Value.GetHashCode());

        ValueObject email = SupplierEmailAddress.Create(" Buyer@Supplier.Example ").Value;
        var normalized = SupplierEmailAddress.Create("buyer@supplier.example").Value;
        ((SupplierEmailAddress)email).Value.ShouldBe("buyer@supplier.example");
        (email == normalized).ShouldBeTrue();
        email.GetHashCode().ShouldBe(normalized.GetHashCode());
        normalized.Equals(units).ShouldBeFalse();
        SupplierEmailAddress.Create("buyer").IsFailure.ShouldBeTrue();
        SupplierEmailAddress.Create("Buyer@BÜCHER.EXAMPLE").Value.Value.ShouldBe("buyer@xn--bcher-kva.example");
        SupplierEmailAddress.Create("buyer@bad_domain.example").IsFailure.ShouldBeTrue();
        SupplierEmailAddress.Create("buyer@example.com\r\n").IsFailure.ShouldBeTrue();

        sut.ReplaceLines([new(PurchaseOrderLineId.Create(Guid.NewGuid()), DefaultCatalogItemId, 2, 12.50m)])
            .IsSuccess.ShouldBeTrue();
        sut.Submit().IsSuccess.ShouldBeTrue();
        sut.Reject(" ").IsFailure.ShouldBeTrue();
        sut.Status.ShouldBeSameAs(PurchaseOrderStatus.Submitted);
        sut.Reject(" Update the quote. ").IsSuccess.ShouldBeTrue();
        sut.RejectionReason.ShouldBe("Update the quote.");
        sut.Revise().IsSuccess.ShouldBeTrue();
        sut.RejectionReason.ShouldBeNull();
        sut.Cancel().IsSuccess.ShouldBeTrue();
        sut.Status.ShouldBeSameAs(PurchaseOrderStatus.Cancelled);
    }

    /// <summary>Checks that invalid receipt entries leave every line unchanged before a valid batch posts.</summary>
    /// <example><code>order.Receive(NonEmptyList&lt;ReceiptLine&gt;.Create(entries).Value);</code></example>
    [Fact]
    public void Receive_ValidatesEveryEntryBeforeUpdatingLines()
    {
        var sut = PurchaseOrder.CreateDraft(PurchaseOrderId.Create(Guid.NewGuid()), DefaultSupplierId).Value;
        var firstId = PurchaseOrderLineId.Create(Guid.NewGuid());
        var secondId = PurchaseOrderLineId.Create(Guid.NewGuid());
        sut.ReplaceLines([new(firstId, DefaultCatalogItemId, 2, 12.50m), new(secondId, DefaultCatalogItemId, 3, 5m)])
            .IsSuccess.ShouldBeTrue();
        sut.Submit().IsSuccess.ShouldBeTrue();
        sut.Approve().IsSuccess.ShouldBeTrue();
        var changes = sut.DomainEvents.GetAll().ToArray();

        var overReceipt = NonEmptyList<ReceiptLine>.Create([new(firstId, 2), new(secondId, 4)]).Value;
        var duplicate = NonEmptyList<ReceiptLine>.Create([new(firstId, 1), new(firstId, 1)]).Value;
        var unknown = NonEmptyList<ReceiptLine>.Create(
            [new(firstId, 2), new(PurchaseOrderLineId.Create(Guid.NewGuid()), 1)]).Value;

        sut.Receive(overReceipt).IsFailure.ShouldBeTrue();
        sut.Receive(duplicate).IsFailure.ShouldBeTrue();
        sut.Receive(unknown).IsFailure.ShouldBeTrue();
        sut.Lines.Select(line => line.RemainingUnits).ShouldBe([2, 3]);
        sut.Status.ShouldBeSameAs(PurchaseOrderStatus.Approved);
        sut.DomainEvents.GetAll().ShouldBe(changes);

        var receipt = NonEmptyList<ReceiptLine>.Create([new(firstId, 2), new(secondId, 3)]).Value;
        sut.Receive(receipt).IsSuccess.ShouldBeTrue();
        sut.Status.ShouldBeSameAs(PurchaseOrderStatus.Received);
        sut.Lines.Select(line => line.RemainingUnits).ShouldBe([0, 0]);
        var posted = sut.DomainEvents.GetAll().OfType<PurchaseOrderReceiptPosted>();
        posted.Select(entry => new ReceiptLine(entry.LineId, entry.Units)).ShouldBe(receipt.ToArray());
    }

    /// <summary>Verifies the quantity invariants for ordering and inventory and checks a reorder band.</summary>
    /// <example><code>var band = InclusiveRange&lt;StockOnHand&gt;.Create(zero, reorderPoint);</code></example>
    [Fact]
    public void Quantities_UseTheirOwnZeroRulesAndSupportOrdering()
    {
        var zero = StockOnHand.Create(0).Value;
        var reorderPoint = StockOnHand.Create(5).Value;
        var ordered = OrderedQuantity.Create(5).Value;
        var sut = InclusiveRange<StockOnHand>.Create(zero, reorderPoint).Value;

        OrderedQuantity.Create(0).IsFailure.ShouldBeTrue();
        StockOnHand.Create(-1).IsFailure.ShouldBeTrue();
        sut.Contains(zero).ShouldBeTrue();
        sut.Contains(reorderPoint).ShouldBeTrue();
        sut.Contains(StockOnHand.Create(6).Value).ShouldBeFalse();
        ordered.Equals(reorderPoint).ShouldBeFalse();
        Should.Throw<ArgumentException>(() => ordered.CompareTo(reorderPoint));
        OrderedQuantity[] quantities = [ordered, OrderedQuantity.Create(2).Value];
        quantities.Order().Select(quantity => quantity.Value).ShouldBe([2, 5]);
    }
}
