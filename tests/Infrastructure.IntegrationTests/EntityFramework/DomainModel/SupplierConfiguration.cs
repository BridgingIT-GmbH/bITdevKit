// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Fictional.Persistence;

using BridgingIT.DevKit.Infrastructure.EntityFramework;
using Fictional.Purchasing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>Persists supplier identity, validated contact values, terms, audit state, and concurrency.</summary>
/// <example><code>builder.ApplyConfiguration(new SupplierConfiguration());</code></example>
public sealed class SupplierConfiguration : IEntityTypeConfiguration<Supplier>
{
    /// <summary>Maps supplier facts independently of the orders referencing them.</summary>
    /// <example><code>new SupplierConfiguration().Configure(builder.Entity&lt;Supplier&gt;());</code></example>
    public void Configure(EntityTypeBuilder<Supplier> builder)
    {
        builder.ToTable("Suppliers");
        builder.HasKey(supplier => supplier.Id);
        builder.Property(supplier => supplier.Id).HasConversion(id => id.Value, id => SupplierId.Create(id)).HasMaxLength(450).ValueGeneratedNever();
        builder.Property(supplier => supplier.Name).HasConversion(value => value.Value, value => PurchasingValueConversions.ReadName(value)).IsRequired();
        builder.Property(supplier => supplier.ContactEmail).HasConversion(value => value.Value, value => PurchasingValueConversions.ReadEmail(value));
        builder.Property(supplier => supplier.Terms).HasConversion(
            value => PurchasingValueConversions.WriteJson(value), value => PurchasingValueConversions.ReadJson<SupplierTerms>(value)).IsRequired();
        builder.Property(supplier => supplier.ConcurrencyVersion).IsConcurrencyToken().ValueGeneratedNever();
        builder.OwnsOneAuditStateToJson();

        builder.Ignore(supplier => supplier.DomainEvents);
    }
}
