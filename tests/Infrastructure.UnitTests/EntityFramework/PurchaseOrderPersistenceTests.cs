// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.UnitTests.EntityFramework;

using System.Text.Json;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Repositories;
using BridgingIT.DevKit.Infrastructure.EntityFramework;
using BridgingIT.DevKit.Infrastructure.EntityFramework.Repositories;
using Fictional.Catalog;
using Fictional.Purchasing;
using Fictional.Purchasing.Application;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Verifies the portable purchasing model and validated scalars in SQLite.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~PurchaseOrderPersistenceTests</code></example>
public class PurchaseOrderPersistenceTests
{
    /// <summary>Reloads the normalized SKU and preserves catalog identity when that code is changed.</summary>
    /// <example><code>await suite.CatalogSku_ReloadAndChange_PreservesIdentity();</code></example>
    [Fact]
    public async Task CatalogSku_ReloadAndChange_PreservesIdentity()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<PurchaseOrderContext>().UseSqlite(connection).Options;
        var id = CatalogItemId.Create("CAT-1024");
        await using (var context = new PurchaseOrderContext(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.Add(CatalogItem.Register(id, Sku.Create(" sku-1024 ").Value, "Packing tape").Value);
            await context.SaveChangesAsync();
        }

        await using (var context = new PurchaseOrderContext(options))
        {
            var sku = Sku.Create("SKU-1024").Value;
            var sut = await context.Set<CatalogItem>().SingleAsync(item => item.Sku == sku);
            sut.Id.ShouldBe(id);
            sut.Sku.Value.ShouldBe("SKU-1024");
            sut.ChangeSku(Sku.Create("tape-clear-50").Value).IsSuccess.ShouldBeTrue();
            await context.SaveChangesAsync();
        }

        await using (var context = new PurchaseOrderContext(options))
        {
            var sut = await context.Set<CatalogItem>().SingleAsync();
            sut.Id.ShouldBe(id);
            sut.Sku.Value.ShouldBe("TAPE-CLEAR-50");
        }
    }

    /// <summary>Uses the database's unique index to reject codes that normalize to the same SKU.</summary>
    /// <example><code>await suite.CatalogSku_NormalizedDuplicates_FailUniqueIndex();</code></example>
    [Fact]
    public async Task CatalogSku_NormalizedDuplicates_FailUniqueIndex()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<PurchaseOrderContext>().UseSqlite(connection).Options;
        await using var context = new PurchaseOrderContext(options);
        await context.Database.EnsureCreatedAsync();
        context.Add(CatalogItem.Register(CatalogItemId.Create("CAT-1024"), Sku.Create("SKU-1024").Value, "Packing tape").Value);
        await context.SaveChangesAsync();
        context.Add(CatalogItem.Register(CatalogItemId.Create("CAT-2048"), Sku.Create(" sku-1024 ").Value, "Another item").Value);

        await Should.ThrowAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    /// <summary>Loads the aggregate through a new context and continues posting receipts.</summary>
    /// <example><code>await suite.Repository_ReloadsStatusAndOwnedLineBalance();</code></example>
    [Fact]
    public async Task Repository_ReloadsStatusAndOwnedLineBalance()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<PurchaseOrderContext>().UseSqlite(connection).Options;
        var id = PurchaseOrderId.Create(Guid.NewGuid());
        var lineId = PurchaseOrderLineId.Create(Guid.NewGuid());
        var supplierId = SupplierId.Create("SUP-2048");
        var itemId = CatalogItemId.Create("CAT-1024");

        await using (var context = new PurchaseOrderContext(options))
        {
            await context.Database.EnsureCreatedAsync();
            var repository = CreateRepository(context);
            var order = PurchaseOrder.CreateDraft(id, supplierId).Value;
            order.ReplaceLines([new(lineId, itemId, 2, 12.50m)]).IsSuccess.ShouldBeTrue();
            order.PlanDelivery(DeliveryDetails.Create(
                NonBlankString.Create("42 Example Street").Value, CountryCode.Create("de").Value,
                GeoCoordinate.FromDegrees(52.52, 13.405).Value,
                TimeInterval.Create(new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero),
                    new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero)).Value,
                EmailAddress.Create("Receiving@EXAMPLE.COM").Value).Value).IsSuccess.ShouldBeTrue();
            order.AcceptOffer(SupplierOffer.Create(
                NonBlankString.Create("Q-2048").Value, WebAddress.Create("https://supplier.example/quotes/2048").Value,
                Percentage.Create(10m).Value, FreightCharge.Create(2.50m).Value,
                ExchangeRate.Create(Currency.Euro, Currency.UsDollar, 1.08m).Value).Value).IsSuccess.ShouldBeTrue();
            await repository.InsertAsync(order);
            IGenericRepository<Supplier> suppliers = new InMemoryRepository<Supplier>(
                NullLoggerFactory.Instance, new InMemoryContext<Supplier>());
            await suppliers.InsertAsync(Supplier.Register(supplierId, "Harbor Supplies", 100m).Value);
            var services = new ServiceCollection().AddLogging().AddSingleton(repository).AddSingleton(suppliers);
            services.AddRequester().AddHandler<PurchaseOrderSubmitCommand, Unit, PurchaseOrderSubmitCommandHandler>();
            await using var provider = services.BuildServiceProvider();
            await using var scope = provider.CreateAsyncScope();
            var requester = scope.ServiceProvider.GetRequiredService<IRequester>();
            (await requester.SendAsync(new PurchaseOrderSubmitCommand(id))).IsSuccess.ShouldBeTrue();
            order.Approve().IsSuccess.ShouldBeTrue();
            order.Receive(lineId, 1).IsSuccess.ShouldBeTrue();
            await repository.UpdateAsync(order);
        }

        await using (var context = new PurchaseOrderContext(options))
        {
            var repository = CreateRepository(context);
            var services = new ServiceCollection().AddLogging().AddSingleton(repository);
            services.AddRequester()
                .AddHandler<PurchaseOrderFindQuery, IReadOnlyList<PurchaseOrder>, PurchaseOrderFindQueryHandler>();
            await using var provider = services.BuildServiceProvider();
            await using var scope = provider.CreateAsyncScope();
            var requester = scope.ServiceProvider.GetRequiredService<IRequester>();
            var matches = await requester.SendAsync(new PurchaseOrderFindQuery(PurchaseOrderStatus.PartiallyReceived.Id));
            matches.IsSuccess.ShouldBeTrue();
            var sut = matches.Value.ShouldHaveSingleItem();
            sut.Id.ShouldBe(id);
            sut.Status.ShouldBeSameAs(PurchaseOrderStatus.PartiallyReceived);
            sut.SupplierId.ShouldBe(supplierId);
            sut.Lines[0].Id.ShouldBe(lineId);
            sut.Lines[0].CatalogItemId.ShouldBe(itemId);
            sut.Lines[0].Quantity.Value.ShouldBe(2);
            sut.Lines[0].RemainingUnits.ShouldBe(1);
            sut.Delivery.Country.Name.ShouldBe("Germany");
            sut.Delivery.Window.Duration.ShouldBe(TimeSpan.FromHours(2));
            sut.Delivery.Contact.Value.ShouldBe("Receiving@example.com");
            sut.Offer.Reference.Value.ShouldBe("Q-2048");
            sut.Offer.Discount.Value.ShouldBe(10m);
            sut.Offer.Freight.Amount.ShouldBe(2.50m);
            PurchaseOrderPricing.QuoteInvoice(sut).Value.ShouldBe(Money.Create(27m, Currency.UsDollar));
            sut.DomainEvents.GetAll().ShouldBeEmpty();
            sut.Receive(lineId, 1).IsSuccess.ShouldBeTrue();
            await repository.UpdateAsync(sut);
        }

        await using (var context = new PurchaseOrderContext(options))
        {
            var reloaded = await CreateRepository(context).FindOneAsync(id);
            reloaded.Status.ShouldBeSameAs(PurchaseOrderStatus.Received);
            reloaded.Lines[0].RemainingUnits.ShouldBe(0);
        }
    }

    /// <summary>Uses the factories to normalize or reject values on database rehydration.</summary>
    /// <example><code>await suite.ScalarMaps_UseValidatingFactoriesOnRead();</code></example>
    [Fact]
    public async Task ScalarMaps_UseValidatingFactoriesOnRead()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<PurchaseOrderContext>().UseSqlite(connection).Options;

        await using (var context = new PurchaseOrderContext(options))
        {
            await context.Database.EnsureCreatedAsync();
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO SupplierRows (Id, Email, MinimumQuantity) VALUES (1, {" Buyer@Supplier.Example "}, 2), (2, {"bad"}, 2), (3, {"buyer@supplier.example"}, 0)");
        }

        await using (var context = new PurchaseOrderContext(options))
        {
            var sut = context.Set<SupplierRow>();
            var reloaded = await sut.SingleAsync(row => row.Id == 1);
            reloaded.Email.ShouldBe(SupplierEmailAddress.Create("buyer@supplier.example").Value);
            reloaded.MinimumQuantity.ShouldBe(OrderedQuantity.Create(2).Value);

            var badEmail = await Should.ThrowAsync<InvalidOperationException>(async () =>
                await sut.SingleAsync(row => row.Id == 2));
            badEmail.Message.ShouldBe("Enter a supplier email address.");

            var badQuantity = await Should.ThrowAsync<InvalidOperationException>(async () =>
                await sut.SingleAsync(row => row.Id == 3));
            badQuantity.Message.ShouldBe("Quantity must be positive.");
        }
    }

    private static IGenericRepository<PurchaseOrder> CreateRepository(PurchaseOrderContext context) =>
        new EntityFrameworkGenericRepository<PurchaseOrder>(NullLoggerFactory.Instance, context);

    private static OrderedQuantity ReadQuantity(int value)
    {
        var result = OrderedQuantity.Create(value);
        return result.IsSuccess ? result.Value : throw new InvalidOperationException("Quantity must be positive.");
    }

    private static SupplierEmailAddress ReadEmail(string value)
    {
        var result = SupplierEmailAddress.Create(value);
        return result.IsSuccess ? result.Value : throw new InvalidOperationException("Enter a supplier email address.");
    }

    private sealed class SupplierRow
    {
        public int Id { get; set; }
        public SupplierEmailAddress Email { get; set; }
        public OrderedQuantity MinimumQuantity { get; set; }
    }

    private sealed class PurchaseOrderContext(DbContextOptions<PurchaseOrderContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            var order = builder.Entity<PurchaseOrder>();
            order.Property(entity => entity.ConcurrencyVersion).IsConcurrencyToken().ValueGeneratedNever();
            order.HasKey(entity => entity.Id);
            order.Property(entity => entity.Id).HasConversion(id => id.Value, id => PurchaseOrderId.Create(id))
                .ValueGeneratedNever();
            order.Property(entity => entity.SupplierId)
                .HasConversion(id => id.Value, value => SupplierId.Create(value)).IsRequired();
            order.Property(entity => entity.Status).HasConversion(new EnumerationConverter<PurchaseOrderStatus>());
            order.Property(entity => entity.Delivery).HasConversion(
                value => WriteValue(value), value => ReadValue<DeliveryDetails>(value));
            order.Property(entity => entity.Offer).HasConversion(
                value => WriteValue(value), value => ReadValue<SupplierOffer>(value));
            order.OwnsOneAuditStateToJson();

            order.Ignore(entity => entity.DomainEvents);
            order.OwnsMany(entity => entity.Lines, line =>
            {
                line.WithOwner().HasForeignKey("PurchaseOrderId");
                line.HasKey("PurchaseOrderId", nameof(PurchaseOrderLine.Id));
                line.Property(entity => entity.Id).HasConversion(id => id.Value, id => PurchaseOrderLineId.Create(id))
                    .ValueGeneratedNever();
                line.Property(entity => entity.CatalogItemId)
                    .HasConversion(id => id.Value, id => CatalogItemId.Create(id)).IsRequired();
                line.Property(entity => entity.Quantity).HasConversion(value => value.Value, value => ReadQuantity(value));
                line.Ignore(entity => entity.RemainingUnits);
            });
            order.Navigation(entity => entity.Lines).HasField("lines").UsePropertyAccessMode(PropertyAccessMode.Field);

            var supplier = builder.Entity<SupplierRow>().ToTable("SupplierRows");
            supplier.Property(row => row.Email).HasConversion(value => value.Value, value => ReadEmail(value));
            supplier.Property(row => row.MinimumQuantity).HasConversion(value => value.Value, value => ReadQuantity(value));

            var item = builder.Entity<CatalogItem>();
            item.Property(entity => entity.ConcurrencyVersion).IsConcurrencyToken().ValueGeneratedNever();
            item.HasKey(entity => entity.Id);
            item.Property(entity => entity.Id).HasConversion(id => id.Value, id => CatalogItemId.Create(id)).ValueGeneratedNever();
            item.Property(entity => entity.Sku).HasConversion(value => value.Value, value => ReadSku(value)).IsRequired();
            item.HasIndex(entity => entity.Sku).IsUnique();
            item.Property(entity => entity.Name).IsRequired();
            item.OwnsOneAuditStateToJson();

            item.Ignore(entity => entity.DomainEvents);
        }

        private static string WriteValue<T>(T value) => JsonSerializer.Serialize(value, DefaultJsonSerializerOptions.Create());

        private static T ReadValue<T>(string value) => JsonSerializer.Deserialize<T>(value, DefaultJsonSerializerOptions.Create());

        private static Sku ReadSku(string value)
        {
            var sku = Sku.Create(value);
            return sku.IsSuccess ? sku.Value : throw new InvalidOperationException("The stored SKU is invalid.");
        }
    }
}
