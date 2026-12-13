// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain;

using BridgingIT.DevKit.Domain.Model;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Builds the provider and behavior registrations for one Active Entity type.
/// </summary>
/// <param name="services">The service collection for dependency injection.</param>
/// <exception cref="ArgumentNullException">Thrown when services is null.</exception>
/// <example>
/// <code>
/// var services = new ServiceCollection();
/// var builder = new ActiveEntityBuilder&lt;Customer, CustomerId&gt;(services);
/// </code>
/// </example>
public class ActiveEntityBuilder<TEntity, TId>(IServiceCollection services)
    where TEntity : class, IEntity
{
    /// <summary>
    /// Gets the service collection for dependency injection.
    /// </summary>
    /// <example><code>builder.Services.AddLogging();</code></example>
    public IServiceCollection Services { get; } = services ?? throw new ArgumentNullException(nameof(services));

    /// <summary>
    /// Gets the entity configurator for this builder.
    /// </summary>
    /// <example><code>builder.Configurator.UseInMemoryProvider();</code></example>
    public ActiveEntityConfigurator<TEntity, TId> Configurator { get; } = CreateConfigurator(services);

    /// <summary>
    /// Sets the provider factory for the entity.
    /// </summary>
    /// <param name="factory">A function that creates the entity provider using the service provider.</param>
    /// <returns>The builder instance for fluent chaining.</returns>
    /// <example>
    /// <code>
    /// builder.WithProvider(sp => new ActiveEntityInMemoryProvider&lt;Customer, CustomerId&gt;(
    ///     sp.GetRequiredService&lt;ILoggerFactory&gt;(),
    ///     new ActiveEntityInMemoryProviderOptions&lt;Customer&gt; { Context = new InMemoryContext&lt;Customer&gt;() }));
    /// </code>
    /// </example>
    public ActiveEntityBuilder<TEntity, TId> WithProvider(Func<IServiceProvider, IActiveEntityEntityProvider<TEntity, TId>> factory)
    {
        this.Configurator.UseProviderFactory(factory);
        return this;
    }

    /// <summary>
    /// Adds a behavior for the entity with optional configuration options.
    /// </summary>
    /// <typeparam name="TBehavior">The type of the behavior to add.</typeparam>
    /// <param name="options">Optional configuration options for the behavior.</param>
    /// <returns>The builder instance for fluent chaining.</returns>
    /// <example>
    /// <code>
    /// builder.WithBehavior&lt;ActiveEntityEntityLoggingBehavior&lt;Customer&gt;&gt;();
    /// builder.WithBehavior&lt;ActiveEntityDomainEventPublishingBehavior&lt;Customer, CustomerId&gt;&gt;(
    ///     new ActiveEntityDomainEventPublishingBehaviorOptions { PublishBefore = false });
    /// </code>
    /// </example>
    public ActiveEntityBuilder<TEntity, TId> WithBehavior<TBehavior>(object options = null)
        where TBehavior : IActiveEntityBehavior<TEntity>
    {
        this.Configurator.AddBehaviorType(typeof(TBehavior), options);
        return this;
    }

    /// <summary>Selects complete Active Entity operation auditing on this entity builder.</summary>
    /// <example><code>builder.WithAuditing();</code></example>
    public ActiveEntityBuilder<TEntity, TId> WithAuditing(BridgingIT.DevKit.Domain.Repositories.RepositoryAuditOptions options = null)
        => this.WithBehavior<ActiveEntityAuditingBehavior<TEntity>>(options);

    /// <summary>
    /// Builds the configuration and returns the service collection.
    /// </summary>
    /// <returns>The service collection for further configuration.</returns>
    /// <example>
    /// <code>
    /// var services = new ServiceCollection();
    /// var builder = services.AddActiveEntity&lt;Order, OrderId&gt;();
    /// builder.Configurator.UseInMemoryProvider().AddLoggingBehavior();
    /// var configuredServices = builder.Build();
    /// </code>
    /// </example>
    public IServiceCollection Build()
    {
        this.Configurator.Register();
        return this.Services;
    }

    private static ActiveEntityConfigurator<TEntity, TId> CreateConfigurator(IServiceCollection services)
    {
        ActiveEntityConfigurationBuilder.EnsureEntityAvailable(services, typeof(TEntity));
        return new ActiveEntityConfigurator<TEntity, TId>(services);
    }
}
