// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities.MetricsStorage;

using BridgingIT.DevKit.Tests.Metrics;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Checks writer health against admission times, retry ownership and clear generations.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~MetricsStorageHealthTests</code></example>
public sealed class MetricsStorageHealthTests
{
    /// <summary>A backdated observation ages only from admission, including after checkpoint replacement.</summary>
    /// <example><code>await tests.Admission_ReplacementRetainsTheOriginalDeadline();</code></example>
    [Fact]
    public async Task Admission_ReplacementRetainsTheOriginalDeadline()
    {
        var clock = new MetricsTestTimeProvider();
        var provider = Substitute.For<IMetricsStorageProvider>();
        provider.OpenAsync(Arg.Any<MetricsStorageOpenRequest>(), Arg.Any<CancellationToken>()).Returns(Opened());
        provider.WriteBatchAsync(Arg.Any<MetricsStorageBatch>(), Arg.Any<CancellationToken>()).Returns(Written());
        var value = 0;
        await using var host = Host(clock, provider, now =>
            [MetricsStorageObservation.Create("writer", "counter", "test", now.AddHours(-2), ++value, MetricsStorageRecordKind.Checkpoint)]);
        var sut = host.GetRequiredService<MetricsStorageCoordinator>();
        sut.GetStatus().Health.ShouldBe(MetricsHealthState.WarmingUp);
        var admitted = clock.GetUtcNow();

        await sut.CaptureAsync();
        clock.Advance(TimeSpan.FromSeconds(5));
        await sut.CaptureAsync();
        var current = sut.GetStatus();
        current.Pending.ShouldBe(1);
        current.OldestPendingAtUtc.ShouldBe(admitted);
        current.Dropped.ShouldBe(0);
        current.Health.ShouldBe(MetricsHealthState.Healthy);

        clock.Advance(TimeSpan.FromSeconds(15));
        sut.GetStatus().Health.ShouldBe(MetricsHealthState.Healthy);
        clock.Advance(TimeSpan.FromTicks(1));
        var calls = provider.ReceivedCalls().Count();
        for (var index = 0; index < 100; index++)
            sut.GetStatus().ShouldBe(current with { Health = MetricsHealthState.Degraded });
        provider.ReceivedCalls().Count().ShouldBe(calls);
        await sut.FlushAsync();
        sut.GetStatus().Health.ShouldBe(MetricsHealthState.Healthy);
        sut.GetStatus().Pending.ShouldBe(0);
        sut.GetStatus().OldestPendingAtUtc.ShouldBeNull();
    }

    /// <summary>Tracks skipped bootstrap records and selected records independently across eviction, retry and drain.</summary>
    /// <example><code>tests.Queue_AdmissionOrderSurvivesSkippedEntriesAndRetries();</code></example>
    [Fact]
    public void Queue_AdmissionOrderSurvivesSkippedEntriesAndRetries()
    {
        var clock = new MetricsTestTimeProvider();
        var sut = new MetricsStorageQueue(new() { QueueCapacity = 2, BatchSize = 1 }, clock);
        var state = new MetricsStorageState { WriterRunId = Guid.NewGuid() };
        var stream = MetricsStorageIdentity.Hash("admission");
        var first = MetricsStorageProviderContractTestsBase.Record(state, clock, stream, 1) with { Generation = 0 };
        var second = MetricsStorageProviderContractTestsBase.Record(state, clock, stream, 2);
        var third = MetricsStorageProviderContractTestsBase.Record(state, clock, stream, 3);

        var firstAt = clock.GetUtcNow();
        sut.TryAdd(first, true).ShouldBeTrue();
        clock.Advance(TimeSpan.FromSeconds(1));
        var secondAt = clock.GetUtcNow();
        sut.TryAdd(second).ShouldBeTrue();
        var batch = sut.SelectBatch();
        batch.Single().ShouldBeSameAs(second);
        sut.GetStatus(out var oldest).InFlight.ShouldBe(1);
        oldest.ShouldBe(firstAt);
        clock.Advance(TimeSpan.FromSeconds(1));
        var thirdAt = clock.GetUtcNow();
        sut.TryAdd(third).ShouldBeTrue();
        sut.SelectBatch().ShouldBeSameAs(batch);

        var current = sut.GetStatus(out oldest);
        oldest.ShouldBe(secondAt);
        current.Count.ShouldBe(2);
        current.Dropped.ShouldBe(1);
        current.Bytes.ShouldBe(second.AccountedBytes + third.AccountedBytes);
        current.InFlightBytes.ShouldBe(second.AccountedBytes);
        sut.CompleteBatch();
        sut.GetStatus(out oldest).Count.ShouldBe(1);
        oldest.ShouldBe(thirdAt);
        sut.SelectBatch().Single().ShouldBeSameAs(third);
        sut.Clear();
        sut.GetStatus(out oldest).ShouldBe(default);
        oldest.ShouldBeNull();
    }

    /// <summary>A failed write survives reopen, renewal loss and pause until a successful drain. New losses require a clean cycle.</summary>
    /// <example><code>await tests.Retry_ReopenRetainsFailureAndClearResetsDiagnostics();</code></example>
    [Fact]
    public async Task Retry_ReopenRetainsFailureAndClearResetsDiagnostics()
    {
        var clock = new MetricsTestTimeProvider();
        var provider = Substitute.For<IMetricsStorageProvider>();
        var blocked = new TaskCompletionSource<Result<MetricsStorageWriteResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.OpenAsync(Arg.Any<MetricsStorageOpenRequest>(), Arg.Any<CancellationToken>())
            .Returns(Opened(), Opened(), Task.FromResult(Result<MetricsStorageState>.Failure("offline")), Opened());
        provider.WriteBatchAsync(Arg.Any<MetricsStorageBatch>(), Arg.Any<CancellationToken>())
            .Returns(blocked.Task, Task.FromResult(Result<MetricsStorageWriteResult>.Success(new MetricsStorageWriteResult(0, 0, 1, 1))));
        provider.ClearAsync(Arg.Any<MetricsStorageClearRequest>(), Arg.Any<CancellationToken>()).Returns(Opened(2));
        await using var host = Host(clock, provider, now =>
        [
            MetricsStorageObservation.Create("writer", "first", "test", now, 7),
            MetricsStorageObservation.Create("writer", "second", "test", now, 8)
        ]);
        var sut = host.GetRequiredService<MetricsStorageCoordinator>();
        await sut.CaptureAsync();
        var admitted = sut.GetStatus();

        var flush = sut.FlushAsync();
        var active = sut.GetStatus();
        active.InFlight.ShouldBe(2);
        active.Pending.ShouldBe(active.InFlight);
        active.InFlightBytes.ShouldBe(admitted.PendingBytes);
        active.PendingBytes.ShouldBe(admitted.PendingBytes);
        active.OldestPendingAtUtc.ShouldBe(admitted.OldestPendingAtUtc);
        blocked.SetResult(Result<MetricsStorageWriteResult>.Failure("ambiguous-write"));
        await flush;
        sut.GetStatus().Health.ShouldBe(MetricsHealthState.Degraded);
        sut.GetStatus().Failure.ShouldBe("flush-failed");
        sut.GetStatus().FailureCount.ShouldBe(1);

        clock.Advance(TimeSpan.FromSeconds(20));
        var failedAt = clock.GetUtcNow();
        (await sut.GetSessionAsync()).IsFailure.ShouldBeTrue();
        sut.GetStatus().Health.ShouldBe(MetricsHealthState.Degraded);
        clock.Advance(TimeSpan.FromSeconds(40));
        sut.GetStatus().Health.ShouldBe(MetricsHealthState.Unavailable);
        var calls = provider.ReceivedCalls().Count();
        using (host.GetRequiredService<IMetricsControl>().Suspend(MetricsActivity.Storage))
        {
            await sut.CaptureAsync();
            await sut.FlushAsync();
            await sut.SweepAsync();
            (await sut.GetSessionAsync()).IsFailure.ShouldBeTrue();
            sut.GetStatus().Health.ShouldBe(MetricsHealthState.Paused);
        }

        provider.ReceivedCalls().Count().ShouldBe(calls);
        (await sut.GetSessionAsync()).IsSuccess.ShouldBeTrue();
        sut.GetStatus().Failure.ShouldBe("flush-failed");
        sut.GetStatus().Health.ShouldBe(MetricsHealthState.Degraded);
        await sut.FlushAsync();
        var loss = sut.GetStatus();
        loss.Health.ShouldBe(MetricsHealthState.Degraded);
        loss.Failure.ShouldBeNull();
        loss.Dropped.ShouldBe(2);
        loss.Expired.ShouldBe(1);
        loss.Rejected.ShouldBe(1);
        loss.Pending.ShouldBe(0);
        loss.InFlight.ShouldBe(0);
        loss.LastLossAtUtc.ShouldBe(clock.GetUtcNow());

        clock.Advance(TimeSpan.FromSeconds(10));
        await sut.FlushAsync();
        var recovered = sut.GetStatus();
        recovered.Health.ShouldBe(MetricsHealthState.Healthy);
        recovered.FailureCount.ShouldBe(2);
        recovered.LastFailureAtUtc.ShouldBe(failedAt);
        recovered.LastFailureReason.ShouldBe("open-failed");
        recovered.LastLossAtUtc.ShouldBe(loss.LastLossAtUtc);
        recovered.Dropped.ShouldBe(2);
        (await sut.ClearAsync(Guid.NewGuid())).IsSuccess.ShouldBeTrue();
        var cleared = sut.GetStatus();
        cleared.Generation.ShouldBe(2);
        cleared.LastLossAtUtc.ShouldBeNull();
        cleared.LastFailureAtUtc.ShouldBeNull();
        cleared.LastFailureReason.ShouldBeNull();
        cleared.FailureCount.ShouldBe(0);
        cleared.Dropped.ShouldBe(0);
        cleared.LastFlush.ShouldBeNull();
        cleared.Health.ShouldBe(MetricsHealthState.Healthy);
    }

    /// <summary>A timeout during first admission differs from a timeout while writing a retained batch.</summary>
    /// <example><code>await tests.Timeout_RetrySettlesOnlyTheOperationThatSucceeded();</code></example>
    [Fact]
    public async Task Timeout_RetrySettlesOnlyTheOperationThatSucceeded()
    {
        var clock = new MetricsTestTimeProvider();
        var provider = Substitute.For<IMetricsStorageProvider>();
        provider.OpenAsync(Arg.Any<MetricsStorageOpenRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Result<MetricsStorageState>>(new OperationCanceledException()), Opened());
        provider.WriteBatchAsync(Arg.Any<MetricsStorageBatch>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Result<MetricsStorageWriteResult>>(new OperationCanceledException()), Written());
        await using var host = Host(clock, provider, now => [MetricsStorageObservation.Create("writer", "points", "test", now, 7)]);
        var sut = host.GetRequiredService<MetricsStorageCoordinator>();

        await sut.CaptureAsync();
        sut.GetStatus().Health.ShouldBe(MetricsHealthState.Unavailable);
        sut.GetStatus().Failure.ShouldBe("open-timeout");
        clock.Advance(TimeSpan.FromSeconds(1));
        await sut.FlushAsync();
        sut.GetStatus().InFlight.ShouldBe(1);
        sut.GetStatus().Health.ShouldBe(MetricsHealthState.Degraded);
        sut.GetStatus().Failure.ShouldBe("flush-timeout");
        clock.Advance(TimeSpan.FromSeconds(1));
        await sut.FlushAsync();

        sut.GetStatus().FailureCount.ShouldBe(2);
        sut.GetStatus().LastFailureReason.ShouldBe("flush-timeout");
        sut.GetStatus().Pending.ShouldBe(0);
        sut.GetStatus().Health.ShouldBe(MetricsHealthState.Healthy);
    }

    /// <summary>Independent source and sweep errors recover only on their own successes.</summary>
    /// <example><code>await tests.CaptureAndSweep_IndependentFailuresSurviveEmptyFlush();</code></example>
    [Fact]
    public async Task CaptureAndSweep_IndependentFailuresSurviveEmptyFlush()
    {
        var clock = new MetricsTestTimeProvider();
        var provider = Substitute.For<IMetricsStorageProvider>();
        provider.OpenAsync(Arg.Any<MetricsStorageOpenRequest>(), Arg.Any<CancellationToken>()).Returns(Opened());
        provider.SweepAsync(Arg.Any<MetricsStorageSweepRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Result<MetricsStorageSweepResult>>(new OperationCanceledException()),
                Task.FromResult(Result<MetricsStorageSweepResult>.Success(new MetricsStorageSweepResult(9, false))));
        var failed = true;
        await using var host = Host(clock, provider, _ => failed ? throw new InvalidOperationException("private") : []);
        var sut = host.GetRequiredService<MetricsStorageCoordinator>();

        await sut.CaptureAsync();
        await sut.SweepAsync();
        await sut.FlushAsync();
        sut.GetStatus().FailureCount.ShouldBe(2);
        sut.GetStatus().Failure.ShouldBe("sweep-timeout");
        await sut.SweepAsync();
        sut.GetStatus().Failure.ShouldBe("capture-failed");
        sut.GetStatus().Health.ShouldBe(MetricsHealthState.Degraded);
        failed = false;
        await sut.CaptureAsync();

        sut.GetStatus().Failure.ShouldBeNull();
        sut.GetStatus().LastFailureReason.ShouldBe("sweep-timeout");
        sut.GetStatus().Dropped.ShouldBe(0);
        sut.GetStatus().Health.ShouldBe(MetricsHealthState.Healthy);
    }

    /// <summary>Pre-persistence expiration recovers on an empty writer cycle. The same clear generation never resets twice.</summary>
    /// <example><code>await tests.Clear_BroadcastResetsTheGenerationOnlyOnce();</code></example>
    [Fact]
    public async Task Clear_BroadcastResetsTheGenerationOnlyOnce()
    {
        var clock = new MetricsTestTimeProvider();
        var provider = Substitute.For<IMetricsStorageProvider>();
        provider.OpenAsync(Arg.Any<MetricsStorageOpenRequest>(), Arg.Any<CancellationToken>()).Returns(Opened(), Opened(2));
        var resets = 0;
        await using var host = Host(clock, provider, now => [MetricsStorageObservation.Create("writer", "points", "test", now.AddDays(-9), 7)], () => resets++);
        var sut = host.GetRequiredService<MetricsStorageCoordinator>();
        var control = host.GetRequiredService<MetricsControl>();
        var handler = new MetricsControlBroadcastHandler(control, sut, host.GetRequiredService<IMetricsStorageQueryService>(), new());
        var now = clock.GetUtcNow();
        var context = new BroadcastContext(Guid.NewGuid(), ["metrics_test"], now, now.AddMinutes(1), null);
        var command = new MetricsControlBroadcast(MetricsActivity.All, null, 2);

        await sut.CaptureAsync();
        sut.GetStatus().Pending.ShouldBe(0);
        sut.GetStatus().Dropped.ShouldBe(1);
        sut.GetStatus().Health.ShouldBe(MetricsHealthState.Degraded);
        await sut.FlushAsync();
        sut.GetStatus().Health.ShouldBe(MetricsHealthState.Healthy);
        using var pause = control.Suspend(MetricsActivity.Collection);
        await handler.HandleAsync(command, context, CancellationToken.None);
        await sut.CaptureAsync();
        var version = control.GetState().CollectionVersion;
        await handler.HandleAsync(command, context with { BroadcastId = Guid.NewGuid() }, CancellationToken.None);
        await sut.CaptureAsync();

        resets.ShouldBe(1);
        control.IsCollectionEnabled.ShouldBeFalse();
        control.GetState().CollectionVersion.ShouldBe(version);
        sut.GetStatus().Generation.ShouldBe(2);
        sut.GetStatus().Dropped.ShouldBe(0);
        sut.GetStatus().LastLossAtUtc.ShouldBeNull();
    }

    /// <summary>Storage capacity evictions remain separate from queue loss and clear only at a new generation.</summary>
    /// <example><code>await tests.MemoryCapacity_TracksEvictionsWithoutDegradingTheWriter();</code></example>
    [Fact]
    public async Task MemoryCapacity_TracksEvictionsWithoutDegradingTheWriter()
    {
        var clock = new MetricsTestTimeProvider();
        var provider = new InMemoryMetricsStorageProvider(new() { MemoryMaximumRecords = 1 }, clock);
        await using var host = Host(clock, provider, now =>
        [
            MetricsStorageObservation.Create("writer", "first", "test", now, 7),
            MetricsStorageObservation.Create("writer", "second", "test", now, 8)
        ]);
        var sut = host.GetRequiredService<MetricsStorageCoordinator>();
        var clear = Guid.NewGuid();

        await sut.CaptureAsync();
        await sut.FlushAsync();
        var retained = sut.GetStatus();
        retained.Health.ShouldBe(MetricsHealthState.Healthy);
        retained.Evicted.ShouldBe(1);
        retained.Dropped.ShouldBe(0);
        retained.LastLossAtUtc.ShouldBeNull();
        (await sut.ClearAsync(clear)).IsSuccess.ShouldBeTrue();
        sut.GetStatus().Evicted.ShouldBe(0);

        await sut.CaptureAsync();
        await sut.FlushAsync();
        var current = sut.GetStatus();
        current.LastFlush.ShouldNotBeNull();
        (await sut.ClearAsync(clear)).IsSuccess.ShouldBeTrue();
        sut.GetStatus().ShouldBe(current);
    }

    private static ServiceProvider Host(TimeProvider clock, IMetricsStorageProvider provider,
        Func<DateTimeOffset, IReadOnlyList<MetricsStorageObservation>> capture, Action reset = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(clock);
        services.AddMetricsStorage().WithProvider(_ => provider);
        var host = services.BuildServiceProvider();
        host.GetRequiredService<MetricsStorageSourceRegistry>().Register(new MetricsStorageSource("writer", capture, _ => { }, reset ?? (() => { })));
        return host;
    }

    private static Task<Result<MetricsStorageState>> Opened(long generation = 1) =>
        Task.FromResult(Result<MetricsStorageState>.Success(new MetricsStorageState { Generation = generation, LeaseExpiresAt = 60_000 }));

    private static Task<Result<MetricsStorageWriteResult>> Written() =>
        Task.FromResult(Result<MetricsStorageWriteResult>.Success(new MetricsStorageWriteResult(1, 0, 0, 0)));
}
