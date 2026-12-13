// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Serilog;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation;
using Serilog.Configuration;

/// <summary>Configures canonical node and run properties for an application-owned Serilog pipeline.</summary>
/// <example><code>loggerConfiguration.Enrich.WithNodeIdentity(identities);</code></example>
public static class NodeIdentityLoggerConfigurationExtensions
{
    /// <summary>Caches the shared node descriptor for every event emitted by this logger.</summary>
    /// <param name="configuration">The Serilog enrichment configuration.</param>
    /// <param name="identities">The same identity provider registered for Metrics and Profiling.</param>
    /// <returns>The logger configuration for chaining.</returns>
    /// <example><code>loggerConfiguration.Enrich.FromLogContext().Enrich.WithNodeIdentity(identities);</code></example>
    public static LoggerConfiguration WithNodeIdentity(this LoggerEnrichmentConfiguration configuration, INodeIdentityProvider identities)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return configuration.With(new NodeIdentityEnricher(identities));
    }
}
