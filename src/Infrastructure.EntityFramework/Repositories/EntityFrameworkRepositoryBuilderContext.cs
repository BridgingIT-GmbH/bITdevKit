// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace Microsoft.Extensions.DependencyInjection;

using BridgingIT.DevKit.Infrastructure.EntityFramework;
using BridgingIT.DevKit.Infrastructure.EntityFramework.Repositories;
using Configuration;
using Extensions;

/// <summary>
/// Represents entity framework repository builder context.
/// </summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
/// <typeparam name="TContext">The context type.</typeparam>
/// <param name="services">The service collection to configure.</param>
/// <param name="lifetime">The lifetime used by the operation.</param>
/// <param name="configuration">The configuration to apply.</param>
/// <example><code>services.AddEntityFrameworkRepository&lt;Order, OrdersDbContext&gt;().WithGenericMergeStrategy(o => o.MaxDepth = 1);</code></example>
public class EntityFrameworkRepositoryBuilderContext<TEntity, TContext>(
    IServiceCollection services,
    ServiceLifetime lifetime = ServiceLifetime.Scoped,
    IConfiguration configuration = null) : RepositoryBuilderContext<TEntity>(services, lifetime, configuration)
    where TEntity : class, IEntity
    where TContext : DbContext
{
    private GenericEntityMergeStrategy.Options mergeOptions;
    private bool canConfigureMerge;

    internal void RegisterDirectRepository()
    {
        var descriptor = ServiceDescriptor.Describe(typeof(IGenericRepository<TEntity>), sp =>
            new EntityFrameworkRepositoryWrapper<TEntity, TContext>(
                sp.GetRequiredService<ILoggerFactory>(), sp.GetRequiredService<TContext>(), this.mergeOptions), this.Lifetime);
        this.Services.TryAdd(descriptor);
        this.canConfigureMerge = this.Services.Contains(descriptor);
    }

    /// <summary>Enables the EF Core graph merge for updates and upserts on this repository registration.</summary>
    /// <param name="configure">An optional callback that configures the merge.</param>
    /// <returns>The builder for further configuration.</returns>
    /// <exception cref="InvalidOperationException">The registration does not map the repository entity directly to EF Core.</exception>
    /// <example><code>builder.WithGenericMergeStrategy(o => o.MaxDepth = 1).WithTransactions();</code></example>
    public EntityFrameworkRepositoryBuilderContext<TEntity, TContext> WithGenericMergeStrategy(Action<GenericEntityMergeStrategy.Options> configure = null)
    {
        if (!this.canConfigureMerge)
        {
            throw new InvalidOperationException("Configure the generic merge on the original registration of a directly mapped EF Core repository.");
        }

        var options = new GenericEntityMergeStrategy.Options();
        configure?.Invoke(options);
        this.mergeOptions = options;

        return this;
    }

    /// <summary>
    /// Executes the with transactions operation.
    /// </summary>
    /// <returns>The result of the operation.</returns>
    public EntityFrameworkRepositoryBuilderContext<TEntity, TContext> WithTransactions()
    {
        switch (this.Lifetime)
        {
            case ServiceLifetime.Singleton:
                this.Services
                    .AddSingleton<IRepositoryTransaction<TEntity>,
                        EntityFrameworkTransactionWrapper<TEntity, TContext>>();

                break;
            case ServiceLifetime.Transient:
                this.Services
                    .AddTransient<IRepositoryTransaction<TEntity>,
                        EntityFrameworkTransactionWrapper<TEntity, TContext>>();

                break;
            default:
                this.Services
                    .AddScoped<IRepositoryTransaction<TEntity>, EntityFrameworkTransactionWrapper<TEntity, TContext>>();

                break;
        }

        return this;
    }
}
