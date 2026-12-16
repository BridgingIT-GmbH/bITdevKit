// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.Secrets;

using BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.Jobs;
using BridgingIT.DevKit.Infrastructure.LiteDb;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

/// <summary>Allocates a fresh database per contract case and reuses only the disposable database servers.</summary>
/// <example><code>var register = await fixture.CreateAsync("sqlite");</code></example>
public sealed class SecretDatabaseFixture : IAsyncLifetime
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("bdk-secret-contract-");
    private JobsTestEnvironmentFixture servers;

    /// <summary>Defers Docker startup so the file-backed cases can run independently.</summary>
    /// <example><code>await fixture.InitializeAsync();</code></example>
    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>Creates one schema and returns a registration that can reopen it across host restarts.</summary>
    /// <example><code>var register = await fixture.CreateAsync("postgres"); register(services);</code></example>
    public async Task<Action<IServiceCollection>> CreateAsync(string engine)
    {
        var name = $"secrets_{Guid.NewGuid():N}";
        var file = Path.Combine(this.directory.FullName, name + ".db");
        Action<DbContextOptionsBuilder> configure;
        switch (engine)
        {
            case "litedb":
                global::LiteDB.LiteDBPragmas.I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS();
                return services => services.AddLiteDbDatabase(options => options.ConnectionString = file);
            case "sqlite":
                var sqlite = new SqliteConnectionStringBuilder { DataSource = file, Pooling = false };
                configure = options => options.UseSqlite(sqlite.ConnectionString);
                break;
            case "sqlserver":
                var sql = new SqlConnectionStringBuilder((await this.GetServersAsync()).SqlConnectionString) { InitialCatalog = name };
                configure = options => options.UseSqlServer(sql.ConnectionString);
                break;
            case "postgres":
                var pg = new NpgsqlConnectionStringBuilder((await this.GetServersAsync()).PostgresConnectionString) { Database = name };
                configure = options => options.UseNpgsql(pg.ConnectionString);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(engine));
        }

        var builder = new DbContextOptionsBuilder<ContractContext>();
        configure(builder);
        await using var db = new ContractContext(builder.Options);
        await db.Database.EnsureCreatedAsync();
        return services => services.AddDbContext<ContractContext>(configure);
    }

    /// <summary>Removes the containers and all temporary database files owned by the fixture.</summary>
    /// <example><code>await fixture.DisposeAsync();</code></example>
    public async Task DisposeAsync()
    {
        try
        {
            if (this.servers != null)
            {
                await this.servers.DisposeAsync();
            }
        }
        finally
        {
            this.directory.Delete(true);
        }
    }

    private async Task<JobsTestEnvironmentFixture> GetServersAsync()
    {
        if (this.servers == null)
        {
            this.servers = new JobsTestEnvironmentFixture();
            await this.servers.InitializeAsync();
        }

        return this.servers;
    }

    /// <summary>Maps the managed Secrets tables using the provider's native comparison rules.</summary>
    /// <example><code>await using var db = new ContractContext(options);</code></example>
    public sealed class ContractContext(DbContextOptions<ContractContext> options) : DbContext(options), ISecretsContext
    {
        /// <inheritdoc />
        /// <example><code>var rows = db.SecretNames;</code></example>
        public DbSet<SecretNameEntity> SecretNames => this.Set<SecretNameEntity>();

        /// <inheritdoc />
        /// <example><code>var rows = db.SecretVersions;</code></example>
        public DbSet<SecretVersionEntity> SecretVersions => this.Set<SecretVersionEntity>();

        /// <inheritdoc />
        /// <example><code>var rows = db.SecretEncryptionKeys;</code></example>
        public DbSet<SecretEncryptionKeyEntity> SecretEncryptionKeys => this.Set<SecretEncryptionKeyEntity>();
    }
}
