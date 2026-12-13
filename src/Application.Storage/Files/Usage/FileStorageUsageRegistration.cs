// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Storage;

/// <summary>Describes a named file provider without constructing its decorated item provider.</summary>
/// <example><code>var name = registration.Binding.ClientId;</code></example>
public sealed record FileStorageUsageRegistration
{
    /// <summary>Gets the registered provider and persisted location mapping.</summary>
    /// <example><code>var location = registration.Binding.LocationName;</code></example>
    public StorageUsageClientBinding Binding { get; init; }

    /// <summary>Gets the optional diagnostics adapter factory supplied by a capable infrastructure package.</summary>
    /// <example><code>var adapter = registration.CreateProvider?.Invoke(services);</code></example>
    public Func<IServiceProvider, IStorageUsageProvider> CreateProvider { get; init; }
}
