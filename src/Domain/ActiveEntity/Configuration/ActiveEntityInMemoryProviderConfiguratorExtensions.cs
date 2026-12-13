// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace Microsoft.Extensions.DependencyInjection;

using System;
using System.Reflection;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Repositories;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

/// <summary>
/// Selects in-memory persistence for Active Entity registrations.
/// </summary>
/// <example><code>configuration.For&lt;Customer, Guid&gt;().UseInMemoryProvider();</code></example>
public static class ActiveEntityInMemoryProviderConfiguratorExtensions
{
    private static readonly MethodInfo RegisterDefaultProviderMethod = typeof(ActiveEntityInMemoryProviderConfiguratorExtensions)
        .GetMethod(nameof(RegisterDefaultProvider), BindingFlags.Static | BindingFlags.NonPublic);

    /// <summary>Uses in-memory persistence for entities declared in this callback without an explicit provider.</summary>
    /// <param name="builder">The builder for the current callback.</param>
    /// <returns>The builder for further configuration.</returns>
    /// <example><code>services.AddActiveEntity(c => { c.For&lt;Order, Guid&gt;(); c.UseInMemoryProvider(); });</code></example>
    public static ActiveEntityConfigurationBuilder UseInMemoryProvider(this ActiveEntityConfigurationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.UseProvider(c =>
        {
            var descriptor = c.Descriptor;
            var register = RegisterDefaultProviderMethod.MakeGenericMethod(descriptor.EntityType, descriptor.IdType)
                .CreateDelegate<Action<IActiveEntityConfigurator>>();
            register(c);
        });
    }

    /// <summary>
    /// Configures the in-memory provider for the entity using default options.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <typeparam name="TId">The type of the entity's identifier.</typeparam>
    /// <param name="configurator">The entity configurator.</param>
    /// <returns>The configurator instance for fluent chaining.</returns>
    /// <example>
    /// <code>
    /// configurator.UseInMemoryProvider&lt;Customer, CustomerId&gt;()
    ///     .AddLoggingBehavior&lt;Customer, CustomerId&gt;();
    /// </code>
    /// </example>
    public static ActiveEntityConfigurator<TEntity, TId> UseInMemoryProvider<TEntity, TId>(
        this ActiveEntityConfigurator<TEntity, TId> configurator)
        where TEntity : class, IEntity
    {
        ArgumentNullException.ThrowIfNull(configurator);

        RegisterDefaultProvider<TEntity, TId>(configurator);
        return configurator;
    }

    /// <summary>
    /// Configures the in-memory provider for the entity with custom options.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <typeparam name="TId">The type of the entity's identifier.</typeparam>
    /// <param name="configurator">The entity configurator.</param>
    /// <param name="optionsBuilder">The builder for in-memory provider options.</param>
    /// <returns>The configurator instance for fluent chaining.</returns>
    /// <example>
    /// <code>
    /// configurator.UseInMemoryProvider&lt;Order, OrderId&gt;(o => o
    ///     .LoggerFactory(sp.GetRequiredService&lt;ILoggerFactory&gt;())
    ///     .EnableOptimisticConcurrency())
    ///     .AddDomainEventPublishingBehavior&lt;Order, OrderId&gt;();
    /// </code>
    /// </example>
    public static ActiveEntityConfigurator<TEntity, TId> UseInMemoryProvider<TEntity, TId>(
        this ActiveEntityConfigurator<TEntity, TId> configurator,
        Func<ActiveEntityInMemoryProviderOptionsBuilder<TEntity>, ActiveEntityInMemoryProviderOptionsBuilder<TEntity>> optionsBuilder)
        where TEntity : class, IEntity
    {
        ArgumentNullException.ThrowIfNull(configurator);
        ArgumentNullException.ThrowIfNull(optionsBuilder);

        var options = optionsBuilder(new ActiveEntityInMemoryProviderOptionsBuilder<TEntity>()).Build();
        options.Context ??= new InMemoryContext<TEntity>();
        configurator.Services.TryAddScoped<ActiveEntityInMemorySession>();
        configurator.Services.AddSingleton(sp => options);
        return configurator.UseProviderFactory(sp => new ActiveEntityInMemoryProvider<TEntity, TId>(
            sp.GetRequiredService<ILoggerFactory>(),
            sp.GetRequiredService<ActiveEntityInMemoryProviderOptions<TEntity>>(),
            sp.GetRequiredService<ActiveEntityInMemorySession>()));
    }

    private static void RegisterDefaultProvider<TEntity, TId>(IActiveEntityConfigurator configurator)
        where TEntity : class, IEntity
    {
        configurator.Services.TryAddScoped<ActiveEntityInMemorySession>();
        configurator.Services.AddSingleton(sp => new ActiveEntityInMemoryProviderOptions<TEntity> { Context = new InMemoryContext<TEntity>() });
        configurator.UseProviderFactory(sp => new ActiveEntityInMemoryProvider<TEntity, TId>(
            sp.GetRequiredService<ILoggerFactory>(),
            sp.GetRequiredService<ActiveEntityInMemoryProviderOptions<TEntity>>(),
            sp.GetRequiredService<ActiveEntityInMemorySession>()));
    }
}
