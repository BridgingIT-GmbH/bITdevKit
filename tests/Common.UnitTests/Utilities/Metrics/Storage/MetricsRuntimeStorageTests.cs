// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities.MetricsStorage;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>Verifies runtime storage controls at the provider boundary.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~MetricsRuntimeStorageTests</code></example>
public sealed class MetricsRuntimeStorageTests
{
    /// <summary>A flush logs the total accepted across batches at Trace, then stays quiet when the queue is empty.</summary>
    /// <example><code>dotnet test --filter FlushAsync_MultipleBatchesThenEmpty_LogsOneSummary</code></example>
    [Fact]
    public async Task FlushAsync_MultipleBatchesThenEmpty_LogsOneSummary()
    {
        var logger = Substitute.For<ILogger<MetricsStorageCoordinator>>();
        logger.IsEnabled(LogLevel.Trace).Returns(true);
        var services = new ServiceCollection().AddSingleton(logger);
        services.AddMetricsStorage(configure: options => options.BatchSize(1));
        await using var host = services.BuildServiceProvider();
        host.GetRequiredService<MetricsStorageSourceRegistry>().Register(new MetricsStorageSource("runtime_probe", now =>
        [
            MetricsStorageObservation.Create("runtime_probe", "first", "test", now, 1, MetricsStorageRecordKind.Checkpoint),
            MetricsStorageObservation.Create("runtime_probe", "second", "test", now, 2, MetricsStorageRecordKind.Checkpoint)
        ], _ => { }, () => { }));
        var sut = host.GetRequiredService<MetricsStorageCoordinator>();

        await sut.CaptureAsync();
        await sut.FlushAsync();
        await sut.FlushAsync();

        var entry = logger.ReceivedCalls().Single(call => call.GetMethodInfo().Name == nameof(ILogger.Log)).GetArguments();
        entry[0].ShouldBe(LogLevel.Trace);
        var properties = (IReadOnlyList<KeyValuePair<string, object>>)entry[2];
        properties.ShouldContain(property => property.Key == "LogKey" && Equals(property.Value, "MTR"));
        entry[2].ToString().ShouldContain("count=2");
    }

    /// <summary>A storage pause keeps pending data and resumes persistence from the current local aggregate.</summary>
    /// <example><code>await tests.Disable_Storage_PreservesQueueAndPersistsLocalChangesOnResume();</code></example>
    [Fact]
    public async Task Disable_Storage_PreservesQueueAndPersistsLocalChangesOnResume()
    {
        var services = new ServiceCollection();
        InMemoryMetricsStorageProvider provider = null;
        services.AddMetricsStorage().WithProvider(sp => provider = new(sp.GetRequiredService<MetricsStorageOptions>()));
        await using var host = services.BuildServiceProvider();
        var sut = host.GetRequiredService<MetricsStorageCoordinator>();
        var control = host.GetRequiredService<IMetricsControl>();
        var queue = host.GetRequiredService<MetricsStorageQueue>();
        var value = 2;
        host.GetRequiredService<MetricsStorageSourceRegistry>().Register(new MetricsStorageSource("runtime_probe",
            now => [MetricsStorageObservation.Create("runtime_probe", "counter", "test", now, value, MetricsStorageRecordKind.Checkpoint)], _ => { }, () => { }));
        await sut.CaptureAsync();
        queue.GetStatus().Count.ShouldBe(1);

        control.Disable(MetricsActivity.Storage);
        value = 8;
        await sut.CaptureAsync(); await sut.FlushAsync();
        queue.GetStatus().Count.ShouldBe(1);
        control.Enable(MetricsActivity.Storage);
        await sut.CaptureAsync(); await sut.FlushAsync();

        var page = await provider.ReadCheckpointsAsync(new(1, "runtime_probe", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 10));
        page.Value.Records.ShouldHaveSingleItem().PayloadJson.ShouldBe("8");
        queue.GetStatus().Count.ShouldBe(0);
    }

    /// <summary>A paused backend performs no restore, write, sweep, or administrative clear.</summary>
    /// <example><code>await tests.Disable_Storage_StopsProviderWorkUntilResume();</code></example>
    [Fact]
    public async Task Disable_Storage_StopsProviderWorkUntilResume()
    {
        var services = new ServiceCollection();
        SpyProvider provider = null;
        services.AddMetricsStorage().WithProvider(sp => provider = new(new(sp.GetRequiredService<MetricsStorageOptions>())));
        await using var host = services.BuildServiceProvider();
        var sut = host.GetRequiredService<MetricsStorageCoordinator>();
        var control = host.GetRequiredService<IMetricsControl>();
        RegisterSource(host);
        control.Disable(MetricsActivity.Storage);

        await sut.CaptureAsync(); await sut.FlushAsync(); await sut.SweepAsync();
        (await sut.ClearAsync(Guid.NewGuid())).IsFailure.ShouldBeTrue();
        provider.Calls.ShouldBe(0);
        control.IsCollectionEnabled.ShouldBeTrue();

        control.Enable(MetricsActivity.Storage);
        await sut.CaptureAsync(); await sut.FlushAsync();
        provider.Calls.ShouldBeGreaterThan(0);
        provider.Writes.ShouldBe(1);
    }

    /// <summary>A critical section waits for the current batch and blocks subsequent provider work.</summary>
    /// <example><code>await tests.SuspendAsync_InFlightBatch_QuiescesStorage();</code></example>
    [Fact]
    public async Task SuspendAsync_InFlightBatch_QuiescesStorage()
    {
        var services = new ServiceCollection();
        SpyProvider provider = null;
        services.AddMetricsStorage().WithProvider(sp => provider = new(new(sp.GetRequiredService<MetricsStorageOptions>())));
        await using var host = services.BuildServiceProvider();
        var sut = host.GetRequiredService<MetricsStorageCoordinator>();
        var control = host.GetRequiredService<IMetricsControl>();
        RegisterSource(host);
        await sut.CaptureAsync();
        provider.BlockWrites = true;
        var flush = sut.FlushAsync();
        await provider.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var pending = control.SuspendAsync().AsTask();
        pending.IsCompleted.ShouldBeFalse();
        provider.ReleaseWrite.SetResult();
        await flush;

        using (await pending.WaitAsync(TimeSpan.FromSeconds(5)))
        {
            var calls = provider.Calls;
            await sut.CaptureAsync(); await sut.FlushAsync(); await sut.SweepAsync();
            provider.Calls.ShouldBe(calls);
        }

        control.IsCollectionEnabled.ShouldBeTrue();
        control.IsStorageEnabled.ShouldBeTrue();
    }

    private static void RegisterSource(IServiceProvider host) => host.GetRequiredService<MetricsStorageSourceRegistry>().Register(new MetricsStorageSource("runtime_probe",
        now => [MetricsStorageObservation.Create("runtime_probe", "counter", "test", now, 1, MetricsStorageRecordKind.Checkpoint)], _ => { }, () => { }));

    private sealed class SpyProvider(InMemoryMetricsStorageProvider inner) : IMetricsStorageProvider
    {
        public MetricsStorageCapabilities Capabilities => inner.Capabilities;

        public Task<Result<long>> GetUtcNowAsync(CancellationToken cancellationToken = default) { this.Calls++; return inner.GetUtcNowAsync(cancellationToken); }

        public Task<Result<MetricsStorageState>> ReadStateAsync(string key, CancellationToken cancellationToken = default) { this.Calls++; return inner.ReadStateAsync(key, cancellationToken); }

        public Task<Result<bool>> CompareExchangeStateAsync(MetricsStorageState next, Guid? expectedVersion, CancellationToken cancellationToken = default) { this.Calls++; return inner.CompareExchangeStateAsync(next, expectedVersion, cancellationToken); }

        public Task<Result<MetricsStorageStatePage>> ReadStatesAsync(MetricsStateQuery query, CancellationToken cancellationToken = default) { this.Calls++; return inner.ReadStatesAsync(query, cancellationToken); }

        public int Calls;
        public int Writes;
        public bool BlockWrites;
        public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<Result<MetricsStorageState>> OpenAsync(MetricsStorageOpenRequest request, CancellationToken cancellationToken = default)
        {
            this.Calls++; return inner.OpenAsync(request, cancellationToken);
        }

        public async Task<Result<MetricsStorageWriteResult>> WriteBatchAsync(MetricsStorageBatch batch, CancellationToken cancellationToken = default)
        {
            this.Calls++; this.Writes++;
            this.WriteStarted.TrySetResult();
            if (this.BlockWrites) await this.ReleaseWrite.Task.WaitAsync(cancellationToken);
            return await inner.WriteBatchAsync(batch, cancellationToken);
        }

        public Task<Result<MetricsStoragePage>> ReadCheckpointsAsync(MetricsCheckpointQuery query, CancellationToken cancellationToken = default)
        {
            this.Calls++; return inner.ReadCheckpointsAsync(query, cancellationToken);
        }

        public Task<Result<MetricsStoragePage>> ReadHistoryAsync(MetricsHistoryQuery query, CancellationToken cancellationToken = default)
        {
            this.Calls++; return inner.ReadHistoryAsync(query, cancellationToken);
        }

        public Task<Result<MetricsStorageState>> ClearAsync(MetricsStorageClearRequest request, CancellationToken cancellationToken = default)
        {
            this.Calls++; return inner.ClearAsync(request, cancellationToken);
        }

        public Task<Result<MetricsStorageSweepResult>> SweepAsync(MetricsStorageSweepRequest request, CancellationToken cancellationToken = default)
        {
            this.Calls++; return inner.SweepAsync(request, cancellationToken);
        }
    }
}
