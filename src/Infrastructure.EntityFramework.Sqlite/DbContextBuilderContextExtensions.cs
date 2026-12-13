// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace Microsoft.Extensions.DependencyInjection;

using Microsoft.Extensions.Configuration;
using BridgingIT.DevKit.Infrastructure.EntityFramework;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

/// <summary>
/// Configures SQLite health checks and database metrics on the EF Core registration.
/// </summary>
/// <example><code>services.AddSqliteDbContext&lt;CatalogDbContext&gt;(connectionString).WithDatabaseMetrics();</code></example>
public static class DbContextBuilderContextExtensions
{
    /// <summary>Enables database measurements for this registration and applies optional fluent settings.</summary>
    /// <example><code>services.AddSqliteDbContext&lt;CatalogDbContext&gt;(connectionString).WithDatabaseMetrics(m => m.Enabled());</code></example>
    public static SqliteDbContextBuilderContext<TContext> WithDatabaseMetrics<TContext>(
        this SqliteDbContextBuilderContext<TContext> context, Action<DatabaseMetricsOptionsBuilder> configure = null)
        where TContext : DbContext => context.WithDatabaseMetrics(null, configure);

    /// <summary>Binds database monitoring settings and returns the original provider builder.</summary>
    /// <example><code>services.AddSqliteDbContext&lt;CatalogDbContext&gt;(connectionString).WithDatabaseMetrics(configuration.GetSection("DatabaseMetrics"));</code></example>
    public static SqliteDbContextBuilderContext<TContext> WithDatabaseMetrics<TContext>(
        this SqliteDbContextBuilderContext<TContext> context, IConfiguration section, Action<DatabaseMetricsOptionsBuilder> configure = null)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(context);
        var connectionString = context.ConnectionString;
        DatabaseMetricsRegistration.Register(context.Services, "sqlite", "database",
            DatabaseMetricsRegistration.ConfigureDatabase(section, configure),
            () => SqliteDatabaseMetricsReader.ResolveIdentity(connectionString),
            () => new SqliteDatabaseMetricsReader(connectionString));
        return context;
    }

    /// <summary>Enables instance measurements for this registration and applies optional fluent settings.</summary>
    /// <example><code>services.AddSqliteDbContext&lt;CatalogDbContext&gt;(connectionString).WithInstanceMetrics(m => m.Enabled());</code></example>
    public static SqliteDbContextBuilderContext<TContext> WithInstanceMetrics<TContext>(
        this SqliteDbContextBuilderContext<TContext> context, Action<InstanceMetricsOptionsBuilder> configure = null)
        where TContext : DbContext => context.WithInstanceMetrics(null, configure);

    /// <summary>Binds instance monitoring settings and returns the original provider builder.</summary>
    /// <example><code>services.AddSqliteDbContext&lt;CatalogDbContext&gt;(connectionString).WithInstanceMetrics(configuration.GetSection("InstanceMetrics"));</code></example>
    public static SqliteDbContextBuilderContext<TContext> WithInstanceMetrics<TContext>(
        this SqliteDbContextBuilderContext<TContext> context, IConfiguration section, Action<InstanceMetricsOptionsBuilder> configure = null)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(context);
        var connectionString = context.ConnectionString;
        DatabaseMetricsRegistration.Register(context.Services, "sqlite", "instance",
            DatabaseMetricsRegistration.ConfigureInstance(section, configure),
            () => SqliteDatabaseMetricsReader.ResolveIdentity(connectionString),
            () => new SqliteDatabaseMetricsReader(connectionString));
        return context;
    }

    /// <summary>
    /// Registers the standard EF Core DbContext health probe for the configured SQLite context.
    /// </summary>
    /// <typeparam name="TContext">The database context type.</typeparam>
    /// <param name="context">The database context builder context.</param>
    /// <param name="name">An optional health check name. Defaults to the DbContext type name.</param>
    /// <param name="failureStatus">An optional failure status override.</param>
    /// <param name="tags">Optional health check tags.</param>
    /// <returns>The same <paramref name="context"/> instance for fluent chaining.</returns>
    /// <example>
    /// <code>
    /// services.AddSqliteDbContext&lt;CoreDbContext&gt;(o => o.UseConnectionString(connectionString))
    ///     .WithHealthCheck();
    /// </code>
    /// </example>
    public static SqliteDbContextBuilderContext<TContext> WithHealthCheck<TContext>(
        this SqliteDbContextBuilderContext<TContext> context,
        string name = null,
        HealthStatus? failureStatus = null,
        IEnumerable<string> tags = null)
        where TContext : DbContext
    {
        context.Services.AddHealthChecks()
            .AddDbContextCheck<TContext>(
                name ?? typeof(TContext).Name,
                failureStatus,
                tags ?? ["db", "dbcontext", "entityframework", "sqlite"]);

        return context;
    }
}
