// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

/// <summary>Maps provider target components to shared, opaque resource identities.</summary>
/// <example><code>var descriptor = DatabaseMetricsIdentity.Resolve("sqlserver", "database", ("server", "catalog"), options);</code></example>
public static class DatabaseMetricsIdentity
{
    /// <summary>Resolves an engine or its child using explicit aliases when supplied.</summary>
    /// <example><code>var descriptor = DatabaseMetricsIdentity.Resolve("sqlite", "database", target, settings);</code></example>
    public static DatabaseMetricsDescriptor Resolve(string provider, string scope, (string Instance, string Database) target,
        DatabaseMetricsOptions options)
    {
        var instance = options.InstanceIdentity ?? target.Instance;
        var database = options.DatabaseIdentity ?? target.Database;
        if (string.IsNullOrWhiteSpace(instance) || (scope == "database" && string.IsNullOrWhiteSpace(database))) return null;

        var parent = MetricsStorageIdentity.Hash(DatabaseMetricCatalog.SourceKey, provider, "instance", instance);
        var id = scope == "instance" ? parent : MetricsStorageIdentity.Hash(DatabaseMetricCatalog.SourceKey, provider, "database", parent, database);
        return new(id, provider, scope, scope == "instance" ? string.Empty : parent,
            options.DisplayName ?? $"{provider} {scope} {id[..12]}", options.CollectionInterval, options.SizeInterval);
    }
}
