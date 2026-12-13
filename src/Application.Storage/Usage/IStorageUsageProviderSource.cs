// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Storage;

/// <summary>Supplies optional adapters discovered from a feature's deferred registration catalog.</summary>
/// <example><code>var adapters = source.GetProviders();</code></example>
public interface IStorageUsageProviderSource
{
    /// <summary>Gets stable adapters without resolving decorated storage clients or collecting data.</summary>
    /// <example><code>foreach (var provider in source.GetProviders()) { /* collection is scheduled separately */ }</code></example>
    IReadOnlyList<IStorageUsageProvider> GetProviders();
}
