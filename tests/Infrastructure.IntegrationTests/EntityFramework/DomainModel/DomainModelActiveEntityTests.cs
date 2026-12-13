// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.DomainModel;

using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Infrastructure.EntityFramework;
using Fictional.Catalog;
using Fictional.Catalog.Active;
using Fictional.Inventory;
using Fictional.Inventory.Active;
using Fictional.Persistence.Active;
using Fictional.Purchasing;
using Fictional.Purchasing.Active;
using Microsoft.EntityFrameworkCore;

/// <summary>Qualifies the matching ActiveEntity model through native CRUD methods without repositories.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~DomainModelActiveEntityTests</code></example>
[IntegrationTest("Infrastructure")]
[Collection(nameof(DomainModelPersistenceCollection))]
public sealed class DomainModelActiveEntityTests(DomainModelPersistenceFixture fixture)
{
    /// <summary>Round-trips all aggregate state through ActiveEntity operations and fresh relational contexts.</summary>
    /// <example><code>await suite.Crud_CompleteModel_PreservesValuesReferencesAndLifecycle(DomainModelProvider.SqlServer);</code></example>
    [Theory]
    [InlineData(DomainModelProvider.SqlServer)]
    [InlineData(DomainModelProvider.PostgreSql)]
    [InlineData(DomainModelProvider.Sqlite)]
    public async Task Crud_CompleteModel_PreservesValuesReferencesAndLifecycle(DomainModelProvider provider)
    {
        var options = fixture.CreateOptions<ActivePurchasingDbContext>(provider);
        var supplierId = SupplierId.Create("SUP-2048");
        var itemId = CatalogItemId.Create("CAT-1024");
        var orderId = PurchaseOrderId.Create(Guid.NewGuid());
        var stockId = StockId.Create(Guid.NewGuid());
        var lines = DomainModelSamples.Lines(itemId);
        await using (var context = new ActivePurchasingDbContext(options))
        {
            await context.Database.EnsureCreatedAsync();
            var supplier = ActiveSupplier.Register(supplierId, " Harbor Supplies ", 250m).Value;
            supplier.ChangeContactEmail(" Buyer@Supplier.Example ").IsSuccess.ShouldBeTrue();
            supplier.AuditState.SetCreated("buyer", "Supplier onboarding");
            supplier.AuditState.SetUpdated("buyer", "Limit; verified");
            Success(await supplier.InsertAsync(Session<ActiveSupplier, SupplierId>(context)));
            supplier.ConcurrencyVersion.ShouldNotBe(Guid.Empty);
            var item = ActiveCatalogItem.Register(itemId, Sku.Create("sku-1024").Value, "Packing tape").Value;
            Success(await item.InsertAsync(Session<ActiveCatalogItem, CatalogItemId>(context)));
            var stock = ActiveStock.Register(stockId, itemId).Value;
            stock.RecordCount(7).IsSuccess.ShouldBeTrue();
            Success(await stock.InsertAsync(Session<ActiveStock, StockId>(context)));
            var order = ActivePurchaseOrder.CreateDraft(orderId, supplierId).Value;
            order.ReplaceLines(lines).IsSuccess.ShouldBeTrue();
            order.PlanDelivery(DomainModelSamples.Delivery()).IsSuccess.ShouldBeTrue();
            order.AcceptOffer(DomainModelSamples.Offer()).IsSuccess.ShouldBeTrue();
            Success(await order.InsertAsync(Session<ActivePurchaseOrder, PurchaseOrderId>(context)));
        }

        await using (var context = new ActivePurchasingDbContext(options))
        {
            var supplier = Success(await ActiveSupplier.FindOneAsync(Session<ActiveSupplier, SupplierId>(context), supplierId));
            supplier.Name.Value.ShouldBe("Harbor Supplies");
            supplier.ContactEmail.Value.ShouldBe("buyer@supplier.example");
            supplier.Terms.SupplierId.ShouldBe(supplierId);
            supplier.Terms.OrderLimitsEur.Max.ShouldBe(250m);
            supplier.AuditState.CreatedBy.ShouldBe("buyer");
            DomainModelSamples.AssertCreated(supplier);
            supplier.AuditState.UpdatedReasons.ShouldContain(reason => reason.Contains("Limit; verified"));
            var item = Success(await ActiveCatalogItem.FindOneAsync(Session<ActiveCatalogItem, CatalogItemId>(context),
                item => item.Sku == Sku.Create("SKU-1024").Value));
            item.Id.ShouldBe(itemId);
            DomainModelSamples.AssertCreated(item);
            item.ChangeSku(Sku.Create("TAPE-CLEAR-50").Value).IsSuccess.ShouldBeTrue();
            Success(await item.UpdateAsync(Session<ActiveCatalogItem, CatalogItemId>(context)));
            var stock = Success(await ActiveStock.FindOneAsync(Session<ActiveStock, StockId>(context), stockId));
            stock.CatalogItemId.ShouldBe(itemId);
            stock.OnHand.Value.ShouldBe(7);
            DomainModelSamples.AssertCreated(stock);
            stock.RecordCount(0).IsSuccess.ShouldBeTrue();
            Success(await stock.UpdateAsync(Session<ActiveStock, StockId>(context)));
            var sut = Success(await ActivePurchaseOrder.FindOneAsync(Session<ActivePurchaseOrder, PurchaseOrderId>(context), orderId));
            sut.SupplierId.ShouldBe(supplierId);
            DomainModelSamples.AssertCreated(sut);
            sut.Lines.Count.ShouldBe(2);
            sut.Lines.Select(line => line.Id).ShouldBe(lines.Select(line => line.Id));
            sut.Lines.Single(line => line.Id == lines[0].Id).UnitPriceEur.ShouldBe(12.123456789012m);
            sut.Lines.ShouldAllBe(line => line.CatalogItemId == itemId);
            sut.DomainEvents.ShouldBeEmpty();
            DomainModelSamples.AssertValues(sut.Delivery, sut.Offer);
            sut.Submit().IsSuccess.ShouldBeTrue();
            sut.Approve().IsSuccess.ShouldBeTrue();
            sut.Receive(lines[0].Id, 1).IsSuccess.ShouldBeTrue();
            sut.DomainEvents.OfType<PurchaseOrderReceiptPosted>().ShouldHaveSingleItem();
            Success(await sut.UpdateAsync(Session<ActivePurchaseOrder, PurchaseOrderId>(context)));
        }

        await using (var context = new ActivePurchasingDbContext(options))
        {
            var session = Session<ActivePurchaseOrder, PurchaseOrderId>(context);
            var matches = Success(await ActivePurchaseOrder.FindAllAsync(session, order => order.Status == PurchaseOrderStatus.PartiallyReceived));
            var sut = matches.ShouldHaveSingleItem();
            sut.Id.ShouldBe(orderId);
            sut.Status.ShouldBeSameAs(PurchaseOrderStatus.PartiallyReceived);
            DomainModelSamples.AssertUpdated(sut);
            sut.Lines.Single(line => line.Id == lines[0].Id).RemainingUnits.ShouldBe(1);
            sut.Receive(lines[0].Id, 1).IsSuccess.ShouldBeTrue();
            sut.Receive(lines[1].Id, 3).IsSuccess.ShouldBeTrue();
            Success(await sut.UpdateAsync(session));
        }

        await using (var context = new ActivePurchasingDbContext(options))
        {
            var session = Session<ActivePurchaseOrder, PurchaseOrderId>(context);
            var sut = Success(await ActivePurchaseOrder.FindOneAsync(session, orderId));
            sut.Status.ShouldBeSameAs(PurchaseOrderStatus.Received);
            DomainModelSamples.AssertUpdated(sut);
            sut.Lines.ShouldAllBe(line => line.RemainingUnits == 0);
            Success(await ActiveCatalogItem.FindOneAsync(Session<ActiveCatalogItem, CatalogItemId>(context), itemId)).Sku.Value.ShouldBe("TAPE-CLEAR-50");
            var stock = Success(await ActiveStock.FindOneAsync(Session<ActiveStock, StockId>(context), stockId));
            stock.OnHand.Value.ShouldBe(0);
            DomainModelSamples.AssertUpdated(stock);
            (await sut.DeleteAsync(session)).IsSuccess.ShouldBeTrue();
            (await ActiveStock.DeleteAsync(Session<ActiveStock, StockId>(context), stockId)).IsSuccess.ShouldBeTrue();
            (await ActiveCatalogItem.DeleteAsync(Session<ActiveCatalogItem, CatalogItemId>(context), itemId)).IsSuccess.ShouldBeTrue();
            (await ActiveSupplier.DeleteAsync(Session<ActiveSupplier, SupplierId>(context), supplierId)).IsSuccess.ShouldBeTrue();
        }

        await using (var context = new ActivePurchasingDbContext(options))
        {
            Success(await ActivePurchaseOrder.FindAllAsync(Session<ActivePurchaseOrder, PurchaseOrderId>(context))).ShouldBeEmpty();
            Success(await ActiveStock.FindAllAsync(Session<ActiveStock, StockId>(context))).ShouldBeEmpty();
            Success(await ActiveCatalogItem.FindAllAsync(Session<ActiveCatalogItem, CatalogItemId>(context))).ShouldBeEmpty();
            Success(await ActiveSupplier.FindAllAsync(Session<ActiveSupplier, SupplierId>(context))).ShouldBeEmpty();
            DomainModelSamples.AssertDeleted(await context.CatalogItems.SingleAsync());
            DomainModelSamples.AssertDeleted(await context.Suppliers.SingleAsync());
            var retainedOrder = await context.PurchaseOrders.SingleAsync();
            DomainModelSamples.AssertDeleted(retainedOrder);
            retainedOrder.Status.ShouldBeSameAs(PurchaseOrderStatus.Received);
            retainedOrder.Lines.Count.ShouldBe(2);
            retainedOrder.Lines.ShouldAllBe(line => line.RemainingUnits == 0);
            var retainedStock = await context.Stocks.SingleAsync();
            DomainModelSamples.AssertDeleted(retainedStock);
            retainedStock.OnHand.Value.ShouldBe(0);
            (await context.Database.SqlQueryRaw<int>("SELECT CAST(COUNT(*) AS INTEGER) AS \"Value\" FROM \"PurchaseOrderLines\"").SingleAsync()).ShouldBe(2);

            var retainedSupplier = await context.Suppliers.SingleAsync();
            var retainedItem = await context.CatalogItems.SingleAsync();
            retainedSupplier.AuditState.SetUndeleted();
            Success(await retainedSupplier.UpdateAsync(Session<ActiveSupplier, SupplierId>(context)));
            retainedItem.AuditState.SetUndeleted();
            Success(await retainedItem.UpdateAsync(Session<ActiveCatalogItem, CatalogItemId>(context)));
            retainedOrder.AuditState.SetUndeleted();
            Success(await retainedOrder.UpdateAsync(Session<ActivePurchaseOrder, PurchaseOrderId>(context)));
            retainedStock.AuditState.SetUndeleted();
            Success(await retainedStock.UpdateAsync(Session<ActiveStock, StockId>(context)));
        }

        await using (var context = new ActivePurchasingDbContext(options))
        {
            DomainModelSamples.AssertRestored(Success(await ActiveSupplier.FindOneAsync(Session<ActiveSupplier, SupplierId>(context), supplierId)));
            DomainModelSamples.AssertRestored(Success(await ActiveCatalogItem.FindOneAsync(Session<ActiveCatalogItem, CatalogItemId>(context), itemId)));
            var order = Success(await ActivePurchaseOrder.FindOneAsync(Session<ActivePurchaseOrder, PurchaseOrderId>(context), orderId));
            DomainModelSamples.AssertRestored(order);
            order.Lines.Count.ShouldBe(2);
            order.Lines.ShouldAllBe(line => line.RemainingUnits == 0);
            DomainModelSamples.AssertValues(order.Delivery, order.Offer);
            var stock = Success(await ActiveStock.FindOneAsync(Session<ActiveStock, StockId>(context), stockId));
            DomainModelSamples.AssertRestored(stock);
            stock.OnHand.Value.ShouldBe(0);
        }
    }

    /// <summary>Retains audited roots and their historical references through native ActiveEntity deletion.</summary>
    /// <example><code>await suite.Delete_ReferencedAuditableRoots_PreservesReferencesAndAuditState(DomainModelProvider.SqlServer);</code></example>
    [Theory]
    [InlineData(DomainModelProvider.SqlServer)]
    [InlineData(DomainModelProvider.PostgreSql)]
    [InlineData(DomainModelProvider.Sqlite)]
    public async Task Delete_ReferencedAuditableRoots_PreservesReferencesAndAuditState(DomainModelProvider provider)
    {
        var options = fixture.CreateOptions<ActivePurchasingDbContext>(provider);
        var supplierId = SupplierId.Create("SUP-2048");
        var itemId = CatalogItemId.Create("CAT-1024");
        var orderId = PurchaseOrderId.Create(Guid.NewGuid());
        var stockId = StockId.Create(Guid.NewGuid());
        await using (var context = new ActivePurchasingDbContext(options))
        {
            await context.Database.EnsureCreatedAsync();
            var supplier = ActiveSupplier.Register(supplierId, "Harbor Supplies", 250m).Value;
            Success(await supplier.InsertAsync(Session<ActiveSupplier, SupplierId>(context)));
            var item = ActiveCatalogItem.Register(itemId, Sku.Create("SKU-1024").Value, "Tape").Value;
            Success(await item.InsertAsync(Session<ActiveCatalogItem, CatalogItemId>(context)));
            var stock = ActiveStock.Register(stockId, itemId).Value;
            Success(await stock.InsertAsync(Session<ActiveStock, StockId>(context)));
            var order = ActivePurchaseOrder.CreateDraft(orderId, supplierId).Value;
            order.ReplaceLines(DomainModelSamples.Lines(itemId)).IsSuccess.ShouldBeTrue();
            Success(await order.InsertAsync(Session<ActivePurchaseOrder, PurchaseOrderId>(context)));
            (await item.DeleteAsync(Session<ActiveCatalogItem, CatalogItemId>(context))).IsSuccess.ShouldBeTrue();
            (await supplier.DeleteAsync(Session<ActiveSupplier, SupplierId>(context))).IsSuccess.ShouldBeTrue();
        }

        await using (var context = new ActivePurchasingDbContext(options))
        {
            (await ActiveCatalogItem.FindOneAsync(Session<ActiveCatalogItem, CatalogItemId>(context), itemId)).HasError<NotFoundError>().ShouldBeTrue();
            Success(await ActiveCatalogItem.FindAllAsync(Session<ActiveCatalogItem, CatalogItemId>(context))).ShouldBeEmpty();
            (await ActiveSupplier.FindOneAsync(Session<ActiveSupplier, SupplierId>(context), supplierId)).HasError<NotFoundError>().ShouldBeTrue();
            Success(await ActiveSupplier.FindAllAsync(Session<ActiveSupplier, SupplierId>(context))).ShouldBeEmpty();
            DomainModelSamples.AssertDeleted(await context.CatalogItems.SingleAsync());
            DomainModelSamples.AssertDeleted(await context.Suppliers.SingleAsync());
            var sut = Success(await ActivePurchaseOrder.FindOneAsync(Session<ActivePurchaseOrder, PurchaseOrderId>(context), orderId));
            sut.SupplierId.ShouldBe(supplierId);
            sut.Lines.ShouldAllBe(line => line.CatalogItemId == itemId);
            Success(await ActiveStock.FindOneAsync(Session<ActiveStock, StockId>(context), stockId)).CatalogItemId.ShouldBe(itemId);
            context.Model.FindEntityType(typeof(ActiveCatalogItem)).FindProperty("Deleted").ShouldBeNull();
            context.Model.FindEntityType(typeof(ActiveSupplier)).FindProperty("Deleted").ShouldBeNull();
        }
    }

    /// <summary>Merges a detached replacement collection through ActiveEntity without a repository.</summary>
    /// <example><code>await suite.Update_DetachedLineReplacement_MergesOwnedRows(DomainModelProvider.SqlServer);</code></example>
    [Theory]
    [InlineData(DomainModelProvider.SqlServer)]
    [InlineData(DomainModelProvider.PostgreSql)]
    [InlineData(DomainModelProvider.Sqlite)]
    public async Task Update_DetachedLineReplacement_MergesOwnedRows(DomainModelProvider provider)
    {
        var options = fixture.CreateOptions<ActivePurchasingDbContext>(provider);
        var itemId = CatalogItemId.Create("CAT-1024");
        var supplierId = SupplierId.Create("SUP-2048");
        ActivePurchaseOrder order;
        await using (var context = new ActivePurchasingDbContext(options))
        {
            await context.Database.EnsureCreatedAsync();
            var supplier = ActiveSupplier.Register(supplierId, "Harbor Supplies", 250m).Value;
            Success(await supplier.InsertAsync(Session<ActiveSupplier, SupplierId>(context)));
            var item = ActiveCatalogItem.Register(itemId, Sku.Create("SKU-1024").Value, "Tape").Value;
            Success(await item.InsertAsync(Session<ActiveCatalogItem, CatalogItemId>(context)));
            order = ActivePurchaseOrder.CreateDraft(PurchaseOrderId.Create(Guid.NewGuid()), supplierId).Value;
            order.ReplaceLines(DomainModelSamples.Lines(itemId)).IsSuccess.ShouldBeTrue();
            Success(await order.InsertAsync(Session<ActivePurchaseOrder, PurchaseOrderId>(context)));
        }

        var replacement = new ProposedLine(PurchaseOrderLineId.Create(Guid.NewGuid()), itemId, 9, 3.25m);
        order.ReplaceLines([replacement]).IsSuccess.ShouldBeTrue();
        await using (var context = new ActivePurchasingDbContext(options))
            Success(await order.UpdateAsync(Session<ActivePurchaseOrder, PurchaseOrderId>(context)));
        await using (var context = new ActivePurchasingDbContext(options))
        {
            var sut = Success(await ActivePurchaseOrder.FindOneAsync(Session<ActivePurchaseOrder, PurchaseOrderId>(context), order.Id));
            sut.Lines.ShouldHaveSingleItem().Id.ShouldBe(replacement.Id);
            sut.Lines[0].Quantity.Value.ShouldBe(9);
            sut.Lines[0].Position.ShouldBe(0);
            (await context.Database.SqlQueryRaw<int>("SELECT CAST(COUNT(*) AS INTEGER) AS \"Value\" FROM \"PurchaseOrderLines\"").SingleAsync()).ShouldBe(1);
        }
    }

    /// <summary>Returns failures for duplicate normalized SKUs and nonexistent catalog references.</summary>
    /// <example><code>await suite.Constraints_UniqueSkuAndReferences_RejectInvalidWrites(DomainModelProvider.SqlServer);</code></example>
    [Theory]
    [InlineData(DomainModelProvider.SqlServer)]
    [InlineData(DomainModelProvider.PostgreSql)]
    [InlineData(DomainModelProvider.Sqlite)]
    public async Task Constraints_UniqueSkuAndReferences_RejectInvalidWrites(DomainModelProvider provider)
    {
        var options = fixture.CreateOptions<ActivePurchasingDbContext>(provider);
        await using (var context = new ActivePurchasingDbContext(options))
        {
            await context.Database.EnsureCreatedAsync();
            var first = ActiveCatalogItem.Register(CatalogItemId.Create("CAT-1"), Sku.Create("TAPE-50").Value, "Tape").Value;
            Success(await first.InsertAsync(Session<ActiveCatalogItem, CatalogItemId>(context)));
        }

        await using (var context = new ActivePurchasingDbContext(options))
        {
            var duplicate = ActiveCatalogItem.Register(CatalogItemId.Create("CAT-2"), Sku.Create(" tape-50 ").Value, "Duplicate").Value;
            var result = await duplicate.InsertAsync(Session<ActiveCatalogItem, CatalogItemId>(context));
            result.IsFailure.ShouldBeTrue(result.ToString());
            result.Errors.ShouldNotBeEmpty();
        }

        await using (var context = new ActivePurchasingDbContext(options))
        {
            var dangling = ActiveStock.Register(StockId.Create(Guid.NewGuid()), CatalogItemId.Create("MISSING")).Value;
            (await dangling.InsertAsync(Session<ActiveStock, StockId>(context))).IsFailure.ShouldBeTrue();
        }

        await using (var context = new ActivePurchasingDbContext(options))
        {
            var stored = Success(await ActiveCatalogItem.FindAllAsync(Session<ActiveCatalogItem, CatalogItemId>(context)));
            stored.ShouldHaveSingleItem().Id.ShouldBe(CatalogItemId.Create("CAT-1"));
            Success(await ActiveStock.FindAllAsync(Session<ActiveStock, StockId>(context))).ShouldBeEmpty();
        }
    }

    /// <summary>Rejects stale supplier updates or audit deletions without losing the winning terms.</summary>
    /// <example><code>await suite.Concurrency_StaleSupplier_RejectsLostUpdate(DomainModelProvider.SqlServer, false);</code></example>
    [Theory]
    [InlineData(DomainModelProvider.SqlServer, false)]
    [InlineData(DomainModelProvider.SqlServer, true)]
    [InlineData(DomainModelProvider.PostgreSql, false)]
    [InlineData(DomainModelProvider.PostgreSql, true)]
    [InlineData(DomainModelProvider.Sqlite, false)]
    [InlineData(DomainModelProvider.Sqlite, true)]
    public async Task Concurrency_StaleSupplier_RejectsLostUpdate(DomainModelProvider provider, bool deleteStale)
    {
        var options = fixture.CreateOptions<ActivePurchasingDbContext>(provider);
        var id = SupplierId.Create("SUP-2048");
        await using (var context = new ActivePurchasingDbContext(options))
        {
            await context.Database.EnsureCreatedAsync();
            var supplier = ActiveSupplier.Register(id, "Harbor Supplies", 25m).Value;
            Success(await supplier.InsertAsync(Session<ActiveSupplier, SupplierId>(context)));
        }

        await using var first = new ActivePurchasingDbContext(options);
        await using var second = new ActivePurchasingDbContext(options);
        var winner = Success(await ActiveSupplier.FindOneAsync(Session<ActiveSupplier, SupplierId>(first), id));
        var stale = Success(await ActiveSupplier.FindOneAsync(Session<ActiveSupplier, SupplierId>(second), id));
        var originalVersion = stale.ConcurrencyVersion;
        originalVersion.ShouldNotBe(Guid.Empty);
        winner.ChangeLimit(100m).IsSuccess.ShouldBeTrue();
        var saved = Success(await winner.UpdateAsync(Session<ActiveSupplier, SupplierId>(first)));
        saved.ConcurrencyVersion.ShouldNotBe(originalVersion);
        if (deleteStale)
        {
            (await stale.DeleteAsync(Session<ActiveSupplier, SupplierId>(second))).HasError<ConcurrencyError>().ShouldBeTrue();
        }
        else
        {
            stale.ChangeLimit(200m).IsSuccess.ShouldBeTrue();
            (await stale.UpdateAsync(Session<ActiveSupplier, SupplierId>(second))).HasError<ConcurrencyError>().ShouldBeTrue();
        }

        await using var reader = new ActivePurchasingDbContext(options);
        var stored = Success(await ActiveSupplier.FindOneAsync(Session<ActiveSupplier, SupplierId>(reader), id));
        stored.Terms.OrderLimitsEur.Max.ShouldBe(100m);
        stored.ConcurrencyVersion.ShouldBe(saved.ConcurrencyVersion);
        stored.AuditState.IsDeleted().ShouldBeFalse();
    }

    /// <summary>Rejects stale native catalog edits and audit deletions without losing the winning SKU or hiding its row.</summary>
    /// <example><code>await suite.Concurrency_StaleCatalogWrite_PreservesWinningEdit(DomainModelProvider.SqlServer, false);</code></example>
    [Theory]
    [InlineData(DomainModelProvider.SqlServer, false)]
    [InlineData(DomainModelProvider.SqlServer, true)]
    [InlineData(DomainModelProvider.PostgreSql, false)]
    [InlineData(DomainModelProvider.PostgreSql, true)]
    [InlineData(DomainModelProvider.Sqlite, false)]
    [InlineData(DomainModelProvider.Sqlite, true)]
    public async Task Concurrency_StaleCatalogWrite_PreservesWinningEdit(DomainModelProvider provider, bool deleteStale)
    {
        var options = fixture.CreateOptions<ActivePurchasingDbContext>(provider);
        var id = CatalogItemId.Create("CAT-1024");
        await using (var context = new ActivePurchasingDbContext(options))
        {
            await context.Database.EnsureCreatedAsync();
            var item = ActiveCatalogItem.Register(id, Sku.Create("SKU-1024").Value, "Tape").Value;
            Success(await item.InsertAsync(Session<ActiveCatalogItem, CatalogItemId>(context)));
        }

        await using var first = new ActivePurchasingDbContext(options);
        await using var second = new ActivePurchasingDbContext(options);
        var winner = Success(await ActiveCatalogItem.FindOneAsync(Session<ActiveCatalogItem, CatalogItemId>(first), id));
        var stale = Success(await ActiveCatalogItem.FindOneAsync(Session<ActiveCatalogItem, CatalogItemId>(second), id));
        var originalVersion = stale.ConcurrencyVersion;
        originalVersion.ShouldNotBe(Guid.Empty);
        winner.ChangeSku(Sku.Create("TAPE-CLEAR-50").Value).IsSuccess.ShouldBeTrue();
        var saved = Success(await winner.UpdateAsync(Session<ActiveCatalogItem, CatalogItemId>(first)));
        saved.ConcurrencyVersion.ShouldNotBe(originalVersion);
        if (deleteStale)
        {
            (await stale.DeleteAsync(Session<ActiveCatalogItem, CatalogItemId>(second))).HasError<ConcurrencyError>().ShouldBeTrue();
        }
        else
        {
            stale.Rename("Stale name").IsSuccess.ShouldBeTrue();
            (await stale.UpdateAsync(Session<ActiveCatalogItem, CatalogItemId>(second))).HasError<ConcurrencyError>().ShouldBeTrue();
        }

        await using var reader = new ActivePurchasingDbContext(options);
        var stored = Success(await ActiveCatalogItem.FindOneAsync(Session<ActiveCatalogItem, CatalogItemId>(reader), id));
        stored.Sku.Value.ShouldBe("TAPE-CLEAR-50");
        stored.Name.ShouldBe("Tape");
        stored.ConcurrencyVersion.ShouldBe(saved.ConcurrencyVersion);
        stored.AuditState.IsDeleted().ShouldBeFalse();
    }

    /// <summary>Rejects a stale native count update or audit deletion without losing the first committed stock count.</summary>
    /// <example><code>await suite.Concurrency_StaleStockCount_PreservesWinningCount(DomainModelProvider.SqlServer, false);</code></example>
    [Theory]
    [InlineData(DomainModelProvider.SqlServer, false)]
    [InlineData(DomainModelProvider.SqlServer, true)]
    [InlineData(DomainModelProvider.PostgreSql, false)]
    [InlineData(DomainModelProvider.PostgreSql, true)]
    [InlineData(DomainModelProvider.Sqlite, false)]
    [InlineData(DomainModelProvider.Sqlite, true)]
    public async Task Concurrency_StaleStockCount_PreservesWinningCount(DomainModelProvider provider, bool deleteStale)
    {
        var options = fixture.CreateOptions<ActivePurchasingDbContext>(provider);
        var id = StockId.Create(Guid.NewGuid());
        var itemId = CatalogItemId.Create("CAT-1024");
        await using (var context = new ActivePurchasingDbContext(options))
        {
            await context.Database.EnsureCreatedAsync();
            var item = ActiveCatalogItem.Register(itemId, Sku.Create("SKU-1024").Value, "Tape").Value;
            Success(await item.InsertAsync(Session<ActiveCatalogItem, CatalogItemId>(context)));
            var stock = ActiveStock.Register(id, itemId).Value;
            Success(await stock.InsertAsync(Session<ActiveStock, StockId>(context)));
        }

        await using var first = new ActivePurchasingDbContext(options);
        await using var second = new ActivePurchasingDbContext(options);
        var winner = Success(await ActiveStock.FindOneAsync(Session<ActiveStock, StockId>(first), id));
        var stale = Success(await ActiveStock.FindOneAsync(Session<ActiveStock, StockId>(second), id));
        var originalVersion = stale.ConcurrencyVersion;
        originalVersion.ShouldNotBe(Guid.Empty);
        winner.RecordCount(10).IsSuccess.ShouldBeTrue();
        var saved = Success(await winner.UpdateAsync(Session<ActiveStock, StockId>(first)));
        saved.ConcurrencyVersion.ShouldNotBe(originalVersion);
        if (deleteStale)
        {
            (await stale.DeleteAsync(Session<ActiveStock, StockId>(second))).HasError<ConcurrencyError>().ShouldBeTrue();
        }
        else
        {
            stale.RecordCount(20).IsSuccess.ShouldBeTrue();
            (await stale.UpdateAsync(Session<ActiveStock, StockId>(second))).HasError<ConcurrencyError>().ShouldBeTrue();
        }

        await using var reader = new ActivePurchasingDbContext(options);
        var stored = Success(await ActiveStock.FindOneAsync(Session<ActiveStock, StockId>(reader), id));
        stored.OnHand.Value.ShouldBe(10);
        stored.ConcurrencyVersion.ShouldBe(saved.ConcurrencyVersion);
        stored.AuditState.IsDeleted().ShouldBeFalse();
    }

    /// <summary>Protects owned receipt balances against native stale receipts and audit deletions.</summary>
    /// <example><code>await suite.Concurrency_StaleReceipt_PreservesWinningOwnedLines(DomainModelProvider.SqlServer, false);</code></example>
    [Theory]
    [InlineData(DomainModelProvider.SqlServer, false)]
    [InlineData(DomainModelProvider.SqlServer, true)]
    [InlineData(DomainModelProvider.PostgreSql, false)]
    [InlineData(DomainModelProvider.PostgreSql, true)]
    [InlineData(DomainModelProvider.Sqlite, false)]
    [InlineData(DomainModelProvider.Sqlite, true)]
    public async Task Concurrency_StaleReceipt_PreservesWinningOwnedLines(DomainModelProvider provider, bool deleteStale)
    {
        var options = fixture.CreateOptions<ActivePurchasingDbContext>(provider);
        var id = PurchaseOrderId.Create(Guid.NewGuid());
        var supplierId = SupplierId.Create("SUP-2048");
        var itemId = CatalogItemId.Create("CAT-1024");
        var lines = DomainModelSamples.Lines(itemId);
        await using (var context = new ActivePurchasingDbContext(options))
        {
            await context.Database.EnsureCreatedAsync();
            var supplier = ActiveSupplier.Register(supplierId, "Harbor Supplies", 250m).Value;
            Success(await supplier.InsertAsync(Session<ActiveSupplier, SupplierId>(context)));
            var item = ActiveCatalogItem.Register(itemId, Sku.Create("SKU-1024").Value, "Tape").Value;
            Success(await item.InsertAsync(Session<ActiveCatalogItem, CatalogItemId>(context)));
            var order = ActivePurchaseOrder.CreateDraft(id, supplierId).Value;
            order.ReplaceLines(lines).IsSuccess.ShouldBeTrue();
            order.Submit().IsSuccess.ShouldBeTrue();
            order.Approve().IsSuccess.ShouldBeTrue();
            order.Receive(lines[0].Id, 1).IsSuccess.ShouldBeTrue();
            Success(await order.InsertAsync(Session<ActivePurchaseOrder, PurchaseOrderId>(context)));
        }

        await using var first = new ActivePurchasingDbContext(options);
        await using var second = new ActivePurchasingDbContext(options);
        var winner = Success(await ActivePurchaseOrder.FindOneAsync(Session<ActivePurchaseOrder, PurchaseOrderId>(first), id));
        var stale = Success(await ActivePurchaseOrder.FindOneAsync(Session<ActivePurchaseOrder, PurchaseOrderId>(second), id));
        var originalVersion = stale.ConcurrencyVersion;
        originalVersion.ShouldNotBe(Guid.Empty);
        winner.Receive(lines[1].Id, 1).IsSuccess.ShouldBeTrue();
        var saved = Success(await winner.UpdateAsync(Session<ActivePurchaseOrder, PurchaseOrderId>(first)));
        saved.ConcurrencyVersion.ShouldNotBe(originalVersion);
        if (deleteStale)
        {
            (await stale.DeleteAsync(Session<ActivePurchaseOrder, PurchaseOrderId>(second))).HasError<ConcurrencyError>().ShouldBeTrue();
        }
        else
        {
            stale.Receive(lines[0].Id, 1).IsSuccess.ShouldBeTrue();
            winner.Status.ShouldBeSameAs(PurchaseOrderStatus.PartiallyReceived);
            stale.Status.ShouldBeSameAs(winner.Status);
            (await stale.UpdateAsync(Session<ActivePurchaseOrder, PurchaseOrderId>(second))).HasError<ConcurrencyError>().ShouldBeTrue();
        }

        await using var reader = new ActivePurchasingDbContext(options);
        var stored = Success(await ActivePurchaseOrder.FindOneAsync(Session<ActivePurchaseOrder, PurchaseOrderId>(reader), id));
        stored.Status.ShouldBeSameAs(PurchaseOrderStatus.PartiallyReceived);
        stored.Lines[0].RemainingUnits.ShouldBe(1);
        stored.Lines[1].RemainingUnits.ShouldBe(2);
        stored.ConcurrencyVersion.ShouldBe(saved.ConcurrencyVersion);
        stored.AuditState.IsDeleted().ShouldBeFalse();
    }

    /// <summary>Detects any drift in the generated ActiveEntity model or its source mappings.</summary>
    /// <example><code>DomainModelSamples.AssertSynchronizedSources();</code></example>
    [Fact]
    public void ModelAndMappings_ActiveVariant_MatchesReferenceSources() => DomainModelSamples.AssertSynchronizedSources();

    private static ActiveEntityContext<T, TId> Session<T, TId>(ActivePurchasingDbContext context) where T : ActiveEntity<T, TId>, IAuditable =>
        new(new EntityFrameworkActiveEntityProvider<T, TId, ActivePurchasingDbContext>(context, options => options.GenericMergeStrategy()),
            [new ActiveEntityAuditStateBehavior<T>(new ActiveEntityAuditStateBehaviorOptions
            {
                AuditUserIdentity = "buyer",
                SoftDeleteEnabled = true
            })]);

    private static T Success<T>(Result<T> result)
    {
        result.IsSuccess.ShouldBeTrue(result.ToString());
        return result.Value;
    }
}
