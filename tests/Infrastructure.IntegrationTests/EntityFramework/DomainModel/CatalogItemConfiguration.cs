// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Fictional.Persistence;

using BridgingIT.DevKit.Infrastructure.EntityFramework;
using Fictional.Catalog;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>Persists catalog identities and unique normalized SKUs.</summary>
/// <example><code>builder.ApplyConfiguration(new CatalogItemConfiguration());</code></example>
public sealed class CatalogItemConfiguration : IEntityTypeConfiguration<CatalogItem>
{
    /// <summary>Maps the stable reference, current name, SKU, and retirement marker.</summary>
    /// <example><code>new CatalogItemConfiguration().Configure(builder.Entity&lt;CatalogItem&gt;());</code></example>
    public void Configure(EntityTypeBuilder<CatalogItem> builder)
    {
        builder.ToTable("CatalogItems");
        builder.HasKey(item => item.Id);
        builder.Property(item => item.ConcurrencyVersion).IsConcurrencyToken().ValueGeneratedNever();
        builder.Property(item => item.Id).HasConversion(id => id.Value, id => CatalogItemId.Create(id)).HasMaxLength(450).ValueGeneratedNever();
        builder.Property(item => item.Sku).HasConversion(value => value.Value, value => PurchasingValueConversions.ReadSku(value)).HasMaxLength(32).IsUnicode(false).IsRequired();
        builder.HasIndex(item => item.Sku).IsUnique();
        builder.Property(item => item.Name).IsRequired();
        builder.OwnsOneAuditStateToJson();

        builder.Ignore(item => item.DomainEvents);
    }
}
