// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.Database.Metrics;

using BridgingIT.DevKit.Infrastructure.EntityFramework;
using BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.Jobs;
using BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.MetricsStorage;
using BridgingIT.DevKit.Infrastructure.LiteDb;
using BridgingIT.DevKit.Tests.Metrics;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

/// <summary>Exercises the native SQLite reader with the three stores that can run without a server.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~DatabaseMetricsOwnershipTests</code></example>
public sealed class DatabaseMetricsOwnershipTests : DatabaseMetricsOwnershipFixture
{
    /// <summary>Captures a file, requests an early sample and verifies history, clear and expiry at the store boundary.</summary>
    /// <param name="store">The local provider to configure.</param>
    /// <param name="sameFile">Whether EF stores observations in the monitored SQLite file.</param>
    /// <example><code>await tests.CollectAsync_LocalStore_RetainsExactHistory("sqlite", true);</code></example>
    [Theory]
    [InlineData("sqlite", true)]
    [InlineData("sqlite", false)]
    [InlineData("litedb", false)]
    [InlineData("memory", false)]
    public async Task CollectAsync_LocalStore_RetainsExactHistory(string store, bool sameFile)
    {
        // Arrange
        var directory = Directory.CreateTempSubdirectory("bdk-database-ownership-");
        try
        {
            var target = new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory.FullName, "target.db"), Pooling = false }.ConnectionString;
            var storage = sameFile ? target : new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory.FullName, "metrics.db"), Pooling = false }.ConnectionString;
            if (!sameFile)
            {
                await using var connection = new SqliteConnection(target);
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE Inventory (Id INTEGER PRIMARY KEY)";
                await command.ExecuteNonQueryAsync();
            }

            void ConfigureStore(IServiceCollection services)
            {
                if (store == "sqlite")
                {
                    services.AddDbContext<MetricsDbContext>(options => options.UseSqlite(storage));
                    services.AddMetricsStorage().WithEntityFrameworkProvider<MetricsDbContext>();
                }
                else if (store == "litedb")
                {
                    global::LiteDB.LiteDBPragmas.I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS();
                    services.AddLiteDbDatabase(options => options.ConnectionString = Path.Combine(directory.FullName, "metrics.litedb"));
                    services.AddMetricsStorage().WithLiteDbProvider();
                }
                else services.AddMetricsStorage().WithInMemoryProvider();
            }

            // Act and assert
            var clock = CreateClock();
            string resource;
            MetricsStorageReadResult published;
            await using (var sut = Host("primary", clock, ConfigureStore, "sqlite", target))
            {
                if (store == "sqlite")
                {
                    await using var scope = sut.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<MetricsDbContext>().Database.EnsureCreatedAsync();
                }

                resource = sut.GetRequiredService<DatabaseMetricsCollectionCoordinator>().GetResources().Single();
                var leases = sut.GetRequiredService<MetricsResourceCoordinator>();
                await leases.RenewAsync();
                await CollectAndFlushAsync(sut, resource);
                var first = await ReadAsync(sut, resource);
                first.History.ShouldHaveSingleItem();
                Snapshot(first).Values.ShouldContain(point => point.Name == "page_allocated_bytes" && point.Bytes > 0);

                var receipt = await leases.RequestCollectionAsync("database", [resource], first.Generation);
                receipt.Value.AcceptedResources.ShouldBe(1);
                clock.Advance(TimeSpan.FromSeconds(10));
                await leases.RenewAsync();
                await CollectAndFlushAsync(sut, resource);
                published = await ReadAsync(sut, resource);
                published.History.Count.ShouldBe(2);
                await leases.ReleaseAsync();
                if (store == "memory")
                {
                    await VerifyClearAndExpiryAsync(sut, clock, resource, published);
                    return;
                }
            }

            await using var restarted = Host("restarted", clock, ConfigureStore, "sqlite", target);
            await VerifyClearAndExpiryAsync(restarted, clock, resource, published);
        }
        finally
        {
            directory.Delete(true);
        }
    }
}

/// <summary>Tests ownership across independent service providers sharing a disposable server database.</summary>
/// <param name="fixture">The suite's isolated SQL Server and PostgreSQL containers.</param>
/// <example><code>dotnet test --filter FullyQualifiedName~DatabaseMetricsSharedOwnershipTests</code></example>
[Collection(nameof(JobsTestEnvironmentCollection))]
public sealed class DatabaseMetricsSharedOwnershipTests(JobsTestEnvironmentFixture fixture) : DatabaseMetricsOwnershipFixture
{
    /// <summary>Routes remote work to one reader, transfers ownership and rejects a former owner's pending batch.</summary>
    /// <param name="engine">The native reader and EF provider under test.</param>
    /// <param name="sameDatabase">Whether the monitored database also stores the metrics records.</param>
    /// <example><code>await tests.CollectAsync_SharedStore_FencesDelayedPublication("postgres", false);</code></example>
    [Theory]
    [InlineData("sqlserver", true)]
    [InlineData("sqlserver", false)]
    [InlineData("postgres", true)]
    [InlineData("postgres", false)]
    public async Task CollectAsync_SharedStore_FencesDelayedPublication(string engine, bool sameDatabase)
    {
        // Arrange
        string Connection()
        {
            var name = "metrics_" + Guid.NewGuid().ToString("N");
            return engine == "postgres"
                ? new NpgsqlConnectionStringBuilder(fixture.PostgresConnectionString) { Database = name }.ConnectionString
                : new SqlConnectionStringBuilder(fixture.SqlConnectionString) { InitialCatalog = name }.ConnectionString;
        }

        void Configure(DbContextOptionsBuilder options, string connection)
        {
            if (engine == "postgres") options.UseNpgsql(connection);
            else options.UseSqlServer(connection);
        }

        var storage = Connection();
        var target = sameDatabase ? storage : Connection();
        void ConfigureStore(IServiceCollection services)
        {
            services.AddDbContext<MetricsDbContext>(options => Configure(options, storage));
            services.AddMetricsStorage().WithEntityFrameworkProvider<MetricsDbContext>();
        }

        var catalogs = new List<MetricsDbContext>();
        try
        {
            foreach (var connection in new[] { storage, target }.Distinct())
            {
                var options = new DbContextOptionsBuilder<MetricsDbContext>();
                Configure(options, connection);
                var db = new MetricsDbContext(options.Options);
                catalogs.Add(db);
                await db.Database.EnsureCreatedAsync();
            }

            var clock = CreateClock();
            string resource;
            MetricsStorageReadResult takeover;
            await using (var first = Host("primary", clock, ConfigureStore, engine, target, withInstance: true))
            await using (var second = Host("secondary", clock, ConfigureStore, engine, target))
            {
                var owner = first.GetRequiredService<MetricsResourceCoordinator>();
                var successor = second.GetRequiredService<MetricsResourceCoordinator>();
                var firstWorker = first.GetRequiredService<DatabaseMetricsCollectionCoordinator>();
                var secondWorker = second.GetRequiredService<DatabaseMetricsCollectionCoordinator>();
                resource = secondWorker.GetResources().Single();
                firstWorker.GetResources().Count().ShouldBe(2);
                await owner.RenewAsync();
                await successor.RenewAsync();
                var original = owner.GetAuthority(resource);
                original.ShouldNotBeNull();
                successor.GetAuthority(resource).ShouldBeNull();

                // Act and assert one real connection across both eligible hosts.
                var opens = 0;
                DatabaseMetricsReadScope.Observe((kind, _) => { if (kind == "open") Interlocked.Increment(ref opens); });
                try
                {
                    await Task.WhenAll(CollectAndFlushAsync(first, resource), CollectAndFlushAsync(second, resource));
                }
                finally
                {
                    DatabaseMetricsReadScope.Observe(null);
                }

                opens.ShouldBe(1);
                var baseline = await ReadAsync(second, resource);
                AssertBaseline(baseline);
                baseline.History.Single().CollectedByNodeId.ShouldBe("primary");

                var queued = await successor.RequestCollectionAsync("database", [resource], baseline.Generation);
                queued.Value.AcceptedResources.ShouldBe(1);
                clock.Advance(TimeSpan.FromSeconds(10));
                await owner.RenewAsync();
                var previous = await ReadHealthAsync(second, new("secondary"), resource);
                previous.RunId.ShouldBe(first.GetRequiredService<MetricsStorageCoordinator>().Node.RunId);
                previous.Report.Groups.Single(group => group.Key.Group == "sizes").State.ShouldBe(MetricsHealthState.Healthy);
                previous.Report.Groups.Single(group => group.Key.Group == "rates").State.ShouldBe(MetricsHealthState.WarmingUp);
                await CollectAndFlushAsync(first, resource);
                var manual = await ReadAsync(second, resource);
                manual.History.Count.ShouldBe(2);
                manual.Checkpoints.Single().CollectionRequestId.ShouldBe(queued.Value.RequestId);
                Snapshot(manual).Sizes.ShouldBeTrue();

                // Hold a real captured batch while the provider lease expires and the other host takes over.
                clock.Advance(TimeSpan.FromSeconds(15));
                await firstWorker.CollectAsync(resource);
                var delayed = first.GetRequiredService<MetricsStorageCoordinator>();
                await delayed.CaptureAsync();
                delayed.GetStatus().Pending.ShouldBeGreaterThan(0);
                var store = second.GetRequiredService<IMetricsStorageProvider>();
                var lease = (await store.ReadStateAsync(MetricsStorageIdentity.ResourceStateId(resource))).Value;
                lease.CompletedRequestId.ShouldBe(queued.Value.RequestId);
                var expired = lease with { LeaseExpiresAt = (await store.GetUtcNowAsync()).Value, ConcurrencyVersion = Guid.NewGuid() };
                (await store.CompareExchangeStateAsync(expired, lease.ConcurrencyVersion)).Value.ShouldBeTrue();
                await successor.RenewAsync();
                successor.GetAuthority(resource).Fence.ShouldBeGreaterThan(original.Fence);
                await CollectAndFlushAsync(second, resource);
                await delayed.FlushAsync();
                delayed.GetStatus().Rejected.ShouldBeGreaterThan(0);
                takeover = await ReadAsync(second, resource);
                takeover.History.Count.ShouldBe(3);
                takeover.History.Where(record => record.CollectedByNodeId == "primary").ShouldBe(manual.History);
                takeover.Checkpoints.Single().CollectedByNodeId.ShouldBe("secondary");
                Snapshot(takeover).Descriptor.CollectionInterval.ShouldBe(TimeSpan.FromSeconds(30));
                AssertBaseline(takeover);

                // The old owner is paused locally. Two simultaneous runs on the successor node share one collector.
                await using var sibling = Host("secondary", clock, ConfigureStore, engine, target);
                var duplicate = sibling.GetRequiredService<MetricsStorageCoordinator>();
                (await duplicate.GetSessionAsync()).IsSuccess.ShouldBeTrue();
                first.GetRequiredService<IMetricsControl>().Disable(MetricsActivity.Collection);
                clock.Advance(TimeSpan.FromSeconds(20));
                await successor.RenewAsync();
                (await delayed.GetSessionAsync()).IsSuccess.ShouldBeTrue();
                (await duplicate.GetSessionAsync()).IsSuccess.ShouldBeTrue();
                var active = second.GetRequiredService<MetricsStorageCoordinator>().Node;
                var choices = new MetricsViewSelection[]
                {
                    new("primary"), new("secondary"), new("primary", delayed.Node.RunId),
                    new("secondary", active.RunId), new("secondary", duplicate.Node.RunId), new(AllNodes: true)
                };
                foreach (var selection in choices)
                {
                    var current = await ReadHealthAsync(first, selection, resource);
                    current.NodeId.ShouldBe("secondary");
                    current.RunId.ShouldBe(active.RunId);
                    current.Fence.ShouldBeGreaterThan(previous.Fence);
                    current.Report.Groups.Single(group => group.Key.Group == "sizes").State.ShouldBe(MetricsHealthState.Healthy);
                    current.Report.Groups.Single(group => group.Key.Group == "rates").Interval.ShouldBe(TimeSpan.FromSeconds(30));
                }

                var oldWriter = (await store.ReadStateAsync(MetricsStorageIdentity.RunStateId(duplicate.Node.RunId))).Value;
                var inactive = oldWriter with { LeaseExpiresAt = (await store.GetUtcNowAsync()).Value, ConcurrencyVersion = Guid.NewGuid() };
                (await store.CompareExchangeStateAsync(inactive, oldWriter.ConcurrencyVersion)).Value.ShouldBeTrue();
                first.GetRequiredService<IMetricsStorageQueryService>().Invalidate();
                var retained = (await first.GetRequiredService<IMetricsHealthQueryService>().ReadAsync(new("secondary"))).Value.Owners;
                retained.Count(entry => entry.ResourceId == resource).ShouldBe(1);
                retained.Single(entry => entry.ResourceId == null && entry.RunId == active.RunId).Active.ShouldBeTrue();
                var historical = retained.Single(entry => entry.ResourceId == null && entry.RunId == duplicate.Node.RunId);
                historical.Active.ShouldBeFalse();
                historical.Report.ShouldNotBeNull();
                await owner.ReleaseAsync();
                await successor.ReleaseAsync();
            }

            await using var restarted = Host("restarted", clock, ConfigureStore, engine, target);
            await VerifyClearAndExpiryAsync(restarted, clock, resource, takeover);
        }
        finally
        {
            foreach (var db in catalogs)
            {
                await db.Database.EnsureDeletedAsync();
                await db.DisposeAsync();
            }
        }
    }

    private static async Task<MetricsHealthEntry> ReadHealthAsync(IServiceProvider host, MetricsViewSelection selection, string resource)
    {
        var result = await host.GetRequiredService<IMetricsHealthQueryService>().ReadAsync(selection);
        result.IsSuccess.ShouldBeTrue();
        result.Value.Complete.ShouldBeTrue();
        var owner = result.Value.Owners.Single(item => item.ResourceId == resource);
        owner.Active.ShouldBeTrue();
        owner.Report.ShouldNotBeNull();
        owner.Report.RunId.ShouldBe(owner.RunId);
        owner.Report.Fence.ShouldBe(owner.Fence);
        owner.Report.Groups.Count.ShouldBe(2);
        return owner;
    }

    private static void AssertBaseline(MetricsStorageReadResult result)
    {
        var values = Snapshot(result).Values;
        var observed = string.Join(", ", values.Select(value => $"{value.Name}={value.State}/{value.Reason}"));
        values.ShouldContain(point => point.State == "baseline", observed);
    }
}

/// <summary>Builds independent worker hosts with controlled elapsed time and a selected metrics provider.</summary>
/// <example><code>var clock = CreateClock();</code></example>
public abstract class DatabaseMetricsOwnershipFixture
{
    /// <summary>Aligns observation timestamps with the real storage clock before advancing the local scheduler.</summary>
    /// <example><code>var clock = CreateClock();</code></example>
    protected static MetricsTestTimeProvider CreateClock()
    {
        var clock = new MetricsTestTimeProvider();
        clock.Advance(DateTimeOffset.UtcNow - clock.GetUtcNow());
        return clock;
    }

    /// <summary>Builds a collector host with its own run and an independently selected monitoring connection.</summary>
    /// <example><code>await using var host = Host("primary", clock, configureStore, "sqlite", target);</code></example>
    protected static ServiceProvider Host(string node, TimeProvider clock, Action<IServiceCollection> configureStore, string engine, string target, bool withInstance = false)
    {
        var services = new ServiceCollection();
        var identity = Substitute.For<INodeIdentityProvider>();
        identity.GetCurrent().Returns(new NodeIdentityProvider().GetCurrent() with { NodeId = node, RunId = Guid.NewGuid() });
        services.AddSingleton(identity);
        services.AddSingleton(clock);
        configureStore(services);
        void ConfigureDatabase(DatabaseMetricsOptionsBuilder options) => options.CollectionInterval(TimeSpan.FromSeconds(withInstance ? 15 : 30));

        switch (engine)
        {
            case "sqlserver":
                var sql = services.AddSqlServerDbContext<MonitoredContext>(target).WithDatabaseMetrics(ConfigureDatabase);
                if (withInstance) sql.WithInstanceMetrics();
                break;
            case "postgres":
                var postgres = services.AddPostgresDbContext<MonitoredContext>(target).WithDatabaseMetrics(ConfigureDatabase);
                if (withInstance) postgres.WithInstanceMetrics();
                break;
            case "sqlite":
                services.AddSqliteDbContext<MonitoredContext>(target).WithDatabaseMetrics();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(engine));
        }

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>Collects one due attempt, captures its observations and persists the admitted batch.</summary>
    /// <example><code>await CollectAndFlushAsync(host, resource);</code></example>
    protected static async Task CollectAndFlushAsync(IServiceProvider host, string resource)
    {
        await host.GetRequiredService<DatabaseMetricsCollectionCoordinator>().CollectAsync(resource);
        var storage = host.GetRequiredService<MetricsStorageCoordinator>();
        await storage.CaptureAsync();
        await storage.FlushAsync();
    }

    /// <summary>Reads the exact shared stream from durable records after discarding any previous view.</summary>
    /// <example><code>var current = await ReadAsync(host, resource);</code></example>
    protected static async Task<MetricsStorageReadResult> ReadAsync(IServiceProvider host, string resource)
    {
        var queries = host.GetRequiredService<IMetricsStorageQueryService>();
        queries.Invalidate();
        var result = await queries.ReadAsync(new(new(AllNodes: true), [DatabaseMetricCatalog.SourceKey],
            [DatabaseMetricCatalog.SourceKey], ResourceIds: [resource]));
        result.IsSuccess.ShouldBeTrue();
        result.Value.Complete.ShouldBeTrue();
        result.Value.HistoryComplete.ShouldBeTrue();
        return result.Value;
    }

    /// <summary>Checks that the checkpoint matches its typed database identity and catalog.</summary>
    /// <example><code>var sample = Snapshot(current);</code></example>
    protected static DatabaseMetricsSnapshot Snapshot(MetricsStorageReadResult current)
    {
        DatabaseMetricsSnapshot.TryRead(current.Checkpoints.Single(), out var snapshot).ShouldBeTrue();
        return snapshot;
    }

    /// <summary>Checks inactive history, clear generation, resumed capture and removal at the observation expiry boundary.</summary>
    /// <example><code>await VerifyClearAndExpiryAsync(host, clock, resource, published);</code></example>
    protected static async Task VerifyClearAndExpiryAsync(IServiceProvider host, MetricsTestTimeProvider clock, string resource, MetricsStorageReadResult published)
    {
        var sut = host.GetRequiredService<IMetricsStorageQueryService>();
        var retained = await ReadAsync(host, resource);
        retained.Generation.ShouldBe(published.Generation);
        retained.History.ShouldBe(published.History);
        retained.Checkpoints.ShouldBe(published.Checkpoints);
        var page = (await sut.ReadResourcesAsync(DatabaseMetricCatalog.SourceKey, DatabaseMetricCatalog.Feature)).Value;
        page.Resources.Single().Active.ShouldBe(false);
        var leases = host.GetRequiredService<MetricsResourceCoordinator>();
        (await leases.RequestCollectionAsync("database", [resource], page.Generation)).IsFailure.ShouldBeTrue();

        var storage = host.GetRequiredService<MetricsStorageCoordinator>();
        (await storage.ClearAsync(Guid.NewGuid())).IsSuccess.ShouldBeTrue();
        var cleared = await ReadAsync(host, resource);
        cleared.Generation.ShouldBe(retained.Generation + 1);
        cleared.History.ShouldBeEmpty();
        cleared.Checkpoints.ShouldBeEmpty();

        host.GetRequiredService<DatabaseMetricsCollectionCoordinator>().GetResources().ShouldContain(resource);
        clock.Advance(TimeSpan.FromSeconds(11));
        await leases.RenewAsync();
        await CollectAndFlushAsync(host, resource);
        await leases.ReleaseAsync();
        var resumed = await ReadAsync(host, resource);
        var expiry = resumed.Checkpoints.Single().ExpiresAt;
        var store = host.GetRequiredService<IMetricsStorageProvider>();
        (await store.SweepAsync(new(resumed.Generation, expiry - 1, 100, true))).IsSuccess.ShouldBeTrue();
        (await store.SweepAsync(new(resumed.Generation, expiry - 1, 100, false))).Value.Deleted.ShouldBe(0);
        (await store.SweepAsync(new(resumed.Generation, expiry, 100, false))).Value.Deleted.ShouldBe(2);
        (await ReadAsync(host, resource)).History.ShouldBeEmpty();
        (await sut.ReadResourcesAsync(DatabaseMetricCatalog.SourceKey, DatabaseMetricCatalog.Feature)).Value.Resources.ShouldBeEmpty();
    }

    private sealed class MonitoredContext(DbContextOptions<MonitoredContext> options) : DbContext(options);
}
