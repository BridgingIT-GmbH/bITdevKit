// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Reads credentials from the host's selected provider.</summary>
/// <example><code>var result = await provider.GetAsync("shipping-key", token);</code></example>
public interface ISecretProvider
{
    /// <summary>Reads current text only.</summary>
    /// <example><code>var key = await provider.GetAsync("shipping-key");</code></example>
    Task<Result<SecretValue>> GetAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Reads current binary content only.</summary>
    /// <example><code>var pfx = await provider.GetBinaryAsync("shipping-pfx");</code></example>
    Task<Result<BinarySecretValue>> GetBinaryAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Reads either content type for adapters. A refresh bypasses retained values.</summary>
    /// <example><code>var record = await provider.GetValueAsync("shipping-pfx", refresh: true);</code></example>
    Task<Result<SecretRecord>> GetValueAsync(string name, bool refresh, CancellationToken cancellationToken = default);

    /// <summary>Verifies the current version and disclosure eligibility against a fresh backend read.</summary>
    /// <example><code>var display = await provider.GetDisplayValueAsync("shipping-id", expectedVersion);</code></example>
    Task<Result<string>> GetDisplayValueAsync(string name, string expectedVersion, CancellationToken cancellationToken = default);

    /// <summary>Probes provider availability without reading any value.</summary>
    /// <example><code>var status = await provider.CheckHealthAsync();</code></example>
    Task<Result> CheckHealthAsync(CancellationToken cancellationToken = default);
}
