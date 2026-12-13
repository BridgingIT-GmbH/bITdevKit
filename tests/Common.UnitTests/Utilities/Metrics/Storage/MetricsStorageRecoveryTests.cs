// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities.MetricsStorage;

using System.Diagnostics;
using System.Text.Json;
using BridgingIT.DevKit.Tests.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

/// <summary>Verifies failure recovery and uncertain commits without coupling the recording path to I/O.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~MetricsStorageRecoveryTests</code></example>
public sealed class MetricsStorageRecoveryTests
{
    /// <summary>An idle flush seals confirmed raw history once. A rejected checkpoint makes a mixed retry ambiguous.</summary>
    /// <example><code>await suite.IdleFlush_SummarizesAcknowledgedRawHistoryOnce(false, true, 1, 1);</code></example>
    [Theory]
    [InlineData(false, false, 10, 1)]
    [InlineData(false, true, 1, 1)]
    [InlineData(false, true, 10, 0)]
    [InlineData(true, false, 10, 0)]
    public async Task IdleFlush_SummarizesAcknowledgedRawHistoryOnce(bool failedProjection, bool lostReply, int batchSize, int expected)
    {
        var clock = new MetricsTestTimeProvider();
        var provider = new FaultProvider(new InMemoryMetricsStorageProvider(new(), clock)) { LoseWriteAcknowledgement = lostReply };
        var services = new ServiceCollection();
        services.AddSingleton(new MetricsStorageOptions { BatchSize = batchSize });
        services.AddSingleton<TimeProvider>(clock);
        services.AddMetricsStorage().WithProvider(_ => provider);
        await using var host = services.BuildServiceProvider();
        using var registration = host.GetRequiredService<MetricsStorageSourceRegistry>().Register(new HistorySource(failedProjection));
        var sut = host.GetRequiredService<MetricsStorageCoordinator>();
        await sut.CaptureAsync();
        await sut.FlushAsync();
        await sut.FlushAsync(force: true);
        clock.Advance(TimeSpan.FromSeconds(62));
        await sut.FlushAsync(force: true);
        await sut.FlushAsync(force: true);

        var generation = sut.GetStatus().Generation;
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var checkpoint = (await provider.ReadCheckpointsAsync(new(generation, "recovery", now))).Value.Records.Single();
        (await provider.ReadHistoryAsync(new(generation, checkpoint.StreamKey, now))).Value.Records.ShouldHaveSingleItem();
        var key = MetricsStorageIdentity.SummaryStreamKey(checkpoint.StreamKey, 60);
        var summaries = (await provider.ReadHistoryAsync(new(generation, key, now))).Value.Records;
        summaries.Count.ShouldBe(expected);
        if (expected > 0)
        {
            var value = JsonSerializer.Deserialize<MetricsHistorySummary>(summaries.Single().PayloadJson);
            value.Segments.Single().Count.ShouldBe(1);
        }
    }

    /// <summary>A clear between summary selection and provider admission retires the open and queued history.</summary>
    /// <example><code>await suite.Clear_DuringSummaryWrite_DoesNotResurrectOldObservations();</code></example>
    [Fact]
    public async Task Clear_DuringSummaryWrite_DoesNotResurrectOldObservations()
    {
        var clock = new MetricsTestTimeProvider();
        var provider = new FaultProvider(new InMemoryMetricsStorageProvider(new(), clock));
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddMetricsStorage().WithProvider(_ => provider);
        await using var host = services.BuildServiceProvider();
        using var registration = host.GetRequiredService<MetricsStorageSourceRegistry>().Register(new HistorySource(false));
        var sut = host.GetRequiredService<MetricsStorageCoordinator>();
        await sut.CaptureAsync();
        await sut.FlushAsync();
        var generation = sut.GetStatus().Generation;
        var checkpoint = (await provider.ReadCheckpointsAsync(new(generation, "recovery", clock.GetUtcNow().ToUnixTimeMilliseconds()))).Value.Records.Single();

        clock.Advance(TimeSpan.FromSeconds(62));
        provider.ClearBeforeSummaryAt = clock.GetUtcNow().ToUnixTimeMilliseconds();
        await sut.FlushAsync(force: true);
        clock.Advance(TimeSpan.FromMinutes(15));
        await sut.FlushAsync(force: true);
        provider.ClearBeforeSummaryAt.ShouldBeNull();
        sut.GetStatus().Generation.ShouldBe(generation + 1);
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var minute = MetricsStorageIdentity.SummaryStreamKey(checkpoint.StreamKey, 60);
        var quarter = MetricsStorageIdentity.SummaryStreamKey(checkpoint.StreamKey, 900);
        foreach (var key in new[] { checkpoint.StreamKey, minute, quarter })
        {
            (await provider.ReadHistoryAsync(new(generation + 1, key, now))).Value.Records.ShouldBeEmpty();
        }
    }

    private sealed class HistorySource(bool fail) : IMetricsStorageSource, IMetricsHistoryProjector
    {
        public string SourceKey => "recovery";

        public IReadOnlyList<MetricsStorageObservation> Capture(DateTimeOffset now) =>
        [
            MetricsStorageObservation.Create(this.SourceKey, "cpu", "test", now, 42),
            MetricsStorageObservation.Create(this.SourceKey, "cpu", "test", now, 42, MetricsStorageRecordKind.Checkpoint)
        ];

        public void CompleteCapture(IReadOnlyList<MetricsStorageObservation> observations) { }

        public void Restore(IReadOnlyList<MetricsStorageRecord> records) { }

        public void Reset() { }

        public bool TryProject(MetricsStorageRecord record, out IReadOnlyList<MetricsHistoryField> fields)
        {
            if (fail) throw new FormatException("Invalid fixture payload.");
            fields = [new("cpu", record.ObservedAt, 42, 1000)];
            return true;
        }
    }

    /// <summary>Keeps recent bootstrap observations and reports loss during an initial backend outage.</summary>
    /// <example><code>await tests.BootstrapOutage_BoundsOwnershipAndPersistsRecentHistory();</code></example>
    [Fact]
    public async Task BootstrapOutage_BoundsOwnershipAndPersistsRecentHistory()
    {
        var clock = new MetricsTestTimeProvider();
        var options = new MetricsStorageOptions { QueueCapacity = 2, BatchSize = 1 };

        var provider = new FaultProvider(new InMemoryMetricsStorageProvider(options, clock)) { FailOpen = true };

        var registrations = new ServiceCollection(); registrations.AddSingleton(options); registrations.AddSingleton<TimeProvider>(clock);
        registrations.AddMetricsStorage().WithProvider(_ => provider);
        await using var host = registrations.BuildServiceProvider();
        var value = 0;
        var source = new MetricsStorageSource("recovery", now =>
        [
            MetricsStorageObservation.Create("recovery", "points", "test", now, value),
            MetricsStorageObservation.Create("recovery", "points", "test", now, value, MetricsStorageRecordKind.Checkpoint)
        ], _ => { }, () => value = 0);
        host.GetRequiredService<MetricsStorageSourceRegistry>().Register(source);
        var sut = host.GetRequiredService<MetricsStorageCoordinator>();
        for (var index = 0; index < 5; index++) { value++; await sut.CaptureAsync(force: true); clock.Advance(TimeSpan.FromSeconds(1)); }

        sut.GetStatus().Pending.ShouldBe(2); sut.GetStatus().Dropped.ShouldBe(3);
        provider.FailOpen = false; clock.Advance(TimeSpan.FromSeconds(30));
        await sut.CaptureAsync(force: true); await sut.FlushAsync(force: true);
        sut.GetStatus().Pending.ShouldBe(0); sut.GetStatus().Restoration.ShouldBe("ready");
        var state = (await provider.OpenAsync(new(Guid.NewGuid()))).Value;
        var history = await provider.ReadHistoryAsync(new(state.Generation, MetricsStorageIdentity.OwnedStream(MetricsStorageIdentity.Hash("recovery", "test", "points"), MetricsOwner.ForRun(sut.Node)), clock.GetUtcNow().ToUnixTimeMilliseconds()));
        history.IsSuccess.ShouldBeTrue(); history.Value.Records.ShouldNotBeEmpty();
        history.Value.Records.ShouldAllBe(record => record.Generation == state.Generation);
        JsonSerializer.Deserialize<int>(history.Value.Records[0].PayloadJson).ShouldBe(5);
    }

    /// <summary>Reconciles a committed clear whose acknowledgement was lost before resuming writes.</summary>
    /// <example><code>await tests.ClearUnknownCommit_ReconcilesWithoutResurrectingQueuedState();</code></example>
    [Fact]
    public async Task ClearUnknownCommit_ReconcilesWithoutResurrectingQueuedState()
    {
        var clock = new MetricsTestTimeProvider(); var provider = new FaultProvider(new InMemoryMetricsStorageProvider(new(), clock));
        var services = new ServiceCollection(); services.AddSingleton<TimeProvider>(clock); services.AddMetricsStorage().WithProvider(_ => provider);
        await using var host = services.BuildServiceProvider(); var total = 5;
        var source = new MetricsStorageSource("recovery", now => [MetricsStorageObservation.Create("recovery", "totals", "test", now, total, MetricsStorageRecordKind.Checkpoint)],
            records => { foreach (var record in records) total += JsonSerializer.Deserialize<int>(record.PayloadJson); }, () => total = 0);
        host.GetRequiredService<MetricsStorageSourceRegistry>().Register(source);
        var sut = host.GetRequiredService<MetricsStorageCoordinator>(); await sut.CaptureAsync(); await sut.FlushAsync();
        total++; await sut.CaptureAsync(); provider.LoseClearAcknowledgement = true;
        (await sut.ClearAsync(Guid.NewGuid())).IsFailure.ShouldBeTrue();
        total.ShouldBe(6); sut.GetStatus().Failure.ShouldBe("clear-uncertain");
        await sut.CaptureAsync(force: true); total.ShouldBe(0); await sut.FlushAsync(force: true);
        var state = (await provider.OpenAsync(new(Guid.NewGuid()))).Value;
        state.Generation.ShouldBe(2);
        var stored = (await provider.ReadCheckpointsAsync(new(state.Generation, "recovery", clock.GetUtcNow().ToUnixTimeMilliseconds()))).Value;
        stored.Records.ShouldHaveSingleItem(); JsonSerializer.Deserialize<int>(stored.Records[0].PayloadJson).ShouldBe(0);
    }

    /// <summary>Retries an ambiguously committed history batch without duplicating observations.</summary>
    /// <example><code>await tests.WriteUnknownCommit_RetriesTheSameObservationIdentity();</code></example>
    [Fact]
    public async Task WriteUnknownCommit_RetriesTheSameObservationIdentity()
    {
        var clock = new MetricsTestTimeProvider(); var provider = new FaultProvider(new InMemoryMetricsStorageProvider(new(), clock)) { LoseWriteAcknowledgement = true };

        var services = new ServiceCollection(); services.AddSingleton<TimeProvider>(clock); services.AddMetricsStorage().WithProvider(_ => provider);
        await using var host = services.BuildServiceProvider();
        var source = new MetricsStorageSource("recovery", now => [MetricsStorageObservation.Create("recovery", "points", "test", now, 7)], _ => { }, () => { });
        host.GetRequiredService<MetricsStorageSourceRegistry>().Register(source);
        var sut = host.GetRequiredService<MetricsStorageCoordinator>(); await sut.CaptureAsync(); await sut.FlushAsync();
        sut.GetStatus().Pending.ShouldBe(1); await sut.FlushAsync(force: true); sut.GetStatus().Pending.ShouldBe(0);
        var state = (await provider.OpenAsync(new(Guid.NewGuid()))).Value;
        var points = (await provider.ReadHistoryAsync(new(state.Generation, MetricsStorageIdentity.OwnedStream(MetricsStorageIdentity.Hash("recovery", "test", "points"), MetricsOwner.ForRun(sut.Node)), clock.GetUtcNow().ToUnixTimeMilliseconds()))).Value;
        points.Records.ShouldHaveSingleItem();
    }

    /// <summary>A repeated confirmed clear identity does not erase measurements recorded afterward.</summary>
    /// <example><code>await tests.Clear_RetryAfterNewMeasurements_IsIdempotent();</code></example>
    [Fact]
    public async Task Clear_RetryAfterNewMeasurements_IsIdempotent()
    {
        var clock = new MetricsTestTimeProvider();
        var services = new ServiceCollection(); services.AddSingleton<TimeProvider>(clock); services.AddMetricsStorage();
        await using var host = services.BuildServiceProvider(); var value = 5;
        host.GetRequiredService<MetricsStorageSourceRegistry>().Register(new MetricsStorageSource("recovery",
            now => [MetricsStorageObservation.Create("recovery", "counter", "test", now, value, MetricsStorageRecordKind.Checkpoint)],
            _ => { }, () => value = 0));
        var sut = host.GetRequiredService<MetricsStorageCoordinator>(); await sut.CaptureAsync(); await sut.FlushAsync();
        var clearId = Guid.NewGuid(); (await sut.ClearAsync(clearId)).IsSuccess.ShouldBeTrue();
        value = 3; await sut.CaptureAsync();
        (await sut.ClearAsync(clearId)).IsSuccess.ShouldBeTrue(); value.ShouldBe(3);
        await sut.FlushAsync(); sut.GetStatus().Generation.ShouldBe(2);
    }

    /// <summary>Persists the last cumulative checkpoint during shutdown without waiting for the normal flush interval.</summary>
    /// <example><code>await tests.Shutdown_CapturesAndFlushesFinalCheckpoint();</code></example>
    [Fact]
    public async Task Shutdown_CapturesAndFlushesFinalCheckpoint()
    {
        var services = new ServiceCollection();
        services.AddMetricsStorage();
        await using var host = services.BuildServiceProvider();
        var coordinator = host.GetRequiredService<MetricsStorageCoordinator>();
        host.GetRequiredService<MetricsStorageSourceRegistry>().Register(new MetricsStorageSource("shutdown",
            now => [MetricsStorageObservation.Create("shutdown", "counter", "test", now, 7, MetricsStorageRecordKind.Checkpoint)], _ => { }, () => { }));
        using var sut = new MetricsStorageWriterService(coordinator, host.GetRequiredService<MetricsStorageOptions>(), Substitute.For<IHostApplicationLifetime>());
        await sut.StopAsync(CancellationToken.None);
        coordinator.GetStatus().Pending.ShouldBe(0);
        coordinator.GetStatus().LastFlush.ShouldNotBeNull();
        var provider = host.GetRequiredService<IMetricsStorageProvider>();
        var state = (await provider.OpenAsync(new(Guid.NewGuid()))).Value;
        var records = await provider.ReadCheckpointsAsync(new(state.Generation, "shutdown", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        JsonSerializer.Deserialize<int>(records.Value.Records.Single().PayloadJson).ShouldBe(7);
    }

    /// <summary>Returns within the single shutdown deadline and retains loss accounting when the backend stops answering.</summary>
    /// <example><code>await tests.Shutdown_StopsWaitingForAnUnavailableBackend();</code></example>
    [Fact]
    public async Task Shutdown_StopsWaitingForAnUnavailableBackend()
    {
        var options = new MetricsStorageOptions { ShutdownTimeout = TimeSpan.FromMilliseconds(100) };

        var provider = new FaultProvider(new InMemoryMetricsStorageProvider(options)) { BlockWrites = true };

        var services = new ServiceCollection();
        services.AddSingleton(options); services.AddMetricsStorage().WithProvider(_ => provider);
        await using var host = services.BuildServiceProvider();
        var coordinator = host.GetRequiredService<MetricsStorageCoordinator>();
        host.GetRequiredService<MetricsStorageSourceRegistry>().Register(new MetricsStorageSource("shutdown",
            now => [MetricsStorageObservation.Create("shutdown", "counter", "test", now, 7, MetricsStorageRecordKind.Checkpoint)], _ => { }, () => { }));
        using var sut = new MetricsStorageWriterService(coordinator, options, Substitute.For<IHostApplicationLifetime>());
        var began = Stopwatch.GetTimestamp();
        await sut.StopAsync(CancellationToken.None);
        Stopwatch.GetElapsedTime(began).ShouldBeLessThan(TimeSpan.FromSeconds(2));
        coordinator.GetStatus().Pending.ShouldBe(1);
        coordinator.GetStatus().LastFlush.ShouldBeNull();
    }

    private sealed class FaultProvider(IMetricsStorageProvider inner) : IMetricsStorageProvider
    {
        public MetricsStorageCapabilities Capabilities => inner.Capabilities;

        public Task<Result<long>> GetUtcNowAsync(CancellationToken cancellationToken = default) { return inner.GetUtcNowAsync(cancellationToken); }

        public Task<Result<MetricsStorageState>> ReadStateAsync(string key, CancellationToken cancellationToken = default) { return inner.ReadStateAsync(key, cancellationToken); }

        public Task<Result<bool>> CompareExchangeStateAsync(MetricsStorageState next, Guid? expectedVersion, CancellationToken cancellationToken = default) { return inner.CompareExchangeStateAsync(next, expectedVersion, cancellationToken); }

        public Task<Result<MetricsStorageStatePage>> ReadStatesAsync(MetricsStateQuery query, CancellationToken cancellationToken = default) { return inner.ReadStatesAsync(query, cancellationToken); }

        public bool FailOpen { get; set; }

        public bool BlockWrites { get; set; }

        public long? ClearBeforeSummaryAt { get; set; }

        public bool LoseClearAcknowledgement { get; set; }

        public bool LoseWriteAcknowledgement { get; set; }

        public Task<Result<MetricsStorageState>> OpenAsync(MetricsStorageOpenRequest request, CancellationToken cancellationToken = default) =>
            this.FailOpen ? Task.FromResult(Result<MetricsStorageState>.Failure("temporarily-unavailable")) : inner.OpenAsync(request, cancellationToken);

        public async Task<Result<MetricsStorageWriteResult>> WriteBatchAsync(MetricsStorageBatch batch, CancellationToken cancellationToken = default)
        {
            if (this.BlockWrites) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            if (this.ClearBeforeSummaryAt is { } now && batch.Records.Any(row => row.SourceKey == MetricsHistorySummary.Source))
            {
                this.ClearBeforeSummaryAt = null;
                await inner.ClearAsync(new(batch.WriterRunId, batch.Generation, Guid.NewGuid(), now, batch.WriterToken), cancellationToken);
            }

            var result = await inner.WriteBatchAsync(batch, cancellationToken);
            if (!this.LoseWriteAcknowledgement) return result;
            this.LoseWriteAcknowledgement = false;
            return Result<MetricsStorageWriteResult>.Failure("unknown-commit");
        }

        public Task<Result<MetricsStoragePage>> ReadCheckpointsAsync(MetricsCheckpointQuery query, CancellationToken cancellationToken = default) => inner.ReadCheckpointsAsync(query, cancellationToken);
        public Task<Result<MetricsStoragePage>> ReadHistoryAsync(MetricsHistoryQuery query, CancellationToken cancellationToken = default) => inner.ReadHistoryAsync(query, cancellationToken);

        public async Task<Result<MetricsStorageState>> ClearAsync(MetricsStorageClearRequest request, CancellationToken cancellationToken = default)
        {
            var result = await inner.ClearAsync(request, cancellationToken);
            if (!this.LoseClearAcknowledgement) return result;
            this.LoseClearAcknowledgement = false;
            return Result<MetricsStorageState>.Failure("unknown-commit");
        }

        public Task<Result<MetricsStorageSweepResult>> SweepAsync(MetricsStorageSweepRequest request, CancellationToken cancellationToken = default) => inner.SweepAsync(request, cancellationToken);
    }
}
