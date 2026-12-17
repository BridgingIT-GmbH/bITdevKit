// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Infrastructure.Modules.Subscriptions;

using BridgingIT.DevKit.Examples.WeatherFiesta.Domain.Modules.Subscriptions.Model;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

/// <summary>Owns the subscriptions schema in the example's shared SQL Server database.</summary>
/// <example><code>await context.InitializeSchemaAsync(token);</code></example>
public sealed class SubscriptionsDbContext(DbContextOptions<SubscriptionsDbContext> options) : ModuleDbContextBase(options)
{
    /// <summary>Gets the plans assigned to users.</summary>
    /// <example><code>var count = await context.UserSubscriptions.CountAsync();</code></example>
    public DbSet<UserSubscription> UserSubscriptions => this.Set<UserSubscription>();

    /// <summary>Creates the Subscriptions tables in the shared database when they are missing.</summary>
    /// <example><code>await context.InitializeSchemaAsync(token);</code></example>
    public async Task InitializeSchemaAsync(CancellationToken cancellationToken = default)
    {
        if (!this.Database.IsSqlServer())
        {
            await this.Database.EnsureCreatedAsync(cancellationToken);
            return;
        }

        // EnsureCreated cannot add a second model to a database that already contains Core tables.
        var tableId = await this.Database.SqlQueryRaw<int?>(
            "SELECT OBJECT_ID(N'subscriptions.Subscriptions', N'U') AS [Value]")
            .SingleAsync(cancellationToken);
        if (tableId is null)
        {
            await this.GetService<IRelationalDatabaseCreator>().CreateTablesAsync(cancellationToken);
        }
    }
}
