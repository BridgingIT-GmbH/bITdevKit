// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Fictional.Persistence;

using BridgingIT.DevKit.Infrastructure.EntityFramework;
using Fictional.Catalog;
using Fictional.Inventory;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>Stores stock counts under their own identity with a separate catalog reference.</summary>
/// <example><code>builder.ApplyConfiguration(new StockConfiguration());</code></example>
public sealed class StockConfiguration : IEntityTypeConfiguration<Stock>
{
    /// <summary>Maps the assigned ID, catalog foreign key, and validated nonnegative count.</summary>
    /// <example><code>new StockConfiguration().Configure(builder.Entity&lt;Stock&gt;());</code></example>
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
