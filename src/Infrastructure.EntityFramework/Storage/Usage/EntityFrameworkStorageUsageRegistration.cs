// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.EntityFramework.Storage;

using Application.Storage;
using Microsoft.Extensions.DependencyInjection.Extensions;

/// <summary>Combines aliases during composition without resolving an item client.</summary>
/// <example><code>EntityFrameworkStorageUsageRegistration.Register&lt;ArchiveContext&gt;(services, feature, binding, options);</code></example>
public sealed class EntityFrameworkStorageUsageRegistration
{
    private readonly List<StorageUsageClientBinding> bindings = [];
    private Type contextType;
    private StorageUsageFeature feature;
    private EntityFrameworkStorageUsageOptions options;

    /// <summary>Registers one adapter per context and feature, merging its fixed aliases.</summary>
    /// <example><code>EntityFrameworkStorageUsageRegistration.Register&lt;ArchiveContext&gt;(services, feature, binding, options);</code></example>
    public static void Register<TContext>(IServiceCollection services, StorageUsageFeature feature, StorageUsageClientBinding binding, EntityFrameworkStorageUsageOptions options) where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.PhysicalStoreId is not null && string.IsNullOrWhiteSpace(options.PhysicalStoreId)) throw new ArgumentException("Physical store identity cannot be empty.");
        options = new() { PhysicalStoreId = options.PhysicalStoreId?.Trim() };
        var registration = services.Select(value => value.ImplementationInstance).OfType<EntityFrameworkStorageUsageRegistration>().FirstOrDefault(value => value.contextType == typeof(TContext) && value.feature == feature);
        if (registration is null)
        {
            registration = new() { contextType = typeof(TContext), feature = feature, options = options };
            services.AddSingleton(registration);
            services.TryAddSingleton<StorageUsageStoreIdentity>();
            services.AddSingleton<IStorageUsageProvider>(provider => new EntityFrameworkStorageUsageProvider<TContext>(provider.GetRequiredService<IServiceScopeFactory>(), provider.GetRequiredService<StorageUsageStoreIdentity>(), feature, registration.options, Array.AsReadOnly(registration.bindings.ToArray())));
        }
        else if (registration.options.PhysicalStoreId != options.PhysicalStoreId) throw new InvalidOperationException("Usage aliases require matching identity overrides.");
        if (!registration.bindings.Contains(binding)) registration.bindings.Add(binding);
    }
}
