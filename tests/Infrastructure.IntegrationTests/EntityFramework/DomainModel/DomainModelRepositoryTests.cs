// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.DomainModel;

using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Repositories;
using BridgingIT.DevKit.Infrastructure.EntityFramework.Repositories;
using Fictional.Catalog;
using Fictional.Inventory;
using Fictional.Persistence;
using Fictional.Purchasing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

/// <summary>Qualifies the complete documented model through generic repositories against SQL Server, PostgreSQL, and SQLite.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~DomainModelRepositoryTests</code></example>
[IntegrationTest("Infrastructure")]
[Collection(nameof(DomainModelPersistenceCollection))]
public sealed class DomainModelRepositoryTests(DomainModelPersistenceFixture fixture)
{
    /// <summary>Detects any difference between the documented definitions and the persisted reference model.</summary>
    /// <example><code>DomainModelSamples.AssertSynchronizedDocumentation();</code></example>
    [Fact]
    public void ModelAndMappings_Documentation_MatchesReferenceSources() => DomainModelSamples.AssertSynchronizedDocumentation();

    /// <summary>Refuses unit prices outside the common decimal(28,12) storage contract on every provider.</summary>
    /// <example><code>PurchasingValueConversions.UnitPrice(12.123456789012m);</code></example>
    [Fact]
    public void UnitPrice_StorageBounds_RejectsSilentRounding()
    {
        PurchasingValueConversions.UnitPrice(12.123456789012m).ShouldBe(12.123456789012m);
        Should.Throw<InvalidOperationException>(() => PurchasingValueConversions.UnitPrice(0.0000000000001m));
        Should.Throw<InvalidOperationException>(() => PurchasingValueConversions.UnitPrice(10000000000000000m));
    }

    /// <summary>Persists all aggregates, reloads through fresh contexts, continues receipts, and deletes the complete graph.</summary>
    /// <example><code>await suite.Crud_CompleteModel_PreservesValuesReferencesAndLifecycle(DomainModelProvider.SqlServer);</code></example>
    [Theory]
    [InlineData(DomainModelProvider.SqlServer)]
    [InlineData(DomainModelProvider.PostgreSql)]
    [InlineData(DomainModelProvider.Sqlite)]
    public async Task Crud_CompleteModel_PreservesValuesReferencesAndLifecycle(DomainModelProvider provider)
    {
        var options = fixture.CreateOptions<PurchasingDbContext>(provider);
        var supplierId = SupplierId.Create("SUP-2048");
        var itemId = CatalogItemId.Create("CAT-1024");
        var orderId = PurchaseOrderId.Create(Guid.NewGuid());
        var stockId = StockId.Create(Guid.NewGuid());
        var lines = DomainModelSamples.Lines(itemId);
        await using (var context = new PurchasingDbContext(options))
        {
            await context.Database.EnsureCreatedAsync();
            var supplier = Supplier.Register(supplierId, " Harbor Supplies ", 250m).Value;
            supplier.ChangeContactEmail(" Buyer@Supplier.Example ").IsSuccess.ShouldBeTrue();
            supplier.AuditState.SetCreated("buyer", "Supplier onboarding");
            supplier.AuditState.SetUpdated("buyer", "Limit; verified");
            await Repo<Supplier>(context).InsertAsync(supplier);
            supplier.ConcurrencyVersion.ShouldNotBe(Guid.Empty);
            await Repo<CatalogItem>(context).InsertAsync(CatalogItem.Register(itemId, Sku.Create("sku-1024").Value, "Packing tape").Value);
            var stock = Stock.Register(stockId, itemId).Value;
            stock.RecordCount(7).IsSuccess.ShouldBeTrue();
            await Repo<Stock>(context).InsertAsync(stock);
            var order = PurchaseOrder.CreateDraft(orderId, supplierId).Value;
            order.ReplaceLines(lines).IsSuccess.ShouldBeTrue();
            order.PlanDelivery(DomainModelSamples.Delivery()).IsSuccess.ShouldBeTrue();
            order.AcceptOffer(DomainModelSamples.Offer()).IsSuccess.ShouldBeTrue();
            await Repo<PurchaseOrder>(context).InsertAsync(order);
        }

        await using (var context = new PurchasingDbContext(options))
        {
            var supplier = await Repo<Supplier>(context).FindOneAsync(supplierId);
            supplier.Name.Value.ShouldBe("Harbor Supplies");
            supplier.ContactEmail.Value.ShouldBe("buyer@supplier.example");
            supplier.Terms.SupplierId.ShouldBe(supplierId);
            supplier.Terms.OrderLimitsEur.Max.ShouldBe(250m);
            supplier.AuditState.CreatedBy.ShouldBe("buyer");
            DomainModelSamples.AssertCreated(supplier);
            supplier.AuditState.UpdatedReasons.ShouldContain(reason => reason.Contains("Limit; verified"));
            var item = await Repo<CatalogItem>(context).FindOneAsync(new Specification<CatalogItem>(item => item.Sku == Sku.Create("SKU-1024").Value));
            item.Id.ShouldBe(itemId);
            DomainModelSamples.AssertCreated(item);
            item.ChangeSku(Sku.Create("TAPE-CLEAR-50").Value).IsSuccess.ShouldBeTrue();
            await Repo<CatalogItem>(context).UpdateAsync(item);
            var stock = await Repo<Stock>(context).FindOneAsync(stockId);
            stock.CatalogItemId.ShouldBe(itemId);
            stock.OnHand.Value.ShouldBe(7);
            DomainModelSamples.AssertCreated(stock);
            stock.RecordCount(0).IsSuccess.ShouldBeTrue();
            await Repo<Stock>(context).UpdateAsync(stock);
            var sut = await Repo<PurchaseOrder>(context).FindOneAsync(orderId);
            sut.SupplierId.ShouldBe(supplierId);
            DomainModelSamples.AssertCreated(sut);
            sut.Lines.Count.ShouldBe(2);
            sut.Lines.Select(line => line.Id).ShouldBe(lines.Select(line => line.Id));
            sut.Lines.Single(line => line.Id == lines[0].Id).UnitPriceEur.ShouldBe(12.123456789012m);
            sut.Lines.ShouldAllBe(line => line.CatalogItemId == itemId);
            sut.DomainEvents.GetAll().ShouldBeEmpty();
            DomainModelSamples.AssertValues(sut.Delivery, sut.Offer);
            sut.Submit().IsSuccess.ShouldBeTrue();
            sut.Approve().IsSuccess.ShouldBeTrue();
            sut.Receive(lines[0].Id, 1).IsSuccess.ShouldBeTrue();
            await Repo<PurchaseOrder>(context).UpdateAsync(sut);
        }

        await using (var context = new PurchasingDbContext(options))
        {
            var orders = Repo<PurchaseOrder>(context);
            var matches = await orders.FindAllAsync(new PurchaseOrdersByStatusSpecification(PurchaseOrderStatus.PartiallyReceived));
            var sut = matches.ShouldHaveSingleItem();
            sut.Id.ShouldBe(orderId);
            sut.Status.ShouldBeSameAs(PurchaseOrderStatus.PartiallyReceived);
            DomainModelSamples.AssertUpdated(sut);
            sut.Lines.Single(line => line.Id == lines[0].Id).RemainingUnits.ShouldBe(1);
            sut.Receive(lines[0].Id, 1).IsSuccess.ShouldBeTrue();
            sut.Receive(lines[1].Id, 3).IsSuccess.ShouldBeTrue();
            await orders.UpdateAsync(sut);
        }

        await using (var context = new PurchasingDbContext(options))
        {
            var sut = await Repo<PurchaseOrder>(context).FindOneAsync(orderId);
            sut.Status.ShouldBeSameAs(PurchaseOrderStatus.Received);
            DomainModelSamples.AssertUpdated(sut);
            sut.Lines.ShouldAllBe(line => line.RemainingUnits == 0);
            (await Repo<CatalogItem>(context).FindOneAsync(itemId)).Sku.Value.ShouldBe("TAPE-CLEAR-50");
            var stock = await Repo<Stock>(context).FindOneAsync(stockId);
            stock.OnHand.Value.ShouldBe(0);
            DomainModelSamples.AssertUpdated(stock);
            await Repo<PurchaseOrder>(context).DeleteAsync(sut);
            await Repo<Stock>(context).DeleteAsync(stockId);
            await Repo<CatalogItem>(context).DeleteAsync(itemId);
            await Repo<Supplier>(context).DeleteAsync(supplierId);
        }

        await using (var context = new PurchasingDbContext(options))
        {
            (await Repo<PurchaseOrder>(context).FindAllAsync()).ShouldBeEmpty();
            (await Repo<Stock>(context).FindAllAsync()).ShouldBeEmpty();
            (await Repo<CatalogItem>(context).FindAllAsync()).ShouldBeEmpty();
            (await Repo<Supplier>(context).FindAllAsync()).ShouldBeEmpty();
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
            await Repo<Supplier>(context).UpdateAsync(retainedSupplier);
            retainedItem.AuditState.SetUndeleted();
            await Repo<CatalogItem>(context).UpdateAsync(retainedItem);
            retainedOrder.AuditState.SetUndeleted();
            await Repo<PurchaseOrder>(context).UpdateAsync(retainedOrder);
            retainedStock.AuditState.SetUndeleted();
            await Repo<Stock>(context).UpdateAsync(retainedStock);
        }

        await using (var context = new PurchasingDbContext(options))
        {
            DomainModelSamples.AssertRestored(await Repo<Supplier>(context).FindOneAsync(supplierId));
            DomainModelSamples.AssertRestored(await Repo<CatalogItem>(context).FindOneAsync(itemId));
            var order = await Repo<PurchaseOrder>(context).FindOneAsync(orderId);
            DomainModelSamples.AssertRestored(order);
            order.Lines.Count.ShouldBe(2);
            order.Lines.ShouldAllBe(line => line.RemainingUnits == 0);
            DomainModelSamples.AssertValues(order.Delivery, order.Offer);
            var stock = await Repo<Stock>(context).FindOneAsync(stockId);
            DomainModelSamples.AssertRestored(stock);
            stock.OnHand.Value.ShouldBe(0);
        }
    }

    /// <summary>Retains audited suppliers and catalog items while existing orders and stock still reference them.</summary>
    /// <example><code>await suite.Delete_ReferencedAuditableRoots_PreservesReferencesAndAuditState(DomainModelProvider.SqlServer);</code></example>
    [Theory]
    [InlineData(DomainModelProvider.SqlServer)]
    [InlineData(DomainModelProvider.PostgreSql)]
    [InlineData(DomainModelProvider.Sqlite)]
    public async Task Delete_ReferencedAuditableRoots_PreservesReferencesAndAuditState(DomainModelProvider provider)
    {
        var options = fixture.CreateOptions<PurchasingDbContext>(provider);
        var supplierId = SupplierId.Create("SUP-2048");
        var itemId = CatalogItemId.Create("CAT-1024");
        var orderId = PurchaseOrderId.Create(Guid.NewGuid());
        var stockId = StockId.Create(Guid.NewGuid());
        await using (var context = new PurchasingDbContext(options))
        {
            await context.Database.EnsureCreatedAsync();
            await Repo<Supplier>(context).InsertAsync(Supplier.Register(supplierId, "Harbor Supplies", 250m).Value);
            await Repo<CatalogItem>(context).InsertAsync(CatalogItem.Register(itemId, Sku.Create("SKU-1024").Value, "Tape").Value);
            await Repo<Stock>(context).InsertAsync(Stock.Register(stockId, itemId).Value);
            var order = PurchaseOrder.CreateDraft(orderId, supplierId).Value;
            order.ReplaceLines(DomainModelSamples.Lines(itemId)).IsSuccess.ShouldBeTrue();
            await Repo<PurchaseOrder>(context).InsertAsync(order);
            (await Repo<CatalogItem>(context).DeleteAsync(itemId)).ShouldBe(RepositoryActionResult.Deleted);
            (await Repo<Supplier>(context).DeleteAsync(supplierId)).ShouldBe(RepositoryActionResult.Deleted);
        }

        await using (var context = new PurchasingDbContext(options))
        {
            (await Repo<CatalogItem>(context).FindOneAsync(itemId)).ShouldBeNull();
            (await Repo<CatalogItem>(context).FindAllAsync()).ShouldBeEmpty();
            (await Repo<Supplier>(context).FindOneAsync(supplierId)).ShouldBeNull();
            (await Repo<Supplier>(context).FindAllAsync()).ShouldBeEmpty();
            DomainModelSamples.AssertDeleted(await context.CatalogItems.SingleAsync());
            DomainModelSamples.AssertDeleted(await context.Suppliers.SingleAsync());
            var sut = await Repo<PurchaseOrder>(context).FindOneAsync(orderId);
            sut.SupplierId.ShouldBe(supplierId);
            sut.Lines.ShouldAllBe(line => line.CatalogItemId == itemId);
            (await Repo<Stock>(context).FindOneAsync(stockId)).CatalogItemId.ShouldBe(itemId);
            context.Model.FindEntityType(typeof(CatalogItem)).FindProperty("Deleted").ShouldBeNull();
            context.Model.FindEntityType(typeof(Supplier)).FindProperty("Deleted").ShouldBeNull();
        }
    }

    /// <summary>Replaces a detached owned collection without retaining removed rows or losing newly assigned children.</summary>
    /// <example><code>await suite.Update_DetachedLineReplacement_MergesOwnedRows(DomainModelProvider.SqlServer);</code></example>
    [Theory]
    [InlineData(DomainModelProvider.SqlServer)]
    [InlineData(DomainModelProvider.PostgreSql)]
    [InlineData(DomainModelProvider.Sqlite)]
    public async Task Update_DetachedLineReplacement_MergesOwnedRows(DomainModelProvider provider)
    {
        var options = fixture.CreateOptions<PurchasingDbContext>(provider);
        var itemId = CatalogItemId.Create("CAT-1024");
        var supplierId = SupplierId.Create("SUP-2048");
        PurchaseOrder order;
        await using (var context = new PurchasingDbContext(options))
        {
            await context.Database.EnsureCreatedAsync();
            await Repo<Supplier>(context).InsertAsync(Supplier.Register(supplierId, "Harbor Supplies", 250m).Value);
            await Repo<CatalogItem>(context).InsertAsync(CatalogItem.Register(itemId, Sku.Create("SKU-1024").Value, "Tape").Value);
            order = PurchaseOrder.CreateDraft(PurchaseOrderId.Create(Guid.NewGuid()), supplierId).Value;
            order.ReplaceLines(DomainModelSamples.Lines(itemId)).IsSuccess.ShouldBeTrue();
            await Repo<PurchaseOrder>(context).InsertAsync(order);
        }

        var replacement = new ProposedLine(PurchaseOrderLineId.Create(Guid.NewGuid()), itemId, 9, 3.25m);
        order.ReplaceLines([replacement]).IsSuccess.ShouldBeTrue();
        await using (var context = new PurchasingDbContext(options)) await Repo<PurchaseOrder>(context).UpdateAsync(order);
        await using (var context = new PurchasingDbContext(options))
        {
            var sut = await Repo<PurchaseOrder>(context).FindOneAsync(order.Id);
            sut.Lines.ShouldHaveSingleItem().Id.ShouldBe(replacement.Id);
            sut.Lines[0].Quantity.Value.ShouldBe(9);
            sut.Lines[0].Position.ShouldBe(0);
            (await context.Database.SqlQueryRaw<int>("SELECT CAST(COUNT(*) AS INTEGER) AS \"Value\" FROM \"PurchaseOrderLines\"").SingleAsync()).ShouldBe(1);
        }
    }

    /// <summary>Enforces normalized SKU uniqueness and real foreign-key references in every provider.</summary>
    /// <example><code>await suite.Constraints_UniqueSkuAndReferences_RejectInvalidWrites(DomainModelProvider.SqlServer);</code></example>
    [Theory]
    [InlineData(DomainModelProvider.SqlServer)]
    [InlineData(DomainModelProvider.PostgreSql)]
    [InlineData(DomainModelProvider.Sqlite)]
    public async Task Constraints_UniqueSkuAndReferences_RejectInvalidWrites(DomainModelProvider provider)
    {
        var options = fixture.CreateOptions<PurchasingDbContext>(provider);
        await using (var context = new PurchasingDbContext(options))
        {
            await context.Database.EnsureCreatedAsync();
            await Repo<CatalogItem>(context).InsertAsync(CatalogItem.Register(CatalogItemId.Create("CAT-1"), Sku.Create("TAPE-50").Value, "Tape").Value);
        }

        await using (var context = new PurchasingDbContext(options))
            await Should.ThrowAsync<DbUpdateException>(() => Repo<CatalogItem>(context).InsertAsync(
                CatalogItem.Register(CatalogItemId.Create("CAT-2"), Sku.Create(" tape-50 ").Value, "Duplicate").Value));
        await using (var context = new PurchasingDbContext(options))
            await Should.ThrowAsync<DbUpdateException>(() => Repo<Stock>(context).InsertAsync(
                Stock.Register(StockId.Create(Guid.NewGuid()), CatalogItemId.Create("MISSING")).Value));
    }

    /// <summary>Rejects a supplier update or audit deletion based on an outdated persisted concurrency token.</summary>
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
        var options = fixture.CreateOptions<PurchasingDbContext>(provider);
        var id = SupplierId.Create("SUP-2048");
        await using (var context = new PurchasingDbContext(options))
        {
            await context.Database.EnsureCreatedAsync();
            await Repo<Supplier>(context).InsertAsync(Supplier.Register(id, "Harbor Supplies", 25m).Value);
        }

        await using var first = new PurchasingDbContext(options);
        await using var second = new PurchasingDbContext(options);
        var winner = await Repo<Supplier>(first).FindOneAsync(id);
        var stale = await Repo<Supplier>(second).FindOneAsync(id);
        var originalVersion = stale.ConcurrencyVersion;
        originalVersion.ShouldNotBe(Guid.Empty);
        winner.ChangeLimit(100m).IsSuccess.ShouldBeTrue();
        var saved = await Repo<Supplier>(first).UpdateAsync(winner);
        saved.ConcurrencyVersion.ShouldNotBe(originalVersion);
        if (deleteStale)
        {
            await Should.ThrowAsync<DbUpdateConcurrencyException>(() => Repo<Supplier>(second).DeleteAsync(stale));
        }
        else
        {
            stale.ChangeLimit(200m).IsSuccess.ShouldBeTrue();
            await Should.ThrowAsync<DbUpdateConcurrencyException>(() => Repo<Supplier>(second).UpdateAsync(stale));
        }

        await using var reader = new PurchasingDbContext(options);
        var stored = await Repo<Supplier>(reader).FindOneAsync(id);
        stored.Terms.OrderLimitsEur.Max.ShouldBe(100m);
        stored.ConcurrencyVersion.ShouldBe(saved.ConcurrencyVersion);
        stored.AuditState.IsDeleted().ShouldBeFalse();
    }

    /// <summary>Rejects a stale catalog edit or audit deletion without losing the winning SKU or hiding its row.</summary>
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
        var options = fixture.CreateOptions<PurchasingDbContext>(provider);
        var id = CatalogItemId.Create("CAT-1024");
        await using (var context = new PurchasingDbContext(options))
        {
            await context.Database.EnsureCreatedAsync();
            await Repo<CatalogItem>(context).InsertAsync(CatalogItem.Register(id, Sku.Create("SKU-1024").Value, "Tape").Value);
        }

        await using var first = new PurchasingDbContext(options);
        await using var second = new PurchasingDbContext(options);
        var winner = await Repo<CatalogItem>(first).FindOneAsync(id);
        var stale = await Repo<CatalogItem>(second).FindOneAsync(id);
        var originalVersion = stale.ConcurrencyVersion;
        originalVersion.ShouldNotBe(Guid.Empty);
        winner.ChangeSku(Sku.Create("TAPE-CLEAR-50").Value).IsSuccess.ShouldBeTrue();
        var saved = await Repo<CatalogItem>(first).UpdateAsync(winner);
        saved.ConcurrencyVersion.ShouldNotBe(originalVersion);
        if (deleteStale)
        {
            await Should.ThrowAsync<DbUpdateConcurrencyException>(() => Repo<CatalogItem>(second).DeleteAsync(stale));
        }
        else
        {
            stale.Rename("Stale name").IsSuccess.ShouldBeTrue();
            await Should.ThrowAsync<DbUpdateConcurrencyException>(() => Repo<CatalogItem>(second).UpdateAsync(stale));
        }

        await using var reader = new PurchasingDbContext(options);
        var stored = await Repo<CatalogItem>(reader).FindOneAsync(id);
        stored.Sku.Value.ShouldBe("TAPE-CLEAR-50");
        stored.Name.ShouldBe("Tape");
        stored.ConcurrencyVersion.ShouldBe(saved.ConcurrencyVersion);
        stored.AuditState.IsDeleted().ShouldBeFalse();
    }

    /// <summary>Rejects a stale count update or audit deletion instead of losing the first committed stock count.</summary>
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
        var options = fixture.CreateOptions<PurchasingDbContext>(provider);
        var id = StockId.Create(Guid.NewGuid());
        var itemId = CatalogItemId.Create("CAT-1024");
        await using (var context = new PurchasingDbContext(options))
        {
            await context.Database.EnsureCreatedAsync();
            await Repo<CatalogItem>(context).InsertAsync(CatalogItem.Register(itemId, Sku.Create("SKU-1024").Value, "Tape").Value);
            await Repo<Stock>(context).InsertAsync(Stock.Register(id, itemId).Value);
        }

        await using var first = new PurchasingDbContext(options);
        await using var second = new PurchasingDbContext(options);
        var winner = await Repo<Stock>(first).FindOneAsync(id);
        var stale = await Repo<Stock>(second).FindOneAsync(id);
        var originalVersion = stale.ConcurrencyVersion;
        originalVersion.ShouldNotBe(Guid.Empty);
        winner.RecordCount(10).IsSuccess.ShouldBeTrue();
        var saved = await Repo<Stock>(first).UpdateAsync(winner);
        saved.ConcurrencyVersion.ShouldNotBe(originalVersion);
        if (deleteStale)
        {
            await Should.ThrowAsync<DbUpdateConcurrencyException>(() => Repo<Stock>(second).DeleteAsync(stale));
        }
        else
        {
            stale.RecordCount(20).IsSuccess.ShouldBeTrue();
            await Should.ThrowAsync<DbUpdateConcurrencyException>(() => Repo<Stock>(second).UpdateAsync(stale));
        }

        await using var reader = new PurchasingDbContext(options);
        var stored = await Repo<Stock>(reader).FindOneAsync(id);
        stored.OnHand.Value.ShouldBe(10);
        stored.ConcurrencyVersion.ShouldBe(saved.ConcurrencyVersion);
        stored.AuditState.IsDeleted().ShouldBeFalse();
    }

    /// <summary>Protects owned receipt balances against stale receipts and audit deletions.</summary>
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
        var options = fixture.CreateOptions<PurchasingDbContext>(provider);
        var id = PurchaseOrderId.Create(Guid.NewGuid());
        var supplierId = SupplierId.Create("SUP-2048");
        var itemId = CatalogItemId.Create("CAT-1024");
        var lines = DomainModelSamples.Lines(itemId);
        await using (var context = new PurchasingDbContext(options))
        {
            await context.Database.EnsureCreatedAsync();
            await Repo<Supplier>(context).InsertAsync(Supplier.Register(supplierId, "Harbor Supplies", 250m).Value);
            await Repo<CatalogItem>(context).InsertAsync(CatalogItem.Register(itemId, Sku.Create("SKU-1024").Value, "Tape").Value);
            var order = PurchaseOrder.CreateDraft(id, supplierId).Value;
            order.ReplaceLines(lines).IsSuccess.ShouldBeTrue();
            order.Submit().IsSuccess.ShouldBeTrue();
            order.Approve().IsSuccess.ShouldBeTrue();
            order.Receive(lines[0].Id, 1).IsSuccess.ShouldBeTrue();
            await Repo<PurchaseOrder>(context).InsertAsync(order);
        }

        await using var first = new PurchasingDbContext(options);
        await using var second = new PurchasingDbContext(options);
        var winner = await Repo<PurchaseOrder>(first).FindOneAsync(id);
        var stale = await Repo<PurchaseOrder>(second).FindOneAsync(id);
        var originalVersion = stale.ConcurrencyVersion;
        originalVersion.ShouldNotBe(Guid.Empty);
        winner.Receive(lines[1].Id, 1).IsSuccess.ShouldBeTrue();
        var saved = await Repo<PurchaseOrder>(first).UpdateAsync(winner);
        saved.ConcurrencyVersion.ShouldNotBe(originalVersion);
        if (deleteStale)
        {
            await Should.ThrowAsync<DbUpdateConcurrencyException>(() => Repo<PurchaseOrder>(second).DeleteAsync(stale));
        }
        else
        {
            stale.Receive(lines[0].Id, 1).IsSuccess.ShouldBeTrue();
            winner.Status.ShouldBeSameAs(PurchaseOrderStatus.PartiallyReceived);
            stale.Status.ShouldBeSameAs(winner.Status);
            await Should.ThrowAsync<DbUpdateConcurrencyException>(() => Repo<PurchaseOrder>(second).UpdateAsync(stale));
        }

        await using var reader = new PurchasingDbContext(options);
        var stored = await Repo<PurchaseOrder>(reader).FindOneAsync(id);
        stored.Status.ShouldBeSameAs(PurchaseOrderStatus.PartiallyReceived);
        stored.Lines[0].RemainingUnits.ShouldBe(1);
        stored.Lines[1].RemainingUnits.ShouldBe(2);
        stored.ConcurrencyVersion.ShouldBe(saved.ConcurrencyVersion);
        stored.AuditState.IsDeleted().ShouldBeFalse();
    }

    private static IGenericRepository<T> Repo<T>(PurchasingDbContext context) where T : class, IEntity, IAuditable
    {
        var user = Substitute.For<ICurrentUserAccessor>();
        user.UserName.Returns("buyer");
        var inner = new EntityFrameworkGenericRepository<T>(options => options.DbContext(context).LoggerFactory(NullLoggerFactory.Instance).GenericMergeStrategy());
        return new RepositoryAuditStateBehavior<T>(NullLoggerFactory.Instance, inner,
            new RepositoryAuditStateBehaviorOptions { SoftDeleteEnabled = true }, user);
    }
}
