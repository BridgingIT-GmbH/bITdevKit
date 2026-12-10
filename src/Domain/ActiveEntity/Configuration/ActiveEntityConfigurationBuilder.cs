// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain;

using System;
using System.Collections.Generic;
using System.Reflection;
using BridgingIT.DevKit.Domain.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

/// <summary>
/// Configures Active Entity types and defaults within one registration callback.
/// </summary>
/// <remarks>
/// Initializes a new instance of the ActiveEntityConfigurationBuilder class.
/// </remarks>
/// <param name="services">The service collection for dependency injection.</param>
/// <exception cref="ArgumentNullException">Thrown when services is null.</exception>
/// <example>
/// <code>
/// services.AddActiveEntity(c =>
/// {
///     c.For&lt;Customer, CustomerId&gt;();
///     c.UseInMemoryProvider().AddLoggingBehavior();
/// });
/// </code>
/// </example>
public class ActiveEntityConfigurationBuilder(IServiceCollection services)
{
    private static readonly MethodInfo TypedFor = typeof(ActiveEntityConfigurationBuilder)
        .GetMethods(BindingFlags.Public | BindingFlags.Instance)
        .Single(m => m.Name == nameof(For) && m.GetGenericArguments().Length == 2);

    private readonly IServiceCollection services = services ?? throw new ArgumentNullException(nameof(services));
    private readonly Dictionary<Type, (IActiveEntityConfigurator Configurator, Action ApplyProvider, Action Register)> entities = [];
    private readonly List<Func<ActiveEntityDescriptor, (Type Key, Type BehaviorType, object Options)>> behaviors = [];
    private readonly List<Action<IServiceCollection>> behaviorServices = [];
    private readonly object behaviorKey = new();
    private Action<IActiveEntityConfigurator> provider;

    /// <summary>Sets the default provider for entities declared in this callback.</summary>
    /// <param name="configure">The provider registration to apply to each entity without an explicit provider.</param>
    /// <returns>The builder for further configuration.</returns>
    /// <exception cref="InvalidOperationException">A default provider is already configured for this callback.</exception>
    /// <example><code>builder.UseProvider(c => c.UseEntityFrameworkProvider&lt;OrdersDbContext&gt;());</code></example>
    public ActiveEntityConfigurationBuilder UseProvider(Action<IActiveEntityConfigurator> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        if (this.provider != null)
        {
            throw new InvalidOperationException("This AddActiveEntity callback already has a default provider.");
        }

        this.provider = configure;
        return this;
    }

    /// <summary>Adds operation logging to the entities declared in this callback.</summary>
    /// <example><code>builder.AddLoggingBehavior();</code></example>
    public ActiveEntityConfigurationBuilder AddLoggingBehavior()
    {
        this.behaviors.Add(d =>
        {
            var type = typeof(ActiveEntityLoggingBehavior<>).MakeGenericType(d.EntityType);
            return (type, type, null);
        });
        return this;
    }

    /// <summary>Adds audit state to auditable entities declared in this callback.</summary>
    /// <param name="configure">Optional settings. Enable soft deletion explicitly to retain auditable entities.</param>
    /// <returns>The builder for further configuration.</returns>
    /// <example><code>builder.AddAuditStateBehavior(o => o.EnableSoftDelete().AuditUser("sales"));</code></example>
    public ActiveEntityConfigurationBuilder AddAuditStateBehavior(Action<ActiveEntityAuditStateBehaviorOptions> configure = null)
    {
        var options = new ActiveEntityAuditStateBehaviorOptions();
        configure?.Invoke(options);
        var softDelete = options.SoftDeleteEnabled;
        var auditUser = options.AuditUserIdentity;
        this.behaviors.Add(d =>
        {
            if (!typeof(IAuditable).IsAssignableFrom(d.EntityType))
            {
                return default;
            }

            var type = typeof(ActiveEntityAuditStateBehavior<>).MakeGenericType(d.EntityType);
            return (type, type, new ActiveEntityAuditStateBehaviorOptions
            {
                SoftDeleteEnabled = softDelete,
                AuditUserIdentity = auditUser
            });
        });
        return this;
    }

    /// <summary>Adds standalone soft deletion to marker-only entities declared in this callback.</summary>
    /// <param name="configure">Optional retention and visibility settings.</param>
    /// <returns>The builder for further configuration.</returns>
    /// <example><code>builder.AddSoftDeleteBehavior();</code></example>
    public ActiveEntityConfigurationBuilder AddSoftDeleteBehavior(Action<ActiveEntitySoftDeleteBehaviorOptions> configure = null)
    {
        var options = new ActiveEntitySoftDeleteBehaviorOptions();
        configure?.Invoke(options);
        this.behaviors.Add(d =>
        {
            if (!d.IsSoftDeletable || typeof(IAuditable).IsAssignableFrom(d.EntityType)) return default;
            var type = typeof(ActiveEntitySoftDeleteBehavior<>).MakeGenericType(d.EntityType);
            return (type, type, new ActiveEntitySoftDeleteBehaviorOptions
            {
                SoftDeleteEnabled = options.SoftDeleteEnabled,
                ExcludeDeleted = options.ExcludeDeleted
            });
        });
        return this;
    }

    /// <summary>Adds a scoped operation behavior to entities declared in this callback.</summary>
    /// <typeparam name="TBehavior">The operation behavior to resolve from dependency injection.</typeparam>
    /// <returns>The builder for further configuration.</returns>
    /// <example><code>builder.AddBehavior&lt;ModuleMetricsBehavior&gt;();</code></example>
    public ActiveEntityConfigurationBuilder AddBehavior<TBehavior>()
        where TBehavior : class, IActiveEntityOperationBehavior
    {
        var key = this.behaviorKey;
        this.behaviorServices.Add(s => s.TryAddKeyedScoped<TBehavior>(key));
        this.behaviors.Add(d => (
            typeof(TBehavior), typeof(OperationBehaviorAdapter<,>).MakeGenericType(d.EntityType, typeof(TBehavior)), key));
        return this;
    }

    /// <summary>
    /// Configures Active Entity for a specific entity type with its identifier type.
    /// </summary>
    /// <typeparam name="TEntity">The entity type, must inherit from ActiveEntity&lt;TEntity, TId&gt;.</typeparam>
    /// <typeparam name="TId">The type of the entity's identifier.</typeparam>
    /// <param name="configure">Optional configuration action for the entity.</param>
    /// <returns>The entity configurator for fluent chaining.</returns>
    /// <remarks>
    /// The entity type is recorded in the <see cref="ActiveEntityRegistry"/> so tooling such as the Entities dashboard can discover it.
    /// </remarks>
    /// <example>
    /// <code>
    /// builder.For&lt;Customer, CustomerId&gt;(c => c
    ///     .AddLoggingBehavior()
    ///     .UseEntityFrameworkProvider&lt;AppDbContext&gt;());
    /// </code>
    /// </example>
    public ActiveEntityConfigurator<TEntity, TId> For<TEntity, TId>(Action<ActiveEntityConfigurator<TEntity, TId>> configure = null)
        where TEntity : ActiveEntity<TEntity, TId>, IEntity
    {
        var entityType = typeof(TEntity);
        if (this.entities.TryGetValue(entityType, out var existing))
        {
            var configured = (ActiveEntityConfigurator<TEntity, TId>)existing.Configurator;
            configure?.Invoke(configured);
            return configured;
        }

        EnsureEntityAvailable(this.services, entityType);
        var configurator = new ActiveEntityConfigurator<TEntity, TId>(this.services, registerMetadata: false);
        this.entities.Add(entityType, (configurator,
            () => configurator.ApplyDefaultProvider(this.provider),
            () => configurator.Register(this.behaviors.Select(b => b(configurator.Descriptor)))));
        configure?.Invoke(configurator);

        return configurator;
    }

    /// <summary>
    /// Configures Active Entity for an entity type, inferring its identifier type.
    /// </summary>
    /// <typeparam name="TEntity">The entity type, must inherit from ActiveEntity&lt;TEntity, TId&gt;.</typeparam>
    /// <param name="configure">Optional configuration action for the entity.</param>
    /// <returns>The entity configurator for fluent chaining.</returns>
    /// <exception cref="InvalidOperationException">Thrown if TEntity does not inherit from ActiveEntity&lt;TEntity, TId&gt;.</exception>
    /// <example>
    /// <code>
    /// builder.For&lt;Order&gt;(c => c
    ///     .UseInMemoryProvider()
    ///     .AddDomainEventPublishingBehavior(new ActiveEntityDomainEventPublishingBehaviorOptions { PublishBefore = false }));
    /// </code>
    /// </example>
    public IActiveEntityConfigurator For<TEntity>(Action<IActiveEntityConfigurator> configure = null)
        where TEntity : class, IEntity
    {
        var type = typeof(TEntity);
        if (this.entities.TryGetValue(type, out var existing))
        {
            configure?.Invoke(existing.Configurator);
            return existing.Configurator;
        }

        var baseType = type.BaseType;

        while (baseType != null)
        {
            if (baseType.IsGenericType && baseType.GetGenericTypeDefinition() == typeof(ActiveEntity<,>))
            {
                var genericArgs = baseType.GetGenericArguments();
                if (genericArgs.Length == 2 && genericArgs[0] == type)
                {
                    EnsureEntityAvailable(this.services, type);
                    var tIdType = genericArgs[1];
                    var method = TypedFor.MakeGenericMethod(type, tIdType);
                    var configurator = (IActiveEntityConfigurator)method.Invoke(this, [null]);
                    configure?.Invoke(configurator);

                    return configurator;
                }
            }

            baseType = baseType.BaseType;
        }

        throw new InvalidOperationException($"Type {typeof(TEntity).Name} must inherit from ActiveEntity<TEntity, TId>.");
    }

    internal void Register()
    {
        foreach (var entityType in this.entities.Keys)
        {
            EnsureEntityAvailable(this.services, entityType);
        }

        foreach (var entity in this.entities.Values)
        {
            entity.ApplyProvider();
        }

        foreach (var registration in this.behaviorServices)
        {
            registration(this.services);
        }

        foreach (var entity in this.entities.Values)
        {
            entity.Register();
        }
    }

    internal static void EnsureEntityAvailable(IServiceCollection services, Type entityType)
    {
        if (ActiveEntityRegistry.GetOrAdd(services).Contains(entityType))
        {
            throw new InvalidOperationException($"Active Entity '{entityType.FullName}' is already registered. Configure it in one AddActiveEntity registration.");
        }
    }

    private sealed class OperationBehaviorAdapter<TEntity, TBehavior>(IServiceProvider services, object key)
        : ActiveEntityBehaviorBase<TEntity>, IActiveEntityOperationBehavior<TEntity>
        where TEntity : class, IEntity
        where TBehavior : class, IActiveEntityOperationBehavior
    {
        private readonly TBehavior behavior = services.GetRequiredKeyedService<TBehavior>(key);

        public Task<TResult> ExecuteAsync<TResult>(string operation, Func<Task<TResult>> next, CancellationToken cancellationToken) =>
            this.ExecuteAsync(operation, null, next, cancellationToken);

        public Task<TResult> ExecuteAsync<TResult>(string operation, Type providerType, Func<Task<TResult>> next, CancellationToken cancellationToken) =>
            this.behavior.ExecuteAsync(typeof(TEntity), providerType, operation, next, cancellationToken);
    }
}
