// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Storage;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

/// <summary>Registers shared process-local usage state without requiring presentation services.</summary>
/// <example><code>services.AddStorageUsageSnapshots();</code></example>
public static class StorageUsageServiceCollectionExtensions
{
    /// <summary>Registers the cache and database coordinator once across storage features.</summary>
    /// <example><code>services.AddStorageUsageSnapshots();</code></example>
    public static IServiceCollection AddStorageUsageSnapshots(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<StorageUsageSnapshotService>();
        services.TryAddSingleton<IStorageUsageSnapshotService>(provider => provider.GetRequiredService<StorageUsageSnapshotService>());
        services.TryAddSingleton<IStorageUsageSnapshotWriter>(provider => provider.GetRequiredService<StorageUsageSnapshotService>());
        services.AddMetricsStorageSource("storage_usage", provider => provider.GetRequiredService<IStorageUsageSnapshotWriter>() as IMetricsStorageSource);
        services.TryAddSingleton<StorageUsageCollectionCoordinator>();
        services.TryAddSingleton<StorageUsageMetricsPublisher>();
        return services;
    }
}
