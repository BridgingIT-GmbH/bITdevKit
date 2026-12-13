// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Storage;

using Microsoft.Extensions.DependencyInjection;

/// <summary>Initializes deferred file registration metadata once and retains optional usage adapters.</summary>
/// <example><code>var providers = source.GetProviders();</code></example>
public sealed class FileStorageUsageProviderSource(IServiceProvider services) : IStorageUsageProviderSource
{
    private IReadOnlyList<IStorageUsageProvider> providers;
    private readonly object sync = new();

    /// <inheritdoc />
    public IReadOnlyList<IStorageUsageProvider> GetProviders()
    {
        lock (this.sync)
        {
            if (this.providers is not null) return this.providers;
            var factory = services.GetRequiredService<IFileStorageProviderFactory>() as FileStorageProviderFactory;
            this.providers = Array.AsReadOnly((factory?.GetUsageRegistrations() ?? []).Where(value => value.CreateProvider is not null).Select(value => value.CreateProvider(services)).ToArray());
            return this.providers;
        }
    }
}
