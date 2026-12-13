// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.MetricsStorage;

using BridgingIT.DevKit.Infrastructure.EntityFramework.Metrics;
using BridgingIT.DevKit.Tests.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Runs the shared metrics contract with real disposable relational catalogs.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~MetricsStorageContractTests</code></example>
public abstract class EntityFrameworkMetricsStorageContractTestsBase : MetricsStorageProviderContractTestsBase, IAsyncDisposable
{
    private ServiceProvider host;
    private bool useNoTracking;

    /// <summary>Persists coordination changes even when the host disables tracking for ordinary queries.</summary>
    /// <example><code>await tests.NoTrackingContext_PersistsFencesAndClear();</code></example>
    [Fact]
    public async Task NoTrackingContext_PersistsFencesAndClear()
    {
        this.useNoTracking = true;
        var clock = new MetricsTestTimeProvider();
        var sut = await this.CreateProviderAsync(new(), clock);
        var state = (await sut.OpenAsync(new(Guid.NewGuid()))).Value;
        var key = MetricsStorageIdentity.RunStateId(state.WriterRunId);
        var current = (await sut.ReadStateAsync(key)).Value;
        var next = current with { ConcurrencyVersion = Guid.NewGuid(), LastSeenAt = current.LastSeenAt + 1 };
        (await sut.CompareExchangeStateAsync(next, current.ConcurrencyVersion)).Value.ShouldBeTrue();
        (await sut.ReadStateAsync(key)).Value.ConcurrencyVersion.ShouldBe(next.ConcurrencyVersion);
        var record = Record(state, clock, MetricsStorageIdentity.Hash("untracked-context"), 1);
        (await sut.WriteBatchAsync(new(state.WriterRunId, state.Generation, [record], state.Token))).Value.Accepted.ShouldBe(1);
        (await sut.ClearAsync(new(state.WriterRunId, state.Generation, Guid.NewGuid(), clock.GetUtcNow().ToUnixTimeMilliseconds(), state.Token))).Value.Generation.ShouldBe(state.Generation + 1);
        (await sut.ReadStateAsync(MetricsStorageIdentity.GlobalStateId)).Value.Generation.ShouldBe(state.Generation + 1);
        (await sut.WriteBatchAsync(new(state.WriterRunId, state.Generation, [record], state.Token))).IsFailure.ShouldBeTrue();
    }

    /// <summary>Independent host scopes can write concurrently while a third host queries their retained contributions.</summary>
    /// <example><code>await tests.IndependentHosts_ConcurrentWriters_ThirdReaderAndClear();</code></example>
    [Fact]
    public async Task IndependentHosts_ConcurrentWriters_ThirdReaderAndClear()
    {
        var clock = new MetricsTestTimeProvider(); var options = new MetricsStorageOptions();
        var first = await this.CreateProviderAsync(options, clock);
        await using var secondHost = this.CreatePeerHost(clock, options);
        await using var readerHost = this.CreatePeerHost(clock, options);
        var second = new EntityFrameworkMetricsStorageProvider<MetricsDbContext>(secondHost.GetRequiredService<IServiceScopeFactory>(), options, clock);
        var reader = new EntityFrameworkMetricsStorageProvider<MetricsDbContext>(readerHost.GetRequiredService<IServiceScopeFactory>(), options, clock);
        var node = new NodeIdentityProvider().GetCurrent() with { NodeId = "shared_worker", RunId = Guid.NewGuid() };

        var other = node with { RunId = Guid.NewGuid() };

        var a = (await first.OpenAsync(new(node.RunId, node, Guid.NewGuid()))).Value;
        var b = (await second.OpenAsync(new(other.RunId, other, Guid.NewGuid()))).Value;
        var source = "test_metrics";
        async Task RecordAsync(IMetricsStorageProvider provider, MetricsStorageState state)
        {
            for (var index = 1; index <= 12; index++)
            {
                var stream = MetricsStorageIdentity.OwnedStream(MetricsStorageIdentity.Hash(source, index.ToString()), new(MetricsOwnershipKind.NodeRun, state.NodeId, state.WriterRunId, ""));
                var record = Record(state, clock, stream, index, MetricsStorageRecordKind.Checkpoint);
                var written = await provider.WriteBatchAsync(new(state.WriterRunId, state.Generation, [record], state.Token));
                written.IsSuccess.ShouldBeTrue(); written.Value.Accepted.ShouldBe(1);
            }
        }

        await Task.WhenAll(RecordAsync(first, a), RecordAsync(second, b));
        var sut = new MetricsStorageQueryService(reader, options, new MetricsControl(new(), options), clock);
        var combined = await sut.ReadAsync(new(new(node.NodeId), [source]));
        combined.IsSuccess.ShouldBeTrue(); combined.Value.Complete.ShouldBeTrue();
        combined.Value.Checkpoints.Count.ShouldBe(24);
        combined.Value.Checkpoints.Select(point => point.RunId).Distinct().Count().ShouldBe(2);
        (await sut.ReadAsync(new(new(node.NodeId, node.RunId), [source]))).Value.Checkpoints.Count.ShouldBe(12);
        var delayed = Record(b, clock, MetricsStorageIdentity.Hash("late"), 13, MetricsStorageRecordKind.Checkpoint);
        (await first.ClearAsync(new(a.WriterRunId, a.Generation, Guid.NewGuid(), clock.GetUtcNow().ToUnixTimeMilliseconds(), a.Token))).IsSuccess.ShouldBeTrue();
        (await second.WriteBatchAsync(new(b.WriterRunId, b.Generation, [delayed], b.Token))).IsFailure.ShouldBeTrue();
        sut.Invalidate(); (await sut.ReadAsync(new(new(node.NodeId), [source]))).Value.Checkpoints.ShouldBeEmpty();
    }

    private ServiceProvider CreatePeerHost(TimeProvider clock, MetricsStorageOptions options)
    {
        var services = new ServiceCollection(); services.AddSingleton(options); services.AddSingleton(clock);
        services.AddDbContext<MetricsDbContext>(this.ConfigureContext);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>Configures the concrete disposable SQL provider.</summary>
    /// <example><code>options.UseSqlite(connectionString);</code></example>
    protected abstract void ConfigureDatabase(DbContextOptionsBuilder options);

    private void ConfigureContext(DbContextOptionsBuilder options)
    {
        this.ConfigureDatabase(options);
        if (this.useNoTracking) options.UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking);
    }

    /// <inheritdoc />
    protected override async Task<IMetricsStorageProvider> CreateProviderAsync(MetricsStorageOptions options, MetricsTestTimeProvider clock)
    {
        var services = new ServiceCollection(); services.AddSingleton(options); services.AddSingleton<TimeProvider>(clock);
        services.AddDbContext<MetricsDbContext>(this.ConfigureContext);
        this.host = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = this.host.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetricsDbContext>();
        await db.Database.EnsureCreatedAsync();
        db.Model.GetEntityTypes().Count().ShouldBe(2);
        db.Model.FindEntityType(typeof(MetricsRecordEntity)).GetTableName().ShouldBe("__Metrics_Records");
        db.Model.FindEntityType(typeof(MetricsRecordEntity)).GetIndexes().Count().ShouldBe(8);
        db.Model.FindEntityType(typeof(MetricsStateEntity)).GetIndexes().Count().ShouldBe(4);
        db.Model.FindEntityType(typeof(MetricsStateEntity)).FindPrimaryKey().Properties.Single().ClrType.ShouldBe(typeof(string));
        return new EntityFrameworkMetricsStorageProvider<MetricsDbContext>(this.host.GetRequiredService<IServiceScopeFactory>(), options, clock);
    }

    /// <summary>Removes only this test's catalog and disposes its context owner.</summary>
    /// <example><code>await fixture.DisposeAsync();</code></example>
    public async ValueTask DisposeAsync()
    {
        if (this.host is null) return;
        await using (var scope = this.host.CreateAsyncScope()) await scope.ServiceProvider.GetRequiredService<MetricsDbContext>().Database.EnsureDeletedAsync();
        await this.host.DisposeAsync();
    }
}
