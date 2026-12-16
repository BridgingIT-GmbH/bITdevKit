// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace Microsoft.Extensions.DependencyInjection;

using BridgingIT.DevKit.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;

/// <summary>Registers a host-local cache of named application credentials.</summary>
/// <example><code>services.AddAccessTokens(tokens =&gt; tokens.WithHealthChecks());</code></example>
public static class AccessTokensServiceCollectionExtensions
{
    /// <summary>Combines contributions from multiple modules without registering duplicate workers or caches.</summary>
    /// <example><code>services.AddAccessTokens(tokens =&gt; tokens.Add("shipping", ConfigureToken));</code></example>
    public static AccessTokensBuilder AddAccessTokens(this IServiceCollection services, Action<AccessTokensBuilder> configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var builder = services.FirstOrDefault(d => d.ServiceType == typeof(AccessTokensBuilder))?.ImplementationInstance as AccessTokensBuilder;
        if (builder == null)
        {
            builder = new AccessTokensBuilder(services);
            services.AddSingleton(builder);
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<OAuthDiscovery>();
            services.TryAddSingleton<TokenSources>();
            services.TryAddSingleton<AccessTokenProvider>();
            services.TryAddSingleton<IAccessTokenProvider>(sp => sp.GetRequiredService<AccessTokenProvider>());
            services.TryAddSingleton<IAccessTokenStatusProvider>(sp => sp.GetRequiredService<AccessTokenProvider>());
            services.AddHostedService<TokenRenewalWorker>();
        }

        configure?.Invoke(builder);
        builder.RegisterRequirements();
        return builder;
    }

    /// <summary>Loads names by convention from AccessTokens with explicit fluent assignments taking precedence.</summary>
    /// <example><code>services.AddAccessTokens(configuration, tokens =&gt; tokens.WithMetrics());</code></example>
    public static AccessTokensBuilder AddAccessTokens(this IServiceCollection services, IConfiguration configuration, Action<AccessTokensBuilder> configure = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return services.AddAccessTokens(tokens =>
        {
            tokens.Bind(configuration);
            configure?.Invoke(tokens);
        });
    }
}
