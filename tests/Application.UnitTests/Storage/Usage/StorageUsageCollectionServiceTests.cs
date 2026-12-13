// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.UnitTests.Storage;

using Application.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Verifies database gates and provider failure isolation during collection.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~StorageUsageCollectionServiceTests</code></example>
public sealed class StorageUsageCollectionServiceTests
{
    /// <summary>A collection pause avoids provider work and asynchronous suspension drains an existing measurement.</summary>
    /// <example><code>await tests.CollectAsync_RuntimePause_SkipsProviderAndDrainsActiveWork();</code></example>
    [Fact]
    public async Task CollectAsync_RuntimePause_SkipsProviderAndDrainsActiveWork()
    {
        var clock = new FakeTimeProvider();
        using var services = new ServiceCollection().AddSingleton<TimeProvider>(clock).AddDocumentStorage().Services.BuildServiceProvider();
        var cache = services.GetRequiredService<StorageUsageSnapshotService>();
        var control = new MetricsControl(new(), new(), clock);
        var provider = Substitute.For<IStorageUsageProvider>();
        var descriptor = new StorageUsageProviderDescriptor { Feature = StorageUsageFeature.Documents, DatabaseKey = "database", PhysicalStoreKey = "store", Capabilities = new() { SupportsItemCount = true } };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.DescribeAsync(Arg.Any<CancellationToken>()).Returns(Result<StorageUsageProviderDescriptor>.Success(descriptor));
        provider.CaptureAsync(Arg.Any<StorageUsageCollectionOptions>(), Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            entered.TrySetResult();
            await release.Task;
            return Result<StorageUsageCapture>.Success(new() { Descriptor = descriptor, ItemCount = new() { Value = 100, CapturedAt = clock.GetUtcNow() } });
        });
        var sut = new StorageUsageCollectionCoordinator([provider], cache, clock, NullLogger<StorageUsageCollectionCoordinator>.Instance, services.GetRequiredService<StorageUsageMetricsPublisher>(), control: control);
        control.Disable(MetricsActivity.Collection);

        (await sut.PrepareAsync(StorageUsageFeature.Documents)).ShouldBeTrue();
        await sut.CollectAsync(StorageUsageFeature.Documents, new());
        await provider.DidNotReceive().DescribeAsync(Arg.Any<CancellationToken>());
        await provider.DidNotReceive().CaptureAsync(Arg.Any<StorageUsageCollectionOptions>(), Arg.Any<CancellationToken>());
        control.Enable(MetricsActivity.Collection);
        var running = sut.CollectAsync(StorageUsageFeature.Documents, new());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var pauseTask = control.SuspendAsync(MetricsActivity.Collection).AsTask();
        pauseTask.IsCompleted.ShouldBeFalse();
        release.TrySetResult();
        await running;
        using var pause = await pauseTask.WaitAsync(TimeSpan.FromSeconds(5));
        await sut.CollectAsync(StorageUsageFeature.Documents, new());

        await provider.Received(1).CaptureAsync(Arg.Any<StorageUsageCollectionOptions>(), Arg.Any<CancellationToken>());
        cache.GetSnapshot(StorageUsageFeature.Documents).Totals.ItemCount.Value.ShouldBe(100);
    }

    /// <summary>Keeps one source and history when a partial identity resolves and later descriptions fail.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~CollectAsync_ResolvedIdentity_RetiresProvisionalSourceAndPreservesHistory</code></example>
    [Fact]
    public async Task CollectAsync_ResolvedIdentity_RetiresProvisionalSourceAndPreservesHistory()
    {
        var clock = new FakeTimeProvider();
        using var services = new ServiceCollection().AddSingleton<TimeProvider>(clock).AddDocumentStorage().Services.BuildServiceProvider();
        var cache = services.GetRequiredService<StorageUsageSnapshotService>();
        var provider = Substitute.For<IStorageUsageProvider>();
        var raw = new StorageUsageProviderDescriptor { Feature = StorageUsageFeature.Documents, DatabaseKey = "database", PhysicalStoreKey = "provisional", Capabilities = new() { SupportsItemCount = true }, Bindings = [new() { ClientId = "archive" }] };
        var resolved = raw with { PhysicalStoreKey = "resolved", IsPhysicalIdentityResolved = true };
        provider.DescribeAsync(Arg.Any<CancellationToken>()).Returns(Result<StorageUsageProviderDescriptor>.Success(raw));
        provider.CaptureAsync(Arg.Any<StorageUsageCollectionOptions>(), Arg.Any<CancellationToken>()).Returns(_ => Result<StorageUsageCapture>.Success(new()
        {
            Descriptor = raw, ItemCount = new() { Value = 100, CapturedAt = clock.GetUtcNow() }
        }), _ => Result<StorageUsageCapture>.Success(new()
        {
            Descriptor = resolved, ItemCount = new() { Value = 120, CapturedAt = clock.GetUtcNow() }
        }));
        var sut = new StorageUsageCollectionCoordinator([provider], cache, clock, NullLogger<StorageUsageCollectionCoordinator>.Instance, services.GetRequiredService<StorageUsageMetricsPublisher>());

        await sut.CollectAsync(StorageUsageFeature.Documents, new());
        clock.Advance(TimeSpan.FromMinutes(5));
        await sut.CollectAsync(StorageUsageFeature.Documents, new());
        clock.Advance(TimeSpan.FromMinutes(5));
        provider.DescribeAsync(Arg.Any<CancellationToken>()).Returns<Task<Result<StorageUsageProviderDescriptor>>>(_ => throw new InvalidOperationException());
        await sut.CollectAsync(StorageUsageFeature.Documents, new());

        var snapshot = cache.GetSnapshot(StorageUsageFeature.Documents);
        snapshot.Sources.ShouldHaveSingleItem().PhysicalStoreKey.ShouldBe("resolved");
        snapshot.Totals.ItemCount.Value.ShouldBe(120);
        snapshot.Totals.ItemCount.IsStale.ShouldBeTrue();
        cache.GetSnapshot(StorageUsageFeature.Documents, "archive").Totals.ItemCount.Value.ShouldBe(120);
        cache.GetHistory(new() { Feature = StorageUsageFeature.Documents }).Select(point => point.ItemCount.Value).ShouldBe([100d, 120d, 120d]);
        await provider.Received(2).CaptureAsync(Arg.Any<StorageUsageCollectionOptions>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Verifies collect async aliases and busy database captures once without queueing.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~CollectAsync_AliasesAndBusyDatabase_CapturesOnceWithoutQueueing</code></example>
    [Fact]
    public async Task CollectAsync_AliasesAndBusyDatabase_CapturesOnceWithoutQueueing()
    {
        var clock = new FakeTimeProvider();
        using var services = new ServiceCollection().AddSingleton<TimeProvider>(clock).AddDocumentStorage().Services.BuildServiceProvider();
        var cache = services.GetRequiredService<StorageUsageSnapshotService>();
        var provider = Substitute.For<IStorageUsageProvider>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var descriptor = new StorageUsageProviderDescriptor { Feature = StorageUsageFeature.Documents, DatabaseKey = "same-database", PhysicalStoreKey = "same-store", Capabilities = new() { SupportsItemCount = true } };
        provider.DescribeAsync(Arg.Any<CancellationToken>()).Returns(Result<StorageUsageProviderDescriptor>.Success(descriptor));
        provider.CaptureAsync(Arg.Any<StorageUsageCollectionOptions>(), Arg.Any<CancellationToken>()).Returns(async _ => { entered.TrySetResult(); await release.Task; return Result<StorageUsageCapture>.Success(new() { Descriptor = descriptor, ItemCount = new() { Value = 100, CapturedAt = clock.GetUtcNow() } }); });
        var sut = new StorageUsageCollectionCoordinator([provider, provider], cache, clock, NullLogger<StorageUsageCollectionCoordinator>.Instance, services.GetRequiredService<StorageUsageMetricsPublisher>());
        var running = sut.CollectAsync(StorageUsageFeature.Documents, new());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await sut.CollectAsync(StorageUsageFeature.Documents, new());
        await provider.Received(1).CaptureAsync(Arg.Any<StorageUsageCollectionOptions>(), Arg.Any<CancellationToken>());
        release.TrySetResult();
        await running;
        cache.GetSnapshot(StorageUsageFeature.Documents).Totals.ItemCount.Value.ShouldBe(100);
    }

    /// <summary>Verifies collect async failing provider does not fault other stores.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~CollectAsync_FailingProvider_DoesNotFaultOtherStores</code></example>
    [Fact]
    public async Task CollectAsync_FailingProvider_DoesNotFaultOtherStores()
    {
        var clock = new FakeTimeProvider();
        using var services = new ServiceCollection().AddSingleton<TimeProvider>(clock).AddDocumentStorage().Services.BuildServiceProvider();
        var cache = services.GetRequiredService<StorageUsageSnapshotService>();
        var provider = Substitute.For<IStorageUsageProvider>();
        provider.DescribeAsync(Arg.Any<CancellationToken>()).Returns(Result<StorageUsageProviderDescriptor>.Success(new() { Feature = StorageUsageFeature.Documents, DatabaseKey = "db", PhysicalStoreKey = "store", Capabilities = new() { SupportsItemCount = true } }));
        provider.CaptureAsync(Arg.Any<StorageUsageCollectionOptions>(), Arg.Any<CancellationToken>()).Returns<Task<Result<StorageUsageCapture>>>(_ => throw new InvalidOperationException("private connection detail"));
        var sut = new StorageUsageCollectionCoordinator([provider], cache, clock, NullLogger<StorageUsageCollectionCoordinator>.Instance, services.GetRequiredService<StorageUsageMetricsPublisher>());
        await sut.CollectAsync(StorageUsageFeature.Documents, new());
        var view = cache.GetSnapshot(StorageUsageFeature.Documents);
        view.Totals.ItemCount.Value.ShouldBeNull();
        view.ReasonCode.ShouldBe("capture-failed");
    }
}
