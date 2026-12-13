// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Benchmarks.ActiveEntity;

using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Infrastructure.EntityFramework;
using BridgingIT.DevKit.Infrastructure.LiteDb;
using DotNet.Testcontainers.Containers;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;

/// <summary>Creates independently seeded and disposable databases for matched ActiveEntity workloads.</summary>
/// <example><code>await using var store = await ActiveEntityBenchmarkStore.CreateAsync("SQLite", 10_000);</code></example>
public sealed class ActiveEntityBenchmarkStore : IAsyncDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("bdk-activeentity-bench-");
    private IContainer container;
    private DbContextOptions<MaintenanceDbContext> contextOptions;
    private ServiceProvider liteDb;

    private ActiveEntityBenchmarkStore() { }

    /// <summary>Gets the collection used by the adapter and the matching owner-session baseline.</summary>
    /// <example><code>var collection = database.GetCollection&lt;MaintenanceTicket&gt;(ActiveEntityBenchmarkStore.TicketCollection);</code></example>
    public const string TicketCollection = "tickets";

    /// <summary>Gets the fixed cutoff used for age and status selections.</summary>
    /// <example><code>var open = query.Open().OpenedBefore(ActiveEntityBenchmarkStore.Cutoff);</code></example>
    public static DateTime Cutoff { get; } = DateTime.UnixEpoch.AddDays(10_000);

    /// <summary>Gets the persistent backend names or the engine selected for a focused run.</summary>
    /// <example><code>var engines = ActiveEntityBenchmarkStore.Engines;</code></example>
    public static IEnumerable<string> Engines => Environment.GetEnvironmentVariable("BDK_ACTIVEENTITY_ENGINE") is { Length: > 0 } engine
        ? [engine] : ["SQLite", "SQL Server", "PostgreSQL", "LiteDB"];

    /// <summary>Gets whether the runner should select one case per workload family.</summary>
    /// <example><code>var cases = ActiveEntityBenchmarkStore.Smoke ? smokeCases : allCases;</code></example>
    public static bool Smoke => Environment.GetEnvironmentVariable("BDK_ACTIVEENTITY_SMOKE") == "1";

    /// <summary>Creates a backend and seeds evenly distributed, deterministic ticket data.</summary>
    /// <example><code>await using var store = await ActiveEntityBenchmarkStore.CreateAsync("PostgreSQL", 10_000);</code></example>
    public static async Task<ActiveEntityBenchmarkStore> CreateAsync(string engine, int rows, Func<int, MaintenanceTicket> createRow = null,
        Action<ActiveEntityConfigurationBuilder> configureLiteDb = null)
    {
        var store = new ActiveEntityBenchmarkStore();
        try
        {
            if (engine == "LiteDB")
            {
                await store.InitializeLiteDbAsync(rows, createRow ?? Row, configureLiteDb);
            }
            else
            {
                await store.InitializeRelationalAsync(engine, rows, createRow ?? Row);
            }

            return store;
        }
        catch
        {
            await store.DisposeAsync();
            throw;
        }
    }

    /// <summary>Creates a scope shared by the compared persistence paths.</summary>
    /// <example><code>await using var lease = store.Open();</code></example>
    public ActiveEntityBenchmarkLease Open() => this.liteDb is null
        ? new ActiveEntityBenchmarkLease(new MaintenanceDbContext(this.contextOptions), null)
        : new ActiveEntityBenchmarkLease(null, this.liteDb.CreateAsyncScope());

    /// <summary>Registers the relational walkthrough's scoped context and entity providers.</summary>
    /// <param name="configure">The walkthrough's ActiveEntity registrations.</param>
    /// <example><code>await using var services = store.CreateApplicationServices(configure);</code></example>
    public ServiceProvider CreateApplicationServices(Action<ActiveEntityConfigurationBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => new MaintenanceDbContext(this.contextOptions));
        services.AddActiveEntity(configure);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>Builds a stable typed benchmark key.</summary>
    /// <example><code>var key = ActiveEntityBenchmarkStore.Key(10);</code></example>
    public static MaintenanceTicketId Key(int index) =>
        MaintenanceTicketId.Create(new Guid(index + 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0));

    /// <summary>Builds a seed row with one of four evenly distributed states.</summary>
    /// <example><code>var ticket = ActiveEntityBenchmarkStore.Row(42);</code></example>
    public static MaintenanceTicket Row(int index) => new()
    {
        Id = Key(index),
        Status = index % 4,
        OpenedAt = Cutoff.AddDays(-1).AddSeconds(index % 86_400),
        Subject = "Inspect maintenance equipment",
        ConcurrencyVersion = Key(index).Value
    };

    /// <summary>Builds a seed row with a subject that identifies its position in a projected page.</summary>
    /// <example><code>var ticket = ActiveEntityBenchmarkStore.RowWithDistinctSubject(42);</code></example>
    public static MaintenanceTicket RowWithDistinctSubject(int index)
    {
        var ticket = Row(index);
        ticket.Subject = $"Inspect maintenance unit {index:D4}";
        return ticket;
    }

    private async Task InitializeRelationalAsync(string engine, int rows, Func<int, MaintenanceTicket> createRow)
    {
        var options = new DbContextOptionsBuilder<MaintenanceDbContext>();
        switch (engine)
        {
            case "SQLite":
                options.UseSqlite($"Data Source={Path.Combine(this.directory.FullName, "tickets.db")};Pooling=False");
                break;
            case "SQL Server":
                var sql = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
                this.container = sql;
                await sql.StartAsync();
                options.UseSqlServer(new SqlConnectionStringBuilder(sql.GetConnectionString())
                {
                    InitialCatalog = "activeentity_benchmarks",
                    Pooling = true
                }.ConnectionString);
                break;
            case "PostgreSQL":
                var postgres = new PostgreSqlBuilder("postgres:16-alpine").WithDatabase("activeentity_benchmarks").Build();
                this.container = postgres;
                await postgres.StartAsync();
                options.UseNpgsql(postgres.GetConnectionString());
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(engine), engine, "Unknown benchmark database.");
        }

        this.contextOptions = options.Options;
        await using var database = new MaintenanceDbContext(this.contextOptions);
        await database.Database.EnsureCreatedAsync();
        await database.Database.OpenConnectionAsync();
        Console.WriteLine($"Engine {engine}: {database.Database.GetDbConnection().ServerVersion}");
        foreach (var batch in Enumerable.Range(0, rows).Select(createRow).Chunk(1000))
        {
            database.AddRange(batch);
            await database.SaveChangesAsync();
            database.ChangeTracker.Clear();
        }
    }

    private async Task InitializeLiteDbAsync(int rows, Func<int, MaintenanceTicket> createRow, Action<ActiveEntityConfigurationBuilder> configure)
    {
        global::LiteDB.LiteDBPragmas.I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLiteDbDatabase(options => options.ConnectionString = Path.Combine(this.directory.FullName, "tickets.db"));
        services.AddActiveEntity(c =>
        {
            c.For<MaintenanceTicket, MaintenanceTicketId>().UseLiteDbProvider(o =>
            {
                o.CollectionName = TicketCollection;
                o.MaxMaterializedRows = 10_000;
            });
            configure?.Invoke(c);
        });
        this.liteDb = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        Console.WriteLine($"Engine LiteDB: {typeof(global::LiteDB.LiteDatabase).Assembly.GetName().Version}");
        await using var lease = this.Open();
        await lease.NativeLiteDbAsync(database =>
        {
            var collection = database.GetCollection<MaintenanceTicket>(TicketCollection);
            if (rows > 0)
            {
                collection.InsertBulk(Enumerable.Range(0, rows).Select(createRow), 1000);
            }

            collection.EnsureIndex(ticket => ticket.Status);
            return true;
        }, write: true);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        try
        {
            if (this.liteDb is not null)
            {
                await this.liteDb.DisposeAsync();
            }

            if (this.container is not null)
            {
                await this.container.DisposeAsync();
            }
        }
        finally
        {
            this.directory.Delete(recursive: true);
        }
    }
}

/// <summary>Owns a relational DbContext or LiteDB session for one benchmark scope.</summary>
/// <example><code>await using var lease = store.Open();</code></example>
public sealed class ActiveEntityBenchmarkLease(MaintenanceDbContext database, AsyncServiceScope? liteDbScope) : IAsyncDisposable
{
    /// <summary>Gets the relational context when the benchmark uses EF Core.</summary>
    /// <example><code>var tickets = lease.Database.Set&lt;MaintenanceTicket&gt;();</code></example>
    public MaintenanceDbContext Database => database;

    /// <summary>Creates a typed context bound to the same scope as the baseline.</summary>
    /// <example><code>var context = lease.Context&lt;MaintenanceTicket, MaintenanceTicketId&gt;();</code></example>
    public ActiveEntityContext<TEntity, TId> Context<TEntity, TId>(params IActiveEntityBehavior<TEntity>[] behaviors) where TEntity : ActiveEntity<TEntity, TId> =>
        new(database is not null
            ? new EntityFrameworkActiveEntityProvider<TEntity, TId, MaintenanceDbContext>(database)
            : liteDbScope.Value.ServiceProvider.GetRequiredService<IActiveEntityEntityProvider<TEntity, TId>>(), behaviors);

    /// <summary>Invokes a native command on the same scoped owner as the LiteDB adapter.</summary>
    /// <example><code>var count = await lease.NativeLiteDbAsync(db => db.GetCollection("tickets").Count());</code></example>
    public async Task<T> NativeLiteDbAsync<T>(Func<global::LiteDB.LiteDatabase, T> action, bool write = false)
    {
        var session = liteDbScope.Value.ServiceProvider.GetRequiredKeyedService<LiteDbDatabaseSession>("default");
        var result = await session.ExecuteAsync(async () => BridgingIT.DevKit.Common.Result<T>.Success(await session.NativeAsync(action)), write);
        return result.IsSuccess ? result.Value : throw new InvalidOperationException(result.ToString());
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => database is not null ? database.DisposeAsync() : liteDbScope.Value.DisposeAsync();
}
