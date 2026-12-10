// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.DomainModel;

using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;

/// <summary>Shares the database servers across both variants of the model's persistence contract.</summary>
/// <example><code>[Collection(nameof(DomainModelPersistenceCollection))]</code></example>
[CollectionDefinition(nameof(DomainModelPersistenceCollection))]
public sealed class DomainModelPersistenceCollection : ICollectionFixture<DomainModelPersistenceFixture>;

/// <summary>Owns SQL Server, PostgreSQL, and isolated SQLite databases for the shared model contract.</summary>
/// <example><code>var options = fixture.CreateOptions&lt;PurchasingDbContext&gt;(DomainModelProvider.Sqlite);</code></example>
public sealed class DomainModelPersistenceFixture : IAsyncLifetime
{
    private readonly MsSqlContainer sqlServer = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
    private readonly string sqliteDirectory = Path.Combine(Path.GetTempPath(), "bdk-domain-model-" + Guid.NewGuid().ToString("N"));

    /// <summary>Starts both database servers and creates the owned SQLite working directory.</summary>
    /// <example><code>await fixture.InitializeAsync();</code></example>
    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(this.sqliteDirectory);
        try
        {
            await Task.WhenAll(this.sqlServer.StartAsync(), this.postgres.StartAsync());
        }
        catch
        {
            await this.DisposeAsync();
            throw;
        }
    }

    /// <summary>Removes the owned servers, databases, and SQLite files after their contexts have been disposed.</summary>
    /// <example><code>await fixture.DisposeAsync();</code></example>
    public async Task DisposeAsync()
    {
        try
        {
            await Task.WhenAll(this.sqlServer.DisposeAsync().AsTask(), this.postgres.DisposeAsync().AsTask());
        }
        finally
        {
            if (Directory.Exists(this.sqliteDirectory))
            {
                Directory.Delete(this.sqliteDirectory, recursive: true);
            }
        }
    }

    /// <summary>Creates provider options targeting a new database for one scenario and shared by its fresh contexts.</summary>
    /// <example><code>var options = fixture.CreateOptions&lt;PurchasingDbContext&gt;(DomainModelProvider.PostgreSql);</code></example>
    public DbContextOptions<TContext> CreateOptions<TContext>(DomainModelProvider provider) where TContext : DbContext
    {
        var database = "domainmodel_" + Guid.NewGuid().ToString("N");
        var builder = new DbContextOptionsBuilder<TContext>();
        return provider switch
        {
            DomainModelProvider.SqlServer => builder.UseSqlServer(new SqlConnectionStringBuilder(this.sqlServer.GetConnectionString())
            {
                InitialCatalog = database,
                Pooling = false
            }.ConnectionString).Options,
            DomainModelProvider.PostgreSql => builder.UseNpgsql(new NpgsqlConnectionStringBuilder(this.postgres.GetConnectionString())
            {
                Database = database,
                Pooling = false
            }.ConnectionString).Options,
            DomainModelProvider.Sqlite => builder.UseSqlite(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(this.sqliteDirectory, database + ".db"),
                ForeignKeys = true,
                Pooling = false
            }.ConnectionString).Options,
            _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, "Unknown model persistence provider.")
        };
    }
}
