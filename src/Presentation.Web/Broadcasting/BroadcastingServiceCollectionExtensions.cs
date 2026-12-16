// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace Microsoft.Extensions.DependencyInjection;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation;
using BridgingIT.DevKit.Presentation.Web;
using Microsoft.Extensions.DependencyInjection.Extensions;

/// <summary>Adds the standard Broadcasting HTTP transport and receiver.</summary>
/// <example><code>services.AddBroadcasting().WithHttpTransport();</code></example>
public static partial class ServiceCollectionExtensions
{
    /// <summary>Registers authenticated operational searches independently of the broadcast transport receiver.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional management route and authorization settings.</param>
    /// <returns>The service collection.</returns>
    /// <example><code>services.AddBroadcastingManagementEndpoints(options => options.RequirePolicy = "Operations.Read");</code></example>
    public static IServiceCollection AddBroadcastingManagementEndpoints(
        this IServiceCollection services,
        Action<BroadcastingManagementEndpointsOptions> configure = null)
    {
        var options = new BroadcastingManagementEndpointsOptions();
        configure?.Invoke(options);
        services.AddSingleton(options);
        services.AddEndpoints<BroadcastingManagementEndpoints>();

        return services;
    }

    /// <summary>Registers Broadcasting inspection and probe console commands.</summary>
    /// <param name="context">The shared Broadcasting builder.</param>
    /// <param name="enabled">Whether the console commands should be registered.</param>
    /// <returns>The shared Broadcasting builder.</returns>
    /// <example>
    /// <code>
    /// services.AddBroadcasting()
    ///     .AddConsoleCommands();
    /// </code>
    /// </example>
    public static BroadcastingBuilderContext AddConsoleCommands(
        this BroadcastingBuilderContext context,
        bool enabled = true
    )
    {
        ArgumentNullException.ThrowIfNull(context);

        if (enabled)
        {
            context.Services.TryAddEnumerable(
                ServiceDescriptor.Transient<IConsoleCommand, BroadcastingListConsoleCommand>()
            );
            context.Services.TryAddEnumerable(
                ServiceDescriptor.Transient<IConsoleCommand, BroadcastingProbeConsoleCommand>()
            );
        }

        return context;
    }

    /// <summary>Selects and configures the shared HTTP transport.</summary>
    /// <example>
    /// <code>
    /// services.AddBroadcasting()
    ///     .WithHttpTransport(options => options.SharedSecretFromConfiguration(configuration));
    /// </code>
    /// </example>
    public static BroadcastingBuilderContext WithHttpTransport(
        this BroadcastingBuilderContext context,
        Action<BroadcastingHttpOptionsBuilder> configure = null
    )
    {
        ArgumentNullException.ThrowIfNull(context);

        var options = GetHttpOptions(context.Services);
        var previousKey = options.SharedSecretKey;
        configure?.Invoke(new BroadcastingHttpOptionsBuilder(options));
        if (previousKey != options.SharedSecretKey)
        {
            if (previousKey != null)
            {
                var previous = context.Services.FirstOrDefault(d =>
                    d.ImplementationInstance is SecretConsumer { Feature: "Broadcasting", Name: HttpBroadcastTransport.ClientName });
                if (previous != null)
                {
                    context.Services.Remove(previous);
                }
            }

            if (!string.IsNullOrWhiteSpace(options.SharedSecretKey))
            {
                context.Services.AddSingleton(new SecretConsumer(options.SharedSecretKey, "Broadcasting", HttpBroadcastTransport.ClientName));
            }
        }

        context.UseTransport(typeof(HttpBroadcastTransport));
        var client = context.Services.AddHttpClient(HttpBroadcastTransport.ClientName);
        if (context.Options.Enabled)
        {
            client.Configure(sender =>
            {
                if (options.RequireHttps)
                {
                    sender.RequireHttps();
                }

                if (options.RequireAuthentication)
                {
                    sender.RequireAuthentication();
                }

                if (options.SharedSecretEnabled)
                {
                    sender.WithBroadcastSharedSecret();
                }

                foreach (var origin in options.TrustedOrigins)
                {
                    sender.WithTrustedOrigin(origin);
                }
            });
        }

        if (options.ReceiverPolicyType != null)
        {
            context.Services.TryAddScoped(typeof(IBroadcastHttpReceiverPolicy), options.ReceiverPolicyType);
        }

        context.Services.TryAddSingleton<ConfiguredBroadcastNodeAddressResolver>();
        context.Services.TryAddSingleton<KestrelBroadcastNodeAddressResolver>();
        context.Services.TryAddSingleton<
            IBroadcastNodeAddressResolver,
            BroadcastNodeAddressResolverChain
        >();

        context.Services.TryAddSingleton<BroadcastingEndpointsOptions>();
        context.Services.AddEndpoints<BroadcastingEndpoints>();
        return context;
    }

    /// <summary>Adds an ordered custom resolver between explicit configuration and Kestrel discovery.</summary>
    /// <typeparam name="TResolver">The custom node-address resolver implementation.</typeparam>
    /// <param name="context">The shared Broadcasting builder.</param>
    /// <param name="order">The ascending custom-resolver order.</param>
    /// <example><code>services.AddBroadcasting().AddNodeAddressResolver&lt;ContainerAddressResolver&gt;(10);</code></example>
    public static BroadcastingBuilderContext AddNodeAddressResolver<TResolver>(
        this BroadcastingBuilderContext context,
        int order = 0
    )
        where TResolver : class, IBroadcastNodeAddressResolver
    {
        ArgumentNullException.ThrowIfNull(context);

        var existing = context
            .Services.Where(descriptor =>
                descriptor.ServiceType == typeof(BroadcastNodeAddressResolverRegistration)
            )
            .Select(descriptor =>
                descriptor.ImplementationInstance as BroadcastNodeAddressResolverRegistration
            )
            .FirstOrDefault(registration => registration?.ResolverType == typeof(TResolver));
        if (existing is not null && existing.Order != order)
        {
            throw new InvalidOperationException(
                $"Broadcast address resolver '{typeof(TResolver).FullName}' is already registered with order {existing.Order}."
            );
        }

        if (existing is null)
        {
            context.Services.AddSingleton(
                new BroadcastNodeAddressResolverRegistration(typeof(TResolver), order)
            );
        }

        context.Services.TryAddSingleton<TResolver>();
        return context;
    }

    /// <summary>Selects the inbound policy independently of the named outbound HTTP client.</summary>
    /// <example><code>services.AddBroadcasting().WithHttpTransport().WithHttpReceiverPolicy&lt;OrdersReceiverPolicy&gt;();</code></example>
    public static BroadcastingBuilderContext WithHttpReceiverPolicy<TPolicy>(this BroadcastingBuilderContext context)
        where TPolicy : class, IBroadcastHttpReceiverPolicy
    {
        ArgumentNullException.ThrowIfNull(context);
        GetHttpOptions(context.Services).SelectReceiverPolicy(typeof(TPolicy));
        context.Services.TryAddScoped<IBroadcastHttpReceiverPolicy, TPolicy>();
        return context;
    }

    private static BroadcastingHttpOptions GetHttpOptions(IServiceCollection services)
    {
        var existing = services.FirstOrDefault(x => x.ServiceType == typeof(BroadcastingHttpOptions));
        if (existing?.ImplementationInstance is BroadcastingHttpOptions options)
        {
            return options;
        }

        var created = new BroadcastingHttpOptions();
        services.AddSingleton(created);
        return created;
    }
}
