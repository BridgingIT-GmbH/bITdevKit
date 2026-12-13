// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.UnitTests.Storage;

using System.Threading.Channels;
using Application.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

/// <summary>Exercises the hosted lifecycle through the same worker base used in production.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~StorageUsageWorkerSchedulingTests</code></example>
public sealed class StorageUsageWorkerSchedulingTests
{
    /// <summary>Stops unsupported-only workers before allocating a periodic timer or invoking capture.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Worker_UnsupportedAdapters_DoesNotScheduleCollection</code></example>
    [Theory]
    [InlineData(StorageUsageFeature.Documents)]
    [InlineData(StorageUsageFeature.Blobs)]
    [InlineData(StorageUsageFeature.Files)]
    public async Task Worker_UnsupportedAdapters_DoesNotScheduleCollection(StorageUsageFeature feature)
    {
        var clock = new RecordingUsageClock();
        var provider = Substitute.For<IStorageUsageProvider>();
        provider.DescribeAsync(Arg.Any<CancellationToken>()).Returns(Result<StorageUsageProviderDescriptor>.Success(new()
        {
            Feature = feature, PhysicalStoreKey = "unsupported", Capabilities = StorageUsageCapabilities.Unsupported
        }));
        var collection = new ServiceCollection();
        collection.AddSingleton<TimeProvider>(clock);
        collection.AddSingleton(provider);
        collection.AddDocumentStorage();
        collection.AddBlobStorage();
        collection.AddFileStorage();
        using var services = collection.BuildServiceProvider();
        using var sut = CreateWorker(services, feature, Substitute.For<IHostApplicationLifetime>(), clock);

        await sut.StartAsync(CancellationToken.None);
        await sut.ExecuteTask.WaitAsync(TimeSpan.FromSeconds(5));

        sut.GetStatus().Lifecycle.ShouldBe(BackgroundWorkerLifecycle.Disabled);
        clock.TimerCount.ShouldBe(0);
        var group = services.GetRequiredService<MetricsHealthRegistry>().Snapshot().Groups.ShouldHaveSingleItem();
        group.Key.ResourceId.ShouldBeNull();
        group.State.ShouldBe(MetricsHealthState.Unavailable);
        group.LastAttemptAtUtc.ShouldBeNull();
        services.GetRequiredService<IStorageUsageSnapshotService>().GetSnapshot(feature).State.ShouldBe(StorageUsageState.Unsupported);
        await provider.DidNotReceive().CaptureAsync(Arg.Any<StorageUsageCollectionOptions>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Waits for host startup and the configured delay, then waits a full interval after each attempt.</summary>
    /// <example><code>await suite.Worker_HostStartupAndCompletedCycles_RespectConfiguredSchedule();</code></example>
    [Theory]
    [InlineData(StorageUsageFeature.Documents)]
    [InlineData(StorageUsageFeature.Blobs)]
    [InlineData(StorageUsageFeature.Files)]
    public async Task Worker_HostStartupAndCompletedCycles_RespectConfiguredSchedule(StorageUsageFeature feature)
    {
        var clock = new RecordingUsageClock();
        using var started = new CancellationTokenSource();
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStarted.Returns(started.Token);
        var calls = 0;
        var provider = Substitute.For<IStorageUsageProvider>();
        var descriptor = new StorageUsageProviderDescriptor { Feature = feature, DatabaseKey = "database", PhysicalStoreKey = "documents", Capabilities = new() { SupportsItemCount = true } };

        provider.DescribeAsync(Arg.Any<CancellationToken>()).Returns(Result<StorageUsageProviderDescriptor>.Success(descriptor));
        provider.CaptureAsync(Arg.Any<StorageUsageCollectionOptions>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            Interlocked.Increment(ref calls);
            return Result<StorageUsageCapture>.Success(new() { Descriptor = descriptor, ItemCount = new() { Value = calls == 1 ? 0 : 1, CapturedAt = clock.GetUtcNow() } });
        });
        var collection = new ServiceCollection();
        collection.AddSingleton<TimeProvider>(clock);
        collection.AddSingleton(provider);
        collection.AddDocumentStorage(options => options.UsageCollection.StartupJitter = TimeSpan.Zero);
        collection.AddBlobStorage(options => options.UsageCollection.StartupJitter = TimeSpan.FromSeconds(5));
        collection.AddFileStorage().WithUsageCollection(usage => usage.StartupJitter(TimeSpan.Zero));
        using var services = collection.BuildServiceProvider();
        using var sut = CreateWorker(services, feature, lifetime, clock);
        MetricsGroupHealth Group() => services.GetRequiredService<MetricsHealthRegistry>().Snapshot().Groups.ShouldHaveSingleItem();
        await sut.StartAsync(CancellationToken.None);
        try
        {
            clock.Advance(TimeSpan.FromDays(1));
            calls.ShouldBe(0);
            started.Cancel();
            var minimum = TimeSpan.FromSeconds(30);
            var maximum = feature == StorageUsageFeature.Blobs ? TimeSpan.FromSeconds(35) : minimum;
            var startup = await clock.WaitForTimerAsync(minimum, maximum);
            // Task.Delay rounds to a millisecond. Compare the health deadline to the actual jittered timer.
            (Group().EligibleAtUtc - clock.GetUtcNow() - startup).Duration().ShouldBeLessThan(TimeSpan.FromMilliseconds(1));
            Group().LastAttemptAtUtc.ShouldBeNull();
            clock.Advance(startup - TimeSpan.FromSeconds(1));
            calls.ShouldBe(0);
            clock.Advance(TimeSpan.FromSeconds(1));
            await clock.WaitForTimerAsync(TimeSpan.FromSeconds(30));
            calls.ShouldBe(1);
            Group().State.ShouldBe(MetricsHealthState.Healthy);
            Group().LastSuccessAtUtc.ShouldBe(clock.GetUtcNow());
            var due = Group().NextDueAtUtc;
            due.ShouldBe(clock.GetUtcNow().AddSeconds(30));
            clock.Advance(TimeSpan.FromSeconds(5));
            await services.GetRequiredService<StorageUsageCollectionCoordinator>().CollectAsync(feature, new());
            Group().LastSuccessAtUtc.ShouldBe(clock.GetUtcNow());
            Group().NextDueAtUtc.ShouldBe(due);
            clock.Advance(TimeSpan.FromSeconds(25));
            await clock.WaitForTimerAsync(TimeSpan.FromSeconds(30));
            calls.ShouldBe(3);
            Group().State.ShouldBe(MetricsHealthState.Healthy);
        }
        finally { await sut.StopAsync(CancellationToken.None); }
    }

    /// <summary>A provisional lease cannot report for a resolved identity or accept a delayed result after takeover.</summary>
    /// <example><code>await tests.Collect_AliasAndLostLease_ReportOnlyTheCurrentOwner();</code></example>
    [Fact]
    public async Task Collect_AliasAndLostLease_ReportOnlyTheCurrentOwner()
    {
        var clock = new FakeTimeProvider();
        var feature = StorageUsageFeature.Documents;
        var provider = Substitute.For<IStorageUsageProvider>();
        var raw = new StorageUsageProviderDescriptor
        {
            Feature = feature, DatabaseKey = "db", PhysicalStoreKey = "alias", Capabilities = new() { SupportsItemCount = true }
        };
        var resolved = raw with { PhysicalStoreKey = "resolved", IsPhysicalIdentityResolved = true };
        var result = Result<StorageUsageCapture>.Success(new()
        {
            Descriptor = resolved, ItemCount = new() { Value = 0, CapturedAt = clock.GetUtcNow() }, ReasonCode = "catalog-only"
        });
        provider.DescribeAsync(Arg.Any<CancellationToken>()).Returns(Result<StorageUsageProviderDescriptor>.Success(raw));
        provider.CaptureAsync(Arg.Any<StorageUsageCollectionOptions>(), Arg.Any<CancellationToken>()).Returns(result);
        var registrations = new ServiceCollection().AddSingleton<TimeProvider>(clock).AddSingleton(provider).AddSingleton(provider);
        registrations.AddDocumentStorage();
        using var services = registrations.BuildServiceProvider();
        var sut = services.GetRequiredService<StorageUsageCollectionCoordinator>();
        var health = services.GetRequiredService<MetricsHealthRegistry>();
        var leases = services.GetRequiredService<MetricsResourceCoordinator>();
        MetricsGroupHealth Group() => health.Snapshot().Groups.ShouldHaveSingleItem();
        await sut.PrepareAsync(feature);
        var old = Group().Key.ResourceId;
        await sut.CollectAsync(feature, new());
        var current = Group().Key.ResourceId;
        current.ShouldBe(MetricsStorageIdentity.Hash("documentstorage", "resolved"));
        current.ShouldNotBe(old);
        Group().LastSuccessAtUtc.ShouldBeNull();
        leases.GetAuthority(old).ShouldBeNull();
        await sut.CollectAsync(feature, new());
        Group().State.ShouldBe(MetricsHealthState.Healthy);
        var lastGood = Group().LastSuccessAtUtc;
        await provider.Received(2).CaptureAsync(Arg.Any<StorageUsageCollectionOptions>(), Arg.Any<CancellationToken>());

        var release = new TaskCompletionSource<Result<StorageUsageCapture>>(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.CaptureAsync(Arg.Any<StorageUsageCollectionOptions>(), Arg.Any<CancellationToken>()).Returns(release.Task);
        var running = sut.CollectAsync(feature, new());
        await sut.CollectAsync(feature, new());
        Group().Reason.ShouldBe("busy");
        Group().State.ShouldBe(MetricsHealthState.Degraded);
        clock.Advance(leases.GetAuthority(current).ValidFor);
        release.SetResult(Result<StorageUsageCapture>.Success(new()
        {
            Descriptor = resolved, ItemCount = new() { Value = 3, CapturedAt = clock.GetUtcNow() }
        }));
        await running;

        Group().State.ShouldBe(MetricsHealthState.Inactive);
        Group().LastSuccessAtUtc.ShouldBe(lastGood);
        services.GetRequiredService<IStorageUsageSnapshotService>().GetSnapshot(feature).Totals.ItemCount.Value.ShouldBe(0);
    }

    /// <summary>Missing descriptions and failed captures use bounded diagnostics and retain the last real measurement.</summary>
    /// <example><code>await tests.Collect_TransientFailures_KeepTheOriginalSuccessTime();</code></example>
    [Fact]
    public async Task Collect_TransientFailures_KeepTheOriginalSuccessTime()
    {
        var clock = new FakeTimeProvider();
        var feature = StorageUsageFeature.Blobs;
        var provider = Substitute.For<IStorageUsageProvider>();
        var descriptor = new StorageUsageProviderDescriptor
        {
            Feature = feature, DatabaseKey = "db", PhysicalStoreKey = "archive", Capabilities = new() { SupportsItemCount = true }
        };
        var failed = Result<StorageUsageProviderDescriptor>.Failure("private provider details");
        var success = Result<StorageUsageProviderDescriptor>.Success(descriptor);
        provider.DescribeAsync(Arg.Any<CancellationToken>()).Returns(failed, success, failed, success);
        var first = clock.GetUtcNow();
        provider.CaptureAsync(Arg.Any<StorageUsageCollectionOptions>(), Arg.Any<CancellationToken>()).Returns(
            _ => Result<StorageUsageCapture>.Success(new() { Descriptor = descriptor, ItemCount = new() { Value = 2, CapturedAt = first } }),
            _ => throw new OperationCanceledException(),
            _ => Result<StorageUsageCapture>.Failure("private capture error"));
        var registrations = new ServiceCollection().AddSingleton<TimeProvider>(clock).AddSingleton(provider);
        registrations.AddBlobStorage();
        using var services = registrations.BuildServiceProvider();
        var sut = services.GetRequiredService<StorageUsageCollectionCoordinator>();
        MetricsGroupHealth Group() => services.GetRequiredService<MetricsHealthRegistry>().Snapshot().Groups.ShouldHaveSingleItem();

        await sut.PrepareAsync(feature);
        Group().State.ShouldBe(MetricsHealthState.Unavailable);
        Group().Reason.ShouldBe("identity-unresolved");
        await sut.CollectAsync(feature, new());
        Group().State.ShouldBe(MetricsHealthState.Healthy);
        foreach (var reason in new[] { "description-unavailable", "timeout", "read-failed" })
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await sut.CollectAsync(feature, new());
            Group().State.ShouldBe(MetricsHealthState.Degraded);
            Group().Reason.ShouldBe(reason);
            Group().LastSuccessAtUtc.ShouldBe(first);
        }
    }

    private static StorageUsageCollectionBackgroundService CreateWorker(IServiceProvider services, StorageUsageFeature feature,
        IHostApplicationLifetime lifetime, TimeProvider clock)
    {
        var coordinator = services.GetRequiredService<StorageUsageCollectionCoordinator>();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        return feature switch
        {
            StorageUsageFeature.Files => new FileStorageUsageCollectionService(services.GetRequiredService<FileStorageOptions>(), coordinator, scopes, lifetime, NullLogger<FileStorageUsageCollectionService>.Instance, clock),
            StorageUsageFeature.Blobs => new BlobStorageUsageCollectionService(services.GetRequiredService<BlobStorageOptions>(), coordinator, scopes, lifetime, NullLogger<BlobStorageUsageCollectionService>.Instance, clock),
            _ => new DocumentStorageUsageCollectionService(services.GetRequiredService<DocumentStorageOptions>(), coordinator, scopes, lifetime, NullLogger<DocumentStorageUsageCollectionService>.Instance, clock)
        };
    }

    /// <summary>Observes timer admission without real scheduling sleeps.</summary>
    /// <example><code>clock.Advance(TimeSpan.FromSeconds(30));</code></example>
    public sealed class RecordingUsageClock : TimeProvider
    {
        private readonly FakeTimeProvider clock = new();
        private readonly Channel<TimeSpan> timers = Channel.CreateUnbounded<TimeSpan>();
        private int timerCount;

        /// <summary>Gets the number of timers admitted by the worker.</summary>
        /// <example><code>clock.TimerCount.ShouldBe(0);</code></example>
        public int TimerCount => this.timerCount;

        /// <inheritdoc />
        public override DateTimeOffset GetUtcNow() => this.clock.GetUtcNow();

        /// <inheritdoc />
        public override long GetTimestamp() => this.clock.GetTimestamp();

        /// <inheritdoc />
        public override long TimestampFrequency => this.clock.TimestampFrequency;

        /// <inheritdoc />
        public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = this.clock.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref this.timerCount);
            this.timers.Writer.TryWrite(dueTime);
            return timer;
        }

        /// <summary>Advances the controlled clock.</summary>
        /// <example><code>clock.Advance(TimeSpan.FromSeconds(30));</code></example>
        public void Advance(TimeSpan value) => this.clock.Advance(value);

        /// <summary>Waits for the worker to register a timer with the requested delay.</summary>
        /// <example><code>await clock.WaitForTimerAsync(TimeSpan.FromSeconds(30));</code></example>
        public async Task<TimeSpan> WaitForTimerAsync(TimeSpan due, TimeSpan? maximum = null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                var delay = await this.timers.Reader.ReadAsync(timeout.Token);
                if (delay >= due && delay <= (maximum ?? due)) return delay;
            }
        }
    }
}
