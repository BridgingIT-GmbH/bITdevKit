// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.DependencyInjection;

/// <summary>Exposes storage provider selection independently of optional metric recording.</summary>
/// <param name="services">The host service collection.</param>
/// <param name="options">The effective validated storage options.</param>
/// <example><code>services.AddMetricsStorage().WithInMemoryProvider();</code></example>
public sealed class MetricsStorageBuilderContext(IServiceCollection services, MetricsStorageOptions options)
{
    /// <summary>Gets the host services.</summary>
    /// <example><code>var services = context.Services;</code></example>
    public IServiceCollection Services { get; } = services;

    /// <summary>Gets the effective storage options.</summary>
    /// <example><code>var retention = context.Options.Retention;</code></example>
    public MetricsStorageOptions Options { get; } = options;
}

/// <summary>Tracks a single explicit provider choice during host composition.</summary>
/// <example><code>var registration = new MetricsStorageProviderSelection();</code></example>
public sealed class MetricsStorageProviderSelection
{
    /// <summary>Gets or sets the explicitly selected provider type.</summary>
    /// <example><code>var type = registration.ProviderType;</code></example>
    public Type ProviderType { get; set; }
}
