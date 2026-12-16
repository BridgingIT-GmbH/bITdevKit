// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.Secrets;

using System.Collections.Concurrent;
using System.Data.Common;
using BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>Exercises the relational Secrets contract on a fresh SQLite file for each test.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~SqliteSecretsTests</code></example>
public sealed class SqliteSecretsTests : RelationalSecretsTests
{
    private readonly string file = Path.Combine(Path.GetTempPath(), $"secrets-{Guid.NewGuid():N}.db");

    /// <inheritdoc />
    /// <example><code>this.ConfigureDatabase(options);</code></example>
    protected override void ConfigureDatabase(DbContextOptionsBuilder options) => options.UseSqlite($"Data Source={this.file};Pooling=False");
}

/// <summary>Exercises the same contract with SQL Server and a retrying execution strategy.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~SqlServerSecretsTests</code></example>
[Collection(nameof(JobsTestEnvironmentCollection))]
public sealed class SqlServerSecretsTests(JobsTestEnvironmentFixture fixture) : RelationalSecretsTests
{
    private readonly string database = $"secrets_{Guid.NewGuid():N}";

    /// <inheritdoc />
    /// <example><code>this.ConfigureDatabase(options);</code></example>
    protected override void ConfigureDatabase(DbContextOptionsBuilder options)
    {
        var connection = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(fixture.SqlConnectionString) { InitialCatalog = this.database };
        options.UseSqlServer(connection.ConnectionString, sql => sql.EnableRetryOnFailure());
    }
}

/// <summary>Exercises the same contract with an isolated PostgreSQL catalog.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~PostgresSecretsTests</code></example>
[Collection(nameof(JobsTestEnvironmentCollection))]
public sealed class PostgresSecretsTests(JobsTestEnvironmentFixture fixture) : RelationalSecretsTests
{
    private readonly string database = $"secrets_{Guid.NewGuid():N}";

    /// <inheritdoc />
    /// <example><code>this.ConfigureDatabase(options);</code></example>
    protected override void ConfigureDatabase(DbContextOptionsBuilder options)
    {
        var connection = new Npgsql.NpgsqlConnectionStringBuilder(fixture.PostgresConnectionString) { Database = this.database };
        options.UseNpgsql(connection.ConnectionString);
    }
}

/// <summary>Creates independent application hosts sharing one test database. Migration traffic bypasses the counters.</summary>
/// <example><code>await using var sut = await this.StartAsync();</code></example>
[Trait("IntegrationPhase", "06")]
public abstract partial class RelationalSecretsTests : IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    /// <summary>Creates the application schema outside the measured Secrets scopes.</summary>
    /// <example><code>await fixture.InitializeAsync();</code></example>
    public async Task InitializeAsync()
    {
        await using var db = this.OpenDatabase();
        await db.Database.EnsureCreatedAsync();
    }

    /// <summary>Removes the test's private database after the hosts stop.</summary>
    /// <example><code>await fixture.DisposeAsync();</code></example>
    public async Task DisposeAsync()
    {
        await using var db = this.OpenDatabase();
        await db.Database.EnsureDeletedAsync();
    }

    /// <summary>Sets the connection to the per-test database.</summary>
    /// <example><code>this.ConfigureDatabase(options);</code></example>
    protected abstract void ConfigureDatabase(DbContextOptionsBuilder options);

    private SecretsContext OpenDatabase()
    {
        var options = new DbContextOptionsBuilder<SecretsContext>();
        this.ConfigureDatabase(options);
        return new SecretsContext(options.Options);
    }

    private async Task<TestHost> StartAsync(Action<EntityFrameworkSecretsBuilder> configure = null,
        bool writes = true, IDatabaseReadyService readiness = null, bool wait = true,
        Action<ConfigurationManager> bootstrap = null, IInterceptor interceptor = null,
        TimeProvider clock = null, Action<HostApplicationBuilder> customize = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Logging.ClearProviders();
        bootstrap?.Invoke(builder.Configuration);
        var counters = new Counters();
        builder.Services.AddDbContext<SecretsContext>(options =>
        {
            Interlocked.Increment(ref counters.Contexts);
            this.ConfigureDatabase(options);
            options.AddInterceptors(counters, new ConnectionCounter(counters));
            if (interceptor is not null)
            {
                options.AddInterceptors(interceptor);
            }
        });
        builder.Services.AddSecrets(s => s.WithEntityFramework<SecretsContext>(builder.Configuration, configure)
            .AllowSecretOperations(writes));
        if (readiness is not null)
        {
            builder.Services.AddSingleton(readiness);
        }

        if (clock is not null)
        {
            builder.Services.AddSingleton(clock);
        }

        customize?.Invoke(builder);
        var host = builder.Build();
        var sut = new TestHost(host, builder.Configuration, counters);
        host.Services.GetRequiredService<SecretChanges>().Ready += () => sut.Ready.TrySetResult();
        try
        {
            await host.StartAsync().WaitAsync(Timeout);
            if (wait)
            {
                await sut.Ready.Task.WaitAsync(Timeout);
                // Isolate the assertions about query counts from the worker's automatic startup sweep.
                var worker = host.Services.GetRequiredService<SecretsRetentionWorker>();
                using var timeout = new CancellationTokenSource(Timeout);
                while (worker.GetStatus().LastWorkFinishedAt is null)
                {
                    await Task.Delay(10, timeout.Token);
                }
            }

            return sut;
        }
        catch
        {
            await sut.DisposeAsync();
            throw;
        }
    }

    private sealed class SecretsContext(DbContextOptions<SecretsContext> options) : DbContext(options), ISecretsContext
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

    private sealed class TestHost(IHost host, ConfigurationManager configuration, Counters counters) : IAsyncDisposable
    {
        public readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ConfigurationManager Configuration = configuration;
        public readonly Counters Traffic = counters;
        public readonly ISecretProvider Provider = host.Services.GetRequiredService<ISecretProvider>();
        public readonly ISecretService Service = host.Services.GetRequiredService<ISecretService>();
        public readonly EntityFrameworkSecretsProvider<SecretsContext> Repository = host.Services.GetRequiredService<EntityFrameworkSecretsProvider<SecretsContext>>();
        public readonly IServiceProvider Services = host.Services;

        public async ValueTask DisposeAsync()
        {
            await host.StopAsync().WaitAsync(Timeout);
            host.Dispose();
        }
    }

    private sealed class Counters : DbCommandInterceptor
    {
        public readonly ConcurrentQueue<string> Reads = new();
        public int Contexts;
        public int Connections;
        public int Commands;

        public override InterceptionResult<DbCommand> CommandCreating(CommandCorrelatedEventData eventData, InterceptionResult<DbCommand> result)
        {
            Interlocked.Increment(ref this.Commands);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            this.Reads.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public (int Contexts, int Connections, int Commands) Snapshot() => (this.Contexts, this.Connections, this.Commands);
    }

    private sealed class ConnectionCounter(Counters counters) : DbConnectionInterceptor
    {
        public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
        {
            Interlocked.Increment(ref counters.Connections);
            return result;
        }

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref counters.Connections);
            return ValueTask.FromResult(result);
        }
    }
}
