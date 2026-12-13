// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain;

using System;
using System.Collections.Generic;
using BridgingIT.DevKit.Domain.Model;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Defines operations for i active entity configurator.
/// </summary>
public interface IActiveEntityConfigurator
{
    /// <summary>
    /// Gets the service collection for dependency injection.
    /// </summary>
    IServiceCollection Services { get; }

    /// <summary>Gets the configured entity and ID types, or null if the configurator does not describe them.</summary>
    /// <example><code>var idType = configurator.Descriptor?.IdType;</code></example>
    ActiveEntityDescriptor Descriptor => null;

    /// <summary>
    /// Sets the provider factory for the entity.
    /// </summary>
    /// <param name="factory">A function that creates the entity provider using the service provider.</param>
    /// <returns>The configurator instance for fluent chaining.</returns>
    /// <example>
    /// <code>
    /// configurator.UseProviderFactory(sp => new ActiveEntityInMemoryProvider&lt;Customer, CustomerId&gt;(
    ///     sp.GetRequiredService&lt;ILoggerFactory&gt;(),
    ///     new ActiveEntityInMemoryProviderOptions&lt;Customer&gt; { Context = new InMemoryContext&lt;Customer&gt;() }));
    /// </code>
    /// </example>
    IActiveEntityConfigurator UseProviderFactory(Func<IServiceProvider, object> factory);

    /// <summary>
    /// Adds a behavior type for the entity with optional configuration options.
    /// </summary>
    /// <param name="behaviorType">The type of the behavior to add.</param>
    /// <param name="options">Optional configuration options for the behavior.</param>
    /// <returns>The configurator instance for fluent chaining.</returns>
    /// <example>
    /// <code>
    /// configurator.AddBehaviorType(typeof(ActiveEntityEntityLoggingBehavior&lt;Order&gt;));
    /// configurator.AddBehaviorType(typeof(ActiveEntityDomainEventPublishingBehavior&lt;Order, OrderId&gt;),
    ///     new ActiveEntityDomainEventPublishingBehaviorOptions { PublishBefore = false });
    /// </code>
    /// </example>
    IActiveEntityConfigurator AddBehaviorType(Type behaviorType, object options = null);
}

/// <summary>
/// Configures the provider and behaviors for one Active Entity type.
/// </summary>
/// <param name="services">The service collection for dependency injection.</param>
/// <param name="registrations">Optional list to collect service registrations.</param>
/// <exception cref="ArgumentNullException">Thrown when services is null.</exception>
/// <example>
/// <code>
/// var services = new ServiceCollection();
/// var registrations = new List&lt;Action&lt;IServiceCollection&gt;&gt;();
/// var configurator = new ActiveEntityConfigurator&lt;Customer, CustomerId&gt;(services, registrations);
/// </code>
/// </example>
public class ActiveEntityConfigurator<TEntity, TId> : IActiveEntityConfigurator
    where TEntity : class, IEntity
{
    private static readonly ActiveEntityDescriptor EntityDescriptor = new(
        typeof(TEntity), typeof(TId), typeof(ISoftDeletable).IsAssignableFrom(typeof(TEntity)));

    private Func<IServiceProvider, IActiveEntityEntityProvider<TEntity, TId>> providerFactory;
    private readonly List<(Type behaviorType, object options)> behaviors = [];
    private AuditBoundaryRegistrationCatalog auditRegistrations;
    private bool registered;

    /// <summary>Creates a configurator and records the entity for discovery.</summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="registrations">An optional list that receives the action to apply the provider and behaviors.</param>
    /// <example><code>var configurator = new ActiveEntityConfigurator&lt;Customer, CustomerId&gt;(services, registrations);</code></example>
    public ActiveEntityConfigurator(IServiceCollection services, List<Action<IServiceCollection>> registrations = null)
        : this(services, registerMetadata: true)
    {
        registrations?.Add(s => this.Register(registrationServices: s));
    }

    internal ActiveEntityConfigurator(IServiceCollection services, bool registerMetadata)
    {
        this.Services = services ?? throw new ArgumentNullException(nameof(services));
        if (registerMetadata)
        {
            this.RegisterMetadata();
        }
    }

    /// <summary>
    /// Gets the services.
    /// </summary>
    /// <example><code>configurator.Services.AddLogging();</code></example>
    public IServiceCollection Services { get; }

    /// <summary>Gets the entity metadata used for provider registration and discovery.</summary>
    /// <example><code>var idType = configurator.Descriptor.IdType;</code></example>
    public ActiveEntityDescriptor Descriptor => EntityDescriptor;

    /// <summary>
    /// Sets the provider factory for the entity using a non-generic factory function.
    /// </summary>
    /// <param name="factory">A function that creates the entity provider using the service provider.</param>
    /// <returns>The configurator instance as an interface for non-generic chaining.</returns>
    /// <example>
    /// <code>
    /// configurator.UseProviderFactory(sp => new ActiveEntityInMemoryProvider&lt;Customer, CustomerId&gt;(
    ///     sp.GetRequiredService&lt;ILoggerFactory&gt;(),
    ///     new ActiveEntityInMemoryProviderOptions&lt;Customer&gt; { Context = new InMemoryContext&lt;Customer&gt;() }));
    /// </code>
    /// </example>
    public IActiveEntityConfigurator UseProviderFactory(Func<IServiceProvider, object> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);

        return this.UseProviderFactory(sp => (IActiveEntityEntityProvider<TEntity, TId>)factory(sp));
    }

    /// <summary>
    /// Sets the provider factory for the entity using a generic factory function.
    /// </summary>
    /// <param name="factory">A function that creates the entity provider using the service provider.</param>
    /// <returns>The configurator instance for fluent chaining with entity-specific methods.</returns>
    /// <example>
    /// <code>
    /// configurator.UseProviderFactory(sp => new ActiveEntityInMemoryProvider&lt;Order, OrderId&gt;(
    ///     sp.GetRequiredService&lt;ILoggerFactory&gt;(),
    ///     new ActiveEntityInMemoryProviderOptions&lt;Order&gt; { Context = new InMemoryContext&lt;Order&gt;() }))
    ///     .AddLoggingBehavior&lt;Order, OrderId&gt;();
    /// </code>
    /// </example>
    public ActiveEntityConfigurator<TEntity, TId> UseProviderFactory(Func<IServiceProvider, IActiveEntityEntityProvider<TEntity, TId>> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);

        this.providerFactory = factory;
        return this;
    }

    /// <summary>Selects complete operation auditing for this configured entity without enabling property history.</summary>
    /// <example><code>configuration.For&lt;Customer, Guid&gt;().UseInMemoryProvider().WithAuditing();</code></example>
    public ActiveEntityConfigurator<TEntity, TId> WithAuditing(BridgingIT.DevKit.Domain.Repositories.RepositoryAuditOptions options = null)
    {
        this.AddBehaviorType(typeof(ActiveEntityAuditingBehavior<TEntity>), options);
        return this;
    }

    /// <summary>
    /// Adds behavior type.
    /// </summary>
    /// <param name="behaviorType">The behavior type used by the operation.</param>
    /// <param name="options">The options controlling the operation.</param>
    /// <returns>The configurator for further configuration.</returns>
    /// <example><code>configurator.AddBehaviorType(typeof(ActiveEntityLoggingBehavior&lt;Customer&gt;));</code></example>
    public IActiveEntityConfigurator AddBehaviorType(Type behaviorType, object options = null)
    {
        ArgumentNullException.ThrowIfNull(behaviorType);

        if (!typeof(IActiveEntityBehavior<TEntity>).IsAssignableFrom(behaviorType))
        {
            throw new ArgumentException($"Type {behaviorType.Name} does not implement IActiveEntityBehavior<{typeof(TEntity).Name}>.", nameof(behaviorType));
        }

        if (behaviorType == typeof(ActiveEntityAuditingBehavior<TEntity>))
        {
            if (this.HasBehaviorType(behaviorType)) return this;
            this.auditRegistrations?.Select("Operation", typeAlias: typeof(TEntity).Name);
        }

        this.behaviors.Add((behaviorType, options));
        return this;
    }

    /// <summary>Checks whether a behavior type has been configured for this entity.</summary>
    /// <example><code>var logs = configurator.HasBehaviorType(typeof(ActiveEntityLoggingBehavior&lt;Customer&gt;));</code></example>
    public bool HasBehaviorType(Type behaviorType) => this.behaviors.Any(b => b.behaviorType == behaviorType);

    internal void ApplyDefaultProvider(Action<IActiveEntityConfigurator> configure)
    {
        if (this.providerFactory == null)
        {
            configure?.Invoke(this);
        }
    }

    internal void Register(
        IEnumerable<(Type Key, Type BehaviorType, object Options)> defaults = null,
        IServiceCollection registrationServices = null)
    {
        if (this.registered)
        {
            return;
        }

        this.RegisterMetadata();
        registrationServices ??= this.Services;
        if (this.providerFactory is { } factory)
        {
            registrationServices.AddScoped(factory);
        }

        var sharedKeys = new HashSet<Type>();
        foreach (var (key, behaviorType, options) in defaults ?? [])
        {
            if (behaviorType == null || !sharedKeys.Add(key))
            {
                continue;
            }

            var configured = this.behaviors.LastOrDefault(b => b.behaviorType == key);
            if (configured.behaviorType != null)
            {
                RegisterBehavior(registrationServices, configured.behaviorType, configured.options);
            }
            else
            {
                RegisterBehavior(registrationServices, behaviorType, options);
            }
        }

        foreach (var (behaviorType, options) in this.behaviors)
        {
            if (!sharedKeys.Contains(behaviorType))
            {
                RegisterBehavior(registrationServices, behaviorType, options);
            }
        }

        this.registered = true;
    }

    private static void RegisterBehavior(IServiceCollection services, Type behaviorType, object options)
    {
        services.AddScoped(typeof(IActiveEntityBehavior<TEntity>), sp =>
            options != null
                ? ActivatorUtilities.CreateInstance(sp, behaviorType, options)
                : ActivatorUtilities.CreateInstance(sp, behaviorType));
    }

    private void RegisterMetadata()
    {
        if (this.auditRegistrations != null)
        {
            return;
        }

        ActiveEntityRegistry.GetOrAdd(this.Services).Register(EntityDescriptor);
        var catalog = new AuditBoundaryRegistrationCatalog("ActiveEntity", "Operation");
        catalog.Select("Operation", this.HasBehaviorType(typeof(ActiveEntityAuditingBehavior<TEntity>)) ? "selected" : "omitted", typeof(TEntity).Name);
        this.Services.AddSingleton<IAuditBoundaryRegistrationSource>(catalog);
        this.auditRegistrations = catalog;
    }
}
