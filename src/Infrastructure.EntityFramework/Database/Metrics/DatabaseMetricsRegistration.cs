// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;

/// <summary>Shares EF monitoring services across provider and module registrations.</summary>
/// <example><code>services.AddSqlServerDbContext&lt;CatalogDbContext&gt;(connectionString).WithDatabaseMetrics();</code></example>
public static class DatabaseMetricsRegistration
{
    /// <summary>Binds a section before applying explicitly supplied settings.</summary>
    /// <example><code>var options = DatabaseMetricsRegistration.ConfigureDatabase(section, m => m.Enabled());</code></example>
    public static DatabaseMetricsOptions ConfigureDatabase(IConfiguration section, Action<DatabaseMetricsOptionsBuilder> configure)
    {
        var builder = new DatabaseMetricsOptionsBuilder(Bind(section));
        configure?.Invoke(builder);
        return builder.Options.Validate();
    }

    /// <summary>Applies settings for the parent resource independently of the database.</summary>
    /// <example><code>var options = DatabaseMetricsRegistration.ConfigureInstance(section, m => m.Enabled(false));</code></example>
    public static DatabaseMetricsOptions ConfigureInstance(IConfiguration section, Action<InstanceMetricsOptionsBuilder> configure)
    {
        var defaults = new DatabaseMetricsOptions();
        var builder = new InstanceMetricsOptionsBuilder(Bind(section) with { DatabaseIdentity = null, SizeInterval = defaults.SizeInterval });
        configure?.Invoke(builder);
        return builder.Options.Validate();
    }

    /// <summary>Registers a provider target without opening a connection or creating an EF context.</summary>
    /// <example><code>DatabaseMetricsRegistration.Register(services, "sqlite", "database", options, resolve, createReader);</code></example>
    public static void Register(IServiceCollection services, string provider, string scope, DatabaseMetricsOptions options,
        Func<(string Instance, string Database)> resolve, Func<IDatabaseMetricsReader> createReader)
    {
        if (!options.Enabled) return;
        var supported = DatabaseMetricCatalog.GetDefinitions(provider, scope).Count > 0;
        var descriptor = supported ? DatabaseMetricsIdentity.Resolve(provider, scope, resolve(), options) : null;
        if (descriptor is null)
        {
            services.AddSingleton<IDatabaseMetricsCapabilities>(new UnavailableMetrics(
                new(provider, scope, supported ? "identity-unresolved" : "unsupported")));
            return;
        }

        services.AddSingleton(new DatabaseMetricsTarget(descriptor, options.CollectionTimeout, createReader)
        {
            CpuCapacityCores = provider == "sqlserver" && scope == "instance" ? options.CpuCapacityCores : null
        });
        services.TryAddSingleton<DatabaseMetricsRegistry>();
        services.TryAddSingleton<DatabaseMetricsSnapshotService>();
        services.TryAddSingleton<DatabaseMetricsPublisher>();
        services.TryAddSingleton<DatabaseMetricsCollectionCoordinator>();
        services.AddMetricsStorageSource(DatabaseMetricCatalog.SourceKey, sp => sp.GetRequiredService<DatabaseMetricsSnapshotService>());
        services.AddBackgroundWorker<DatabaseMetricsCollectionService, DatabaseMetricsCollectionService>();
    }

    private static DatabaseMetricsOptions Bind(IConfiguration section) =>
        section?.Get<DatabaseMetricsOptions>(settings => settings.ErrorOnUnknownConfiguration = true) ?? new();

    private sealed class UnavailableMetrics(DatabaseMetricsCapability capability) : IDatabaseMetricsCapabilities
    {
        /// <inheritdoc />
        public IReadOnlyList<DatabaseMetricsCapability> Unavailable { get; } = [capability];
    }
}
