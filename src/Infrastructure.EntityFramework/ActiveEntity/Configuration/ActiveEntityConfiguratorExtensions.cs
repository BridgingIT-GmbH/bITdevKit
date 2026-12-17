// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

using BridgingIT.DevKit.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;

/// <summary>
/// Registers EF Core behaviors for Active Entities.
/// </summary>
/// <example><code>configuration.For&lt;Order, int&gt;().UseEntityFrameworkProvider&lt;Store&gt;().AddChangeHistoryBehavior&lt;Store&gt;();</code></example>
public static class ActiveEntityConfiguratorExtensions
{
    /// <summary>Captures ActiveEntity writes and enables restore through the same provider.</summary>
    /// <example><code>configuration.For&lt;Order, int&gt;().UseEntityFrameworkProvider&lt;Store&gt;().AddChangeHistoryBehavior&lt;Store&gt;();</code></example>
    public static IActiveEntityConfigurator AddChangeHistoryBehavior<TContext>(this IActiveEntityConfigurator configurator)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(configurator);
        var descriptor = configurator.Descriptor ?? throw new InvalidOperationException("Change history requires an entity descriptor.");
        var entity = descriptor.EntityType;
        var id = descriptor.IdType;
        var service = typeof(IActiveEntityChangeHistoryStore<,>).MakeGenericType(entity, typeof(TContext));
        var store = typeof(ActiveEntityChangeHistoryStore<,,>).MakeGenericType(entity, id, typeof(TContext));
        if (configurator.Services.Any(registration => registration.ServiceType == service && registration.ImplementationType == store))
        {
            return configurator;
        }

        configurator.Services.TryAddScoped(service, store);
        return configurator.AddBehaviorType(typeof(ActiveEntityChangeHistoryBehavior<,,>).MakeGenericType(entity, id, typeof(TContext)));
    }

    /// <summary>Registers change history for a typed EF ActiveEntity configuration.</summary>
    /// <example><code>configuration.For&lt;Order, int&gt;().AddChangeHistoryBehavior&lt;Order, int, Store&gt;();</code></example>
    public static ActiveEntityConfigurator<TEntity, TId> AddChangeHistoryBehavior<TEntity, TId, TContext>(
        this ActiveEntityConfigurator<TEntity, TId> configurator)
        where TEntity : ActiveEntity<TEntity, TId>
        where TContext : DbContext
    {
        configurator.AddChangeHistoryBehavior<TContext>();
        return configurator;
    }

    /// <summary>
    /// Adds a domain event outbox publishing behavior for the entity with optional configuration options.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <typeparam name="TId">The type of the entity's identifier.</typeparam>
    /// <typeparam name="TContext">The DbContext type implementing IOutboxDomainEventContext.</typeparam>
    /// <param name="configurator">The entity configurator.</param>
    /// <param name="options">Optional configuration options for the behavior.</param>
    /// <returns>The configurator instance for fluent chaining.</returns>
    /// <example>
    /// <code>
    /// configurator.AddDomainEventOutboxPublishingBehavior&lt;Order, OrderId, DbContext&gt;(
    ///     new ActiveRecordDomainEventPublishingBehaviorOptions { PublishBefore = false });
    /// </code>
    /// </example>
    public static ActiveEntityConfigurator<TEntity, TId> AddDomainEventOutboxPublishingBehavior<TEntity, TId, TContext>(
        this ActiveEntityConfigurator<TEntity, TId> configurator,
        ActiveEntityDomainEventPublishingBehaviorOptions options = null)
        where TEntity : ActiveEntity<TEntity, TId>
        where TContext : DbContext, IOutboxDomainEventContext
    {
        configurator.AddBehaviorType(
            typeof(ActiveEntityDomainEventOutboxPublishingBehavior<TEntity, TId, TContext>), options ?? new ActiveEntityDomainEventPublishingBehaviorOptions());
        return configurator;
    }
}
