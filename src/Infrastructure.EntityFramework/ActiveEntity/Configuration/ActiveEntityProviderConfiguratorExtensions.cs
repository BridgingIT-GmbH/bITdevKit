// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

using System.Reflection;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Infrastructure.EntityFramework.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// Configures EF Core persistence for ActiveEntity types.
/// </summary>
/// <example><code>cfg.For&lt;Customer, CustomerId&gt;().UseEntityFrameworkProvider&lt;ActiveEntityDbContext&gt;();</code></example>
public static class ActiveEntityProviderConfiguratorExtensions
{
    private static readonly MethodInfo RegisterShorthandProviderMethod = typeof(ActiveEntityProviderConfiguratorExtensions)
        .GetMethod(nameof(RegisterShorthandProvider), BindingFlags.Static | BindingFlags.NonPublic);

    /// <summary>Uses the registered EF Core context for entities declared in this callback without an explicit provider.</summary>
    /// <typeparam name="TContext">The registered DbContext type.</typeparam>
    /// <param name="builder">The builder for the current callback.</param>
    /// <returns>The builder for further configuration.</returns>
    /// <example><code>services.AddActiveEntity(c => { c.For&lt;Order, Guid&gt;(); c.UseEntityFrameworkProvider&lt;OrdersDbContext&gt;(); });</code></example>
    public static ActiveEntityConfigurationBuilder UseEntityFrameworkProvider<TContext>(this ActiveEntityConfigurationBuilder builder)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.UseProvider(c => c.UseEntityFrameworkProvider<TContext>());
    }

    /// <summary>Uses the registered EF Core context and default provider options for the configured entity.</summary>
    /// <typeparam name="TContext">The registered DbContext type.</typeparam>
    /// <param name="configurator">The configurator for the entity.</param>
    /// <returns>The configurator through its provider-independent interface.</returns>
    /// <remarks>Call type-specific configuration methods before this shorthand.</remarks>
    /// <exception cref="ArgumentException">The configurator does not describe its entity and ID types.</exception>
    /// <example>
    /// <code>
    /// cfg.For&lt;Customer, CustomerId&gt;()
    ///     .AddLoggingBehavior()
    ///     .UseEntityFrameworkProvider&lt;ActiveEntityDbContext&gt;();
    /// </code>
    /// </example>
    public static IActiveEntityConfigurator UseEntityFrameworkProvider<TContext>(this IActiveEntityConfigurator configurator)
        where TContext : DbContext =>
        configurator.UseEntityFrameworkProvider<TContext>(null);

    /// <summary>Uses the registered EF Core context and configures provider options for this entity.</summary>
    /// <typeparam name="TContext">The registered DbContext type.</typeparam>
    /// <param name="configurator">The configurator for the entity.</param>
    /// <param name="configure">The callback that sets provider options. Null uses the default options.</param>
    /// <returns>The configurator through its provider-independent interface.</returns>
    /// <remarks>Call type-specific configuration methods before this shorthand.</remarks>
    /// <exception cref="ArgumentException">The configurator does not describe its entity and ID types.</exception>
    /// <example>
    /// <code>
    /// c.For&lt;Order, OrderId&gt;()
    ///     .UseEntityFrameworkProvider&lt;OrdersDbContext&gt;(p => p.WithGenericMergeStrategy(o => o.MaxDepth = 10));
    /// </code>
    /// </example>
    public static IActiveEntityConfigurator UseEntityFrameworkProvider<TContext>(
        this IActiveEntityConfigurator configurator, Action<EntityFrameworkActiveEntityProviderOptionsBuilder> configure)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(configurator);

        var descriptor = configurator.Descriptor
            ?? throw new ArgumentException("The configurator must describe its entity and ID types.", nameof(configurator));
        var register = RegisterShorthandProviderMethod
            .MakeGenericMethod(descriptor.EntityType, descriptor.IdType, typeof(TContext))
            .CreateDelegate<Func<IActiveEntityConfigurator, GenericEntityMergeStrategy.Options, IActiveEntityConfigurator>>();

        if (configure is null)
        {
            return register(configurator, null);
        }

        var builder = new EntityFrameworkActiveEntityProviderOptionsBuilder();
        configure(builder);
        return register(configurator, builder.GetMergeOptions());
    }

    /// <summary>
    /// Configures the Entity Framework provider for the entity using default options.
    /// </summary>
    /// <typeparam name="TEntity">The configured entity type.</typeparam>
    /// <typeparam name="TId">The entity identifier type.</typeparam>
    /// <typeparam name="TContext">The DbContext type.</typeparam>
    /// <param name="configurator">The entity configurator.</param>
    /// <returns>The configurator instance for fluent chaining.</returns>
    /// <example>
    /// <code>
    /// cfg.For&lt;Customer, CustomerId&gt;()
    ///     .UseEntityFrameworkProvider&lt;Customer, CustomerId, ActiveEntityDbContext&gt;()
    ///     .AddLoggingBehavior();
    /// </code>
    /// </example>
    public static ActiveEntityConfigurator<TEntity, TId> UseEntityFrameworkProvider<TEntity, TId, TContext>(
        this ActiveEntityConfigurator<TEntity, TId> configurator)
        where TEntity : class, IEntity
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(configurator);

        RegisterShorthandProvider<TEntity, TId, TContext>(configurator, null);

        return configurator;
    }

    /// <summary>
    /// Configures the Entity Framework provider for the entity with custom options.
    /// </summary>
    /// <typeparam name="TEntity">The configured entity type.</typeparam>
    /// <typeparam name="TId">The entity identifier type.</typeparam>
    /// <typeparam name="TContext">The DbContext type.</typeparam>
    /// <param name="configurator">The entity configurator.</param>
    /// <param name="optionsBuilder">The builder for Entity Framework provider options.</param>
    /// <returns>The configurator instance for fluent chaining.</returns>
    /// <example>
    /// <code>
    /// cfg.For&lt;Order, OrderId&gt;()
    ///     .UseEntityFrameworkProvider&lt;Order, OrderId, ActiveEntityDbContext&gt;(o => o
    ///         .EnableOptimisticConcurrency()
    ///         .MergeStrategy(OrderMergeStrategy))
    ///     .AddDomainEventPublishingBehavior();
    /// </code>
    /// </example>
    public static ActiveEntityConfigurator<TEntity, TId> UseEntityFrameworkProvider<TEntity, TId, TContext>(
        this ActiveEntityConfigurator<TEntity, TId> configurator,
        Func<EntityFrameworkActiveEntityProviderOptionsBuilder<TContext, TEntity>, EntityFrameworkActiveEntityProviderOptionsBuilder<TContext, TEntity>> optionsBuilder)
        where TEntity : class, IEntity
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(configurator);
        ArgumentNullException.ThrowIfNull(optionsBuilder);

        var options = optionsBuilder(new EntityFrameworkActiveEntityProviderOptionsBuilder<TContext, TEntity>()).Build();
        RegisterProvider<TEntity, TId, TContext>(configurator, _ => options);
        return configurator;
    }

    /// <summary>
    /// Configures the Entity Framework provider for the entity using a builder to specify the DbContext type.
    /// The DbContext must be pre-registered in the service collection (e.g., via AddDbContext).
    /// </summary>
    /// <typeparam name="TEntity">The entity type, inferred from the configurator.</typeparam>
    /// <typeparam name="TId">The type of the entity's identifier, inferred from the configurator.</typeparam>
    /// <param name="configurator">The entity configurator.</param>
    /// <param name="builder">A configuration action for the Entity Framework provider builder.</param>
    /// <returns>The configurator instance for fluent chaining.</returns>
    /// <example>
    /// <code>
    /// services.AddDbContext&lt;ActiveEntityDbContext&gt;(options => options.UseSqlServer(connectionString));
    /// services.AddActiveEntity(cfg =>
    /// {
    ///     cfg.For&lt;Customer, CustomerId&gt;()
    ///         .UseEntityFrameworkProvider(builder => builder.Context&lt;ActiveEntityDbContext&gt;())
    ///         .AddLoggingBehavior();
    /// });
    /// </code>
    /// </example>
    public static ActiveEntityConfigurator<TEntity, TId> UseEntityFrameworkProvider<TEntity, TId>(
        this ActiveEntityConfigurator<TEntity, TId> configurator,
        Action<ActiveEntityFrameworkProviderBuilder<TEntity, TId>> builder)
        where TEntity : class, IEntity
    {
        ArgumentNullException.ThrowIfNull(configurator);
        ArgumentNullException.ThrowIfNull(builder);

        var providerBuilder = new ActiveEntityFrameworkProviderBuilder<TEntity, TId>(configurator.Services);
        builder(providerBuilder);
        providerBuilder.Build(configurator);

        return configurator;
    }

    private static IActiveEntityConfigurator RegisterShorthandProvider<TEntity, TId, TContext>(
        IActiveEntityConfigurator configurator, GenericEntityMergeStrategy.Options mergeOptions)
        where TEntity : class, IEntity
        where TContext : DbContext =>
        RegisterProvider<TEntity, TId, TContext>(configurator, sp =>
        {
            var builder = new EntityFrameworkActiveEntityProviderOptionsBuilder<TContext, TEntity>()
                .LoggerFactory(sp.GetRequiredService<ILoggerFactory>());
            if (mergeOptions != null)
            {
                builder.GenericMergeStrategy(mergeOptions);
            }

            return builder.Build();
        });

    private static IActiveEntityConfigurator RegisterProvider<TEntity, TId, TContext>(
        IActiveEntityConfigurator configurator, Func<IServiceProvider, EntityFrameworkActiveEntityProviderOptions<TContext, TEntity>> optionsFactory)
        where TEntity : class, IEntity
        where TContext : DbContext
    {
        configurator.Services.AddSingleton(optionsFactory);
        return configurator.UseProviderFactory(sp => new EntityFrameworkActiveEntityProvider<TEntity, TId, TContext>(
            sp.GetRequiredService<TContext>(),
            sp.GetRequiredService<EntityFrameworkActiveEntityProviderOptions<TContext, TEntity>>(),
            sp.GetService<EntityFrameworkBulkInsertBinding<TEntity, TContext>>()));
    }
}

/// <summary>
/// A builder class for configuring the Entity Framework provider without managing DbContext registration.
/// </summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
/// <typeparam name="TId">The type of the entity's identifier.</typeparam>
/// <remarks>
/// Initializes a new instance of the ActiveRecordEntityFrameworkProviderBuilder class.
/// </remarks>
/// <param name="services">The service collection for dependency injection.</param>
public class ActiveEntityFrameworkProviderBuilder<TEntity, TId>(IServiceCollection services)
    where TEntity : class, IEntity
{
    private readonly IServiceCollection services = services ?? throw new ArgumentNullException(nameof(services));
    private Type contextType;
    private Func<IServiceProvider, object> optionsFactory;
    private object options;

    /// <summary>
    /// Specifies the DbContext type to use for the Entity Framework provider.
    /// The DbContext must be pre-registered in the service collection.
    /// </summary>
    /// <typeparam name="TContext">The DbContext type.</typeparam>
    /// <returns>The builder instance for fluent chaining.</returns>
    /// <example>
    /// <code>
    /// .UseEntityFrameworkProvider(o => o.UseContext&lt;ActiveRecordDbContext&gt;())
    /// </code>
    /// </example>
    public ActiveEntityFrameworkProviderBuilder<TEntity, TId> Context<TContext>()
        where TContext : DbContext
    {
        this.contextType = typeof(TContext);

        return this;
    }

    /// <summary>
    /// Specifies custom options for the Entity Framework provider.
    /// </summary>
    /// <typeparam name="TContext">The DbContext type, must be pre-registered.</typeparam>
    /// <param name="optionsFactory">A factory function to create provider options.</param>
    /// <returns>The builder instance for fluent chaining.</returns>
    /// <example>
    /// <code>
    /// .UseEntityFrameworkProvider(o => o
    ///     .UseContext&lt;ActiveRecordDbContext&gt;()
    ///     .WithOptions&lt;ActiveRecordDbContext&gt;(sp => new ActiveRecordEntityFrameworkProviderOptions&lt;ActiveRecordDbContext, Customer&gt;(
    ///         sp.GetRequiredService&lt;ILoggerFactory&gt;()) { EnableOptimisticConcurrency = true }))
    /// </code>
    /// </example>
    public ActiveEntityFrameworkProviderBuilder<TEntity, TId> Options<TContext>(Func<IServiceProvider, EntityFrameworkActiveEntityProviderOptions<TContext, TEntity>> optionsFactory)
        where TContext : DbContext
    {
        //if (this.contextType == null || this.contextType != typeof(TContext))
        //{
        //    throw new InvalidOperationException("Context type must be set with UseContext<TContext> before WithOptions.");
        //}

        this.contextType = typeof(TContext);
        this.optionsFactory = sp => optionsFactory(sp) ?? throw new ArgumentNullException(nameof(optionsFactory));

        return this;
    }

    /// <summary>
    /// Executes the options operation.
    /// </summary>
    /// <typeparam name="TContext">The context type.</typeparam>
    /// <param name="optionsBuilder">The options builder used by the operation.</param>
    /// <returns>The result of the operation.</returns>
    public ActiveEntityFrameworkProviderBuilder<TEntity, TId> Options<TContext>(Builder<EntityFrameworkActiveEntityProviderOptionsBuilder<TContext, TEntity>, EntityFrameworkActiveEntityProviderOptions<TContext, TEntity>> optionsBuilder)
        where TContext : DbContext
    {
        //if (this.contextType == null || this.contextType != typeof(TContext))
        //{
        //    throw new InvalidOperationException("Context type must be set with UseContext<TContext> before WithOptions.");
        //}

        this.contextType = typeof(TContext);
        this.options = optionsBuilder(new EntityFrameworkActiveEntityProviderOptionsBuilder<TContext, TEntity>()).Build();

        return this;
    }

    /// <summary>
    /// Builds the Entity Framework provider configuration and registers the provider factory with the configurator.
    /// </summary>
    /// <param name="configurator">The entity configurator to update with the provider factory.</param>
    /// <exception cref="InvalidOperationException">Thrown if the DbContext type is not specified.</exception>
    internal void Build(ActiveEntityConfigurator<TEntity, TId> configurator)
    {
        if (this.contextType == null)
        {
            throw new InvalidOperationException("DbContext type must be specified by using Context<TContext>.");
        }

        var options = this.options ??
            this.optionsFactory?.Invoke(this.services.BuildServiceProvider()) ??
            this.CreateDefaultOptions(this.contextType, this.services.BuildServiceProvider().GetRequiredService<ILoggerFactory>());

        configurator.Services.AddSingleton(sp => options);

        configurator.UseProviderFactory(sp =>
        {
            var context = sp.GetRequiredService(this.contextType) as DbContext;
            if (context == null)
            {
                throw new InvalidOperationException($"DbContext of type {this.contextType.Name} is not registered in the service collection.");
            }

            var binding = sp.GetService(typeof(EntityFrameworkBulkInsertBinding<,>).MakeGenericType(typeof(TEntity), this.contextType));
            var providerType = typeof(EntityFrameworkActiveEntityProvider<,,>).MakeGenericType(typeof(TEntity), typeof(TId), this.contextType);
            return (IActiveEntityEntityProvider<TEntity, TId>)Activator.CreateInstance(providerType, context, options, binding);
        });
    }

    private object CreateDefaultOptions(Type contextType, ILoggerFactory loggerFactory)
    {
        return Activator.CreateInstance(typeof(EntityFrameworkActiveEntityProviderOptions<,>).MakeGenericType(contextType, typeof(TEntity)), loggerFactory);
    }
}
