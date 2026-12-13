// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Fictional.Persistence;

using BridgingIT.DevKit.Infrastructure.EntityFramework;
using Fictional.Catalog;
using Fictional.Purchasing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>Stores an order, its validated values, and its owned receipt balances.</summary>
/// <example><code>builder.ApplyConfiguration(new PurchaseOrderConfiguration());</code></example>
public sealed class PurchaseOrderConfiguration : IEntityTypeConfiguration<PurchaseOrder>
{
    /// <summary>Maps assigned identities, canonical status, JSON values, and the owned line graph.</summary>
    /// <example><code>new PurchaseOrderConfiguration().Configure(builder.Entity&lt;PurchaseOrder&gt;());</code></example>
    public void Configure(EntityTypeBuilder<PurchaseOrder> builder)
    {
        builder.ToTable("PurchaseOrders");
        builder.HasKey(order => order.Id);
        builder.Property(order => order.ConcurrencyVersion).IsConcurrencyToken().ValueGeneratedNever();
        builder.Property(order => order.Id).HasConversion(id => id.Value, id => PurchaseOrderId.Create(id)).ValueGeneratedNever();
        builder.Property(order => order.SupplierId).HasConversion(id => id.Value, id => SupplierId.Create(id)).HasMaxLength(450).IsRequired();
        builder.HasOne<Supplier>().WithMany().HasForeignKey(order => order.SupplierId).OnDelete(DeleteBehavior.Restrict);
        builder.Property(order => order.Status).HasConversion(new EnumerationConverter<PurchaseOrderStatus>()).IsRequired();
        builder.Property(order => order.Delivery).HasConversion(
            value => PurchasingValueConversions.WriteJson(value), value => PurchasingValueConversions.ReadJson<DeliveryDetails>(value));
        builder.Property(order => order.Offer).HasConversion(
            value => PurchasingValueConversions.WriteJson(value), value => PurchasingValueConversions.ReadJson<SupplierOffer>(value));
        builder.OwnsOneAuditStateToJson();

        builder.Ignore(order => order.DomainEvents);

        builder.OwnsMany(order => order.Lines, line =>
        {
            line.ToTable("PurchaseOrderLines");
            line.WithOwner().HasForeignKey("PurchaseOrderId");
            line.Property<PurchaseOrderId>("PurchaseOrderId").HasConversion(id => id.Value, id => PurchaseOrderId.Create(id));
            line.HasKey("PurchaseOrderId", nameof(PurchaseOrderLine.Id));
            line.Property(item => item.Id).HasConversion(id => id.Value, id => PurchaseOrderLineId.Create(id)).ValueGeneratedNever();
            line.Property(item => item.CatalogItemId).HasConversion(id => id.Value, id => CatalogItemId.Create(id)).HasMaxLength(450).IsRequired();
            line.HasOne<CatalogItem>().WithMany().HasForeignKey(item => item.CatalogItemId).OnDelete(DeleteBehavior.Restrict);
            line.Property(item => item.Quantity).HasConversion(value => value.Value, value => PurchasingValueConversions.ReadQuantity(value)).IsRequired();
            line.Property(item => item.UnitPriceEur).HasConversion(
                value => PurchasingValueConversions.UnitPrice(value), value => PurchasingValueConversions.UnitPrice(value)).HasPrecision(28, 12);
            line.Property(item => item.Position).IsRequired();
            line.Ignore(item => item.RemainingUnits);
        });
        builder.Navigation(order => order.Lines).HasField("lines").UsePropertyAccessMode(PropertyAccessMode.Field).AutoInclude();
    }
}
