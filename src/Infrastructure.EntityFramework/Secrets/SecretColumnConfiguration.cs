// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

/// <summary>Defines the shared timestamp and indexed string formats for Secrets tables.</summary>
/// <example><code>builder.Property(x => x.CreatedAtUtc).HasConversion(SecretColumnConfiguration.UtcTicks);</code></example>
public static class SecretColumnConfiguration
{
    /// <summary>Stores instants as UTC ticks for indexed range queries across all three engines.</summary>
    /// <example><code>builder.Property(x => x.ExpiresAtUtc).HasConversion(SecretColumnConfiguration.UtcTicks);</code></example>
    public static readonly ValueConverter<DateTimeOffset, long> UtcTicks = new(
        value => value.UtcTicks, ticks => new DateTimeOffset(ticks, TimeSpan.Zero));

    internal static string GetBytewiseCollation(IMutableModel model)
    {
        // EF initializes provider conventions before applying entity attributes. SQLite has no generation strategy annotation.
        var provider = model.FindAnnotation("SqlServer:ValueGenerationStrategy") is not null
            ? "Microsoft.EntityFrameworkCore.SqlServer"
            : model.FindAnnotation("Npgsql:ValueGenerationStrategy") is not null
                ? "Npgsql.EntityFrameworkCore.PostgreSQL"
                : "Microsoft.EntityFrameworkCore.Sqlite";

        return StorageRowIdConfiguration.GetBytewiseCollation(provider);
    }
}
