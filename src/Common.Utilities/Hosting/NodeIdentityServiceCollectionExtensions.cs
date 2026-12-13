// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Microsoft.Extensions.DependencyInjection;

using BridgingIT.DevKit.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;

/// <summary>Registers shared process identity without enabling any consuming feature.</summary>
/// <example><code>services.AddNodeIdentity(configuration.GetSection("NodeIdentity"), o => o.NodeId("worker_a"));</code></example>
public static class NodeIdentityServiceCollectionExtensions
{
    /// <summary>Applies defaults, configuration, and fluent overrides once for the host.</summary>
    /// <example><code>services.AddNodeIdentity(section, o => o.DisplayName("Worker A"));</code></example>
    public static IServiceCollection AddNodeIdentity(this IServiceCollection services, IConfiguration section = null, Action<NodeIdentityOptionsBuilder> configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = services.FirstOrDefault(d => d.ServiceType == typeof(NodeIdentityOptions))?.ImplementationInstance as NodeIdentityOptions;
        if (options is null) { options = new(); services.AddSingleton(options); }

        if (section is not null) { section.Bind(options, binding => binding.ErrorOnUnknownConfiguration = true); options.ApplyExplicit(); }

        configure?.Invoke(new(options));
        _ = NodeIdentityProvider.Normalize(options.NodeId ?? Environment.MachineName);
        services.TryAddSingleton<INodeIdentityProvider, NodeIdentityProvider>();
        return services;
    }
}
