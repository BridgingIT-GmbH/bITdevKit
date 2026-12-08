// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace Microsoft.Extensions.DependencyInjection;

using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;

/// <summary>Registers Active Entity types for dependency injection.</summary>
/// <example><code>services.AddActiveEntity(c => c.For&lt;Order, Guid&gt;().UseInMemoryProvider());</code></example>
public static partial class ServiceCollectionExtensions
{
    /// <summary>
    /// Adds Active Entity configuration for multiple entities using a fluent configuration builder.
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="configure">The configuration action for Active Entities.</param>
    /// <returns>The service collection for further configuration.</returns>
    /// <remarks>Defaults on the builder apply to the entities declared in that callback.</remarks>
    /// <example>
    /// <code>
    /// services.AddActiveEntity(c =>
    /// {
    ///     c.For&lt;Customer, CustomerId&gt;();
    ///     c.For&lt;Order, OrderId&gt;().AddDomainEventPublishingBehavior();
    ///     c.UseInMemoryProvider().AddLoggingBehavior();
    /// });
    /// </code>
    /// </example>
    public static IServiceCollection AddActiveEntity(this IServiceCollection services, Action<ActiveEntityConfigurationBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        var builder = new ActiveEntityConfigurationBuilder(services);
        configure(builder);
        builder.Register();
        return services;
    }

    /// <summary>
    /// Adds Active Entity configuration for a specific entity type, returning a builder for further customization.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <typeparam name="TId">The type of the entity's identifier.</typeparam>
    /// <param name="services">The service collection to configure.</param>
    /// <returns>An ActiveEntityBuilder for fluent configuration.</returns>
    /// <remarks>
    /// The entity type is recorded in the <see cref="ActiveEntityRegistry"/> so tooling such as the Entities dashboard can discover it.
    /// </remarks>
    /// <example>
    /// <code>
    /// var builder = services.AddActiveEntity&lt;Customer, CustomerId&gt;();
    /// builder.Configurator.UseInMemoryProvider().AddLoggingBehavior();
    /// builder.Build();
    /// </code>
    /// </example>
    public static ActiveEntityBuilder<TEntity, TId> AddActiveEntity<TEntity, TId>(this IServiceCollection services)
        where TEntity : class, IEntity
    {
        return services == null
            ? throw new ArgumentNullException(nameof(services))
            : new ActiveEntityBuilder<TEntity, TId>(services);
    }
}
