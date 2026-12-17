// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Infrastructure;

using BridgingIT.DevKit.Examples.WeatherFiesta.Domain.Modules.Core.Model;

/// <summary>
/// EF Core entity type configuration for the <see cref="City"/> aggregate.
/// </summary>
/// <example><code>modelBuilder.ApplyConfiguration(new CityEntityTypeConfiguration());</code></example>
public class CityEntityTypeConfiguration : IEntityTypeConfiguration<City>
{
    /// <inheritdoc />
    /// <example><code>configuration.Configure(modelBuilder.Entity&lt;City&gt;());</code></example>
    public void Configure(EntityTypeBuilder<City> builder)
    {
        builder.ToTable("Cities").HasKey(x => x.Id).IsClustered(false);

        builder.Property(e => e.ConcurrencyVersion)
            .IsConcurrencyToken()
            .ValueGeneratedNever();

        builder.Property(e => e.Id)
            .ValueGeneratedOnAdd()
            .HasConversion(id => id.Value, value => CityId.Create(value));

        builder.Property(x => x.Name)
            .IsRequired()
            .HasMaxLength(200);

        builder.Property(x => x.CountryCode)
            .HasConversion(code => code.Value, value => CountryCode.Create(value).ThrowIfFailed().Value)
            .IsRequired()
            .HasMaxLength(2);

        builder.Property(x => x.TimeZone)
            .IsRequired()
            .HasMaxLength(50);

        builder.OwnsOne(x => x.Location, lb =>
        {
            lb.Property(l => l.Latitude)
                .HasColumnName("Latitude")
                .IsRequired();

            lb.Property(l => l.Longitude)
                .HasColumnName("Longitude")
                .IsRequired();
        });

        builder.Property(x => x.Elevation)
            .HasColumnType("decimal(8,2)");

        builder.Property(x => x.ExternalId);

        builder.HasIndex(x => x.ExternalId)
            .IsUnique()
            .HasFilter("[ExternalId] IS NOT NULL");

        builder.Ignore(entity => entity.Deleted);
        builder.OwnsOneAuditState();
    }
}
