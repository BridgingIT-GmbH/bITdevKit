// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities.MetricsStorage;

using BridgingIT.DevKit.Tests.Metrics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Runs provider-independent storage and registration contracts.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~MetricsStorage</code></example>
public sealed class MetricsStorageContractTests : MetricsStorageProviderContractTestsBase
{
    /// <inheritdoc />
    protected override Task<IMetricsStorageProvider> CreateProviderAsync(MetricsStorageOptions options, MetricsTestTimeProvider clock) =>
        Task.FromResult<IMetricsStorageProvider>(new InMemoryMetricsStorageProvider(options, clock));

    /// <summary>Binds storage configuration through AddMetrics while preserving fluent overrides and one shared core.</summary>
    /// <example><code>tests.MetricsBuilder_ConfiguresStorageAndPreservesExplicitOverrides();</code></example>
    [Fact]
    public void MetricsBuilder_ConfiguresStorageAndPreservesExplicitOverrides()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["FlushInterval"] = "00:00:17", ["Retention"] = "2.00:00:00", ["Enabled"] = "false"
        }).Build();
        MetricsBuilderContext callback = null;

        var sut = services.AddMetrics(o =>
        {
            callback = o;
            o.Enabled(false).AddEndpoints().WithStorage(config, storage => storage.Retention(TimeSpan.FromDays(3)));
        });
        var hostedServices = services.Count(d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService));
        services.AddMetrics(o => o.WithStorage(config));

        using var host = services.BuildServiceProvider();
        sut.ShouldBeSameAs(callback);
        sut.Options.Enabled.ShouldBeFalse();
        sut.Options.EndpointsEnabled.ShouldBeTrue();
        var storage = host.GetRequiredService<MetricsStorageOptions>();
        storage.FlushInterval.ShouldBe(TimeSpan.FromSeconds(17));
        storage.Retention.ShouldBe(TimeSpan.FromDays(3));
        storage.Enabled.ShouldBeFalse();
        host.GetRequiredService<IMetricsStorageProvider>().ShouldBeOfType<InMemoryMetricsStorageProvider>();
        services.Count(d => d.ServiceType == typeof(MetricsStorageOptions)).ShouldBe(1);
        services.Count(d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)).ShouldBe(hostedServices);
    }

    /// <summary>Rejects misspelled storage keys through the metrics feature registration.</summary>
    /// <example><code>tests.MetricsBuilder_RejectsUnknownStorageConfiguration();</code></example>
    [Fact]
    public void MetricsBuilder_RejectsUnknownStorageConfiguration()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Retentoin"] = "2.00:00:00" }).Build();

        Should.Throw<InvalidOperationException>(() => services.AddMetrics(o => o.WithStorage(config)));
    }

    /// <summary>Checks defaults and explicit fluent precedence without replacing the selected store.</summary>
    /// <example><code>tests.Configuration_IsStableAcrossEnsureCalls();</code></example>
    [Fact]
    public void Configuration_IsStableAcrossEnsureCalls()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Retention"] = "2.00:00:00" }).Build();
        var context = services.AddMetricsStorage(config, options => options.Retention(TimeSpan.FromDays(3))).WithInMemoryProvider();
        services.AddMetricsStorage();
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<MetricsStorageOptions>().Retention.ShouldBe(TimeSpan.FromDays(3));
        context.Options.FlushInterval.ShouldBe(TimeSpan.FromSeconds(10));
        context.Options.SweepInterval.ShouldBe(TimeSpan.FromMinutes(5));
        provider.GetRequiredService<IMetricsStorageProvider>().ShouldBeOfType<InMemoryMetricsStorageProvider>();
        Should.Throw<InvalidOperationException>(() => context.WithProvider<TestStore>());
    }

    /// <summary>Keeps selected retry ownership charged while evicting oldest pending records.</summary>
    /// <example><code>tests.Queue_ChargesInflightAndKeepsRecentPendingData();</code></example>
    [Fact]
    public void Queue_ChargesInflightAndKeepsRecentPendingData()
    {
        var options = new MetricsStorageOptions { QueueCapacity = 2, BatchSize = 1 };

        var sut = new MetricsStorageQueue(options); var clock = new MetricsTestTimeProvider();
        var state = new MetricsStorageState { WriterRunId = Guid.NewGuid() }; var stream = MetricsStorageIdentity.Hash("queue");
        var first = Record(state, clock, stream, 1); var second = Record(state, clock, stream, 2); var third = Record(state, clock, stream, 3);
        sut.TryAdd(first).ShouldBeTrue(); var selected = sut.SelectBatch();
        sut.TryAdd(second).ShouldBeTrue(); sut.TryAdd(third).ShouldBeTrue();
        sut.SelectBatch().ShouldBeSameAs(selected); sut.GetStatus().Count.ShouldBe(2); sut.GetStatus().Dropped.ShouldBe(1);
        sut.CompleteBatch(); sut.SelectBatch().Single().Id.ShouldBe(third.Id);
    }

    /// <summary>Retains older contributions in the provider without importing them into a new run.</summary>
    /// <example><code>await tests.Coordinator_KeepsRunsIndependentAndClearsAllOwners();</code></example>
    [Fact]
    public async Task Coordinator_KeepsRunsIndependentAndClearsAllOwners()
    {
        var options = new MetricsStorageOptions(); var clock = new MetricsTestTimeProvider();
        var store = new InMemoryMetricsStorageProvider(options, clock);
        var first = new ServiceCollection(); first.AddSingleton<TimeProvider>(clock); first.AddSingleton<INodeIdentityProvider>(new TestNodeIdentityProvider(clock)); first.AddMetricsStorage().WithProvider(_ => store);
        await using var oldHost = first.BuildServiceProvider(); var oldTotal = 5;
        oldHost.GetRequiredService<MetricsStorageSourceRegistry>().Register(Source(() => oldTotal, value => oldTotal += value, () => oldTotal = 0));
        var previous = oldHost.GetRequiredService<MetricsStorageCoordinator>(); await previous.CaptureAsync(); await previous.FlushAsync();
        var next = new ServiceCollection(); next.AddSingleton<TimeProvider>(clock); next.AddSingleton<INodeIdentityProvider>(new TestNodeIdentityProvider(clock)); next.AddMetricsStorage().WithProvider(_ => store);
        await using var newHost = next.BuildServiceProvider(); var current = 3;
        newHost.GetRequiredService<MetricsStorageSourceRegistry>().Register(Source(() => current, value => current += value, () => current = 0));
        var sut = newHost.GetRequiredService<MetricsStorageCoordinator>(); await sut.CaptureAsync(); current.ShouldBe(3);
        await sut.CaptureAsync(); current.ShouldBe(3);
        (await sut.ClearAsync(Guid.NewGuid())).IsSuccess.ShouldBeTrue(); current.ShouldBe(0);
        await sut.CaptureAsync(); current.ShouldBe(0);
    }

    /// <summary>Rejects cursor timestamps outside the supported UTC range before constructing index bounds.</summary>
    /// <example><code>tests.Cursor_InvalidObservationTime_IsRejected();</code></example>
    [Fact]
    public void Cursor_InvalidObservationTime_IsRejected()
    {
        var state = new MetricsStorageState { WriterRunId = Guid.NewGuid() };

        var stream = MetricsStorageIdentity.Hash("cursor");
        var binding = MetricsStorageIdentity.Binding(state.Generation, stream);
        var cursor = MetricsStorageIdentity.EncodeCursor(binding, Record(state, new MetricsTestTimeProvider(), stream, 1) with { ObservedAt = long.MinValue });
        Should.Throw<ArgumentException>(() => MetricsStorageIdentity.DecodeCursor(cursor, binding));
    }

    /// <summary>Reports disabled storage immediately and performs no automatic provider operations.</summary>
    /// <example><code>await tests.DisabledStorage_WithoutProviderIo_ReportsDisabled();</code></example>
    [Fact]
    public async Task DisabledStorage_WithoutProviderIo_ReportsDisabled()
    {
        var services = new ServiceCollection();
        services.AddMetricsStorage(configure: options => options.Enabled(false)).WithProvider(_ => new TestStore());
        await using var host = services.BuildServiceProvider();
        var sut = host.GetRequiredService<MetricsStorageCoordinator>();
        sut.GetStatus().Restoration.ShouldBe("disabled");
        await sut.CaptureAsync(); await sut.FlushAsync();
        (await sut.SweepAsync()).ShouldBeFalse();
        sut.GetStatus().Restoration.ShouldBe("disabled");
    }

    private static MetricsStorageSource Source(Func<int> value, Action<int> restore, Action reset) => new("test_metrics",
        now => [MetricsStorageObservation.Create("test_metrics", "counter", "test", now, value(), MetricsStorageRecordKind.Checkpoint)],
        records => { foreach (var record in records.Where(r => r.Kind == MetricsStorageRecordKind.Checkpoint)) restore(System.Text.Json.JsonSerializer.Deserialize<int>(record.PayloadJson)); }, reset);

    private sealed class TestStore : IMetricsStorageProvider
    {
        public MetricsStorageCapabilities Capabilities { get; } = new("test", false, false);

        public Task<Result<long>> GetUtcNowAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<Result<MetricsStorageState>> ReadStateAsync(string key, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<Result<bool>> CompareExchangeStateAsync(MetricsStorageState next, Guid? expectedVersion, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<Result<MetricsStorageStatePage>> ReadStatesAsync(MetricsStateQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<Result<MetricsStorageState>> OpenAsync(MetricsStorageOpenRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<MetricsStorageWriteResult>> WriteBatchAsync(MetricsStorageBatch batch, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<MetricsStoragePage>> ReadCheckpointsAsync(MetricsCheckpointQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<MetricsStoragePage>> ReadHistoryAsync(MetricsHistoryQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<MetricsStorageState>> ClearAsync(MetricsStorageClearRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<MetricsStorageSweepResult>> SweepAsync(MetricsStorageSweepRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
