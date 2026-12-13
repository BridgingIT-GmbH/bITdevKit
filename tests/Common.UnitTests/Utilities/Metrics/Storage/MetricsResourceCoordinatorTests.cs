// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities.MetricsStorage;

using System.Diagnostics.Metrics;
using BridgingIT.DevKit.Tests.Metrics;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Exercises background resource ownership without a Broadcasting dependency.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~MetricsResourceCoordinatorTests</code></example>
public sealed class MetricsResourceCoordinatorTests
{
    /// <summary>A non-owner queues coalesced work, and lease takeover suppresses the former owner's Meter callback.</summary>
    /// <example><code>await tests.NonOwnerRequest_QueuesOwnerAndTakeover_FencesExport();</code></example>
    [Fact]
    public async Task NonOwnerRequest_QueuesOwnerAndTakeover_FencesExport()
    {
        var clock = new MetricsTestTimeProvider();
        var provider = new InMemoryMetricsStorageProvider(new(), clock);
        await using var first = Host(provider, clock, "worker_a");
        await using var second = Host(provider, clock, "worker_b");
        var a = first.GetRequiredService<MetricsResourceCoordinator>();
        var b = second.GetRequiredService<MetricsResourceCoordinator>();
        var resource = MetricsStorageIdentity.Hash("catalog", "documents");
        var queued = 0;
        a.OnRequested("documentstorage", () => { queued++; return true; });
        var original = await a.AcquireAsync(resource, "documentstorage");
        original.ShouldNotBeNull();
        (await b.AcquireAsync(resource, "documentstorage")).ShouldBeNull();
        var request = await b.RequestCollectionAsync("documentstorage");
        request.IsSuccess.ShouldBeTrue();
        (await b.RequestCollectionAsync("documentstorage")).Value.ShouldBe(request.Value);
        queued.ShouldBe(0);
        clock.Advance(TimeSpan.FromSeconds(10));
        await a.RenewAsync();
        queued.ShouldBe(1);
        a.GetAuthority(resource).CollectionRequestId.ShouldBe(request.Value.RequestId);

        // Observable callbacks consult only cached authority.
        var observations = new List<double>();
        using var listener = new MeterListener();
        var name = "bdk_inventory_" + Guid.NewGuid().ToString("N");
        listener.InstrumentPublished = (instrument, owner) => { if (instrument.Name == name) owner.EnableMeasurementEvents(instrument); };

        listener.SetMeasurementEventCallback<double>((_, value, tags, _) => observations.Add(value));
        listener.Start();
        using var firstGauge = first.GetRequiredService<IMetricsService>().RegisterResourceGauge(a, name, resource, "documentstorage", () => [new(10)]);
        using var secondGauge = second.GetRequiredService<IMetricsService>().RegisterResourceGauge(b, name, resource, "documentstorage", () => [new(20)]);
        listener.RecordObservableInstruments();
        observations.ShouldBe([10d]); observations.Clear();
        first.GetRequiredService<IMetricsControl>().Disable(MetricsActivity.Collection);
        listener.RecordObservableInstruments(); observations.ShouldBeEmpty();
        clock.Advance(TimeSpan.FromSeconds(31));
        var successor = await b.AcquireAsync(resource, "documentstorage");
        successor.ShouldNotBeNull(); successor.Fence.ShouldBeGreaterThan(original.Fence);
        first.GetRequiredService<IMetricsControl>().Enable(MetricsActivity.Collection);
        listener.RecordObservableInstruments(); observations.ShouldBe([20d]);
        a.GetAuthority(resource).ShouldBeNull();
        await a.RenewAsync(); a.GetAuthority(resource).ShouldBeNull();
        queued.ShouldBe(1);
        await a.ReleaseAsync();
        b.GetAuthority(resource).Token.ShouldBe(successor.Token);
        await b.ReleaseAsync(); b.GetAuthority(resource).ShouldBeNull();
        var reacquired = await a.AcquireAsync(resource, "documentstorage");
        reacquired.ShouldNotBeNull(); reacquired.Fence.ShouldBeGreaterThan(successor.Fence);
    }

    /// <summary>A remote dashboard targets one eligible owner and retries only a refused delivery.</summary>
    /// <example><code>await tests.RequestCollectionAsync_TargetedRequest_CoalescesAndRetriesOnlyRefusedResource();</code></example>
    [Fact]
    public async Task RequestCollectionAsync_TargetedRequest_CoalescesAndRetriesOnlyRefusedResource()
    {
        // Arrange
        var clock = new MetricsTestTimeProvider();
        var provider = new InMemoryMetricsStorageProvider(new(), clock);
        await using var first = Host(provider, clock, "worker_a");
        await using var second = Host(provider, clock, "worker_b");
        var owner = first.GetRequiredService<MetricsResourceCoordinator>();
        var sut = second.GetRequiredService<MetricsResourceCoordinator>();
        var database = MetricsStorageIdentity.Hash("catalog");
        var unrelated = MetricsStorageIdentity.Hash("orders");
        var unavailable = MetricsStorageIdentity.Hash("missing");
        var attempts = new List<string>();
        owner.OnRequested("database", id => { attempts.Add(id); return attempts.Count > 1; });
        var authority = await owner.AcquireAsync(database, "database");
        (await owner.AcquireAsync(unrelated, "database")).ShouldNotBeNull();
        (await sut.CanRequestAsync("database", database)).Value.ShouldBeTrue();
        (await sut.CanRequestAsync("other", database)).Value.ShouldBeFalse();
        (await sut.CanRequestAsync("database", unavailable)).Value.ShouldBeFalse();

        // Act
        var result = await sut.RequestCollectionAsync("database", [unavailable, database, database], authority.Generation);
        var coalesced = await sut.RequestCollectionAsync("database", [database]);

        // Assert
        result.Value.AcceptedResourceIds.ShouldBe([database]);
        result.Value.RejectedResourceIds.ShouldBe([unavailable]);
        result.Value.Complete.ShouldBeFalse();
        coalesced.Value.RequestId.ShouldBe(result.Value.RequestId);
        coalesced.Value.Complete.ShouldBeTrue();
        (await sut.RequestCollectionAsync("other", [database])).IsFailure.ShouldBeTrue();
        (await sut.RequestCollectionAsync("database", [database], authority.Generation + 1)).IsFailure.ShouldBeTrue();
        (await provider.ReadStateAsync(MetricsStorageIdentity.ResourceStateId(unrelated))).Value.PendingRequestId.ShouldBeNull();
        attempts.ShouldBeEmpty();
        clock.Advance(TimeSpan.FromSeconds(10));
        await owner.RenewAsync();
        await owner.RenewAsync();
        await owner.RenewAsync();
        attempts.ShouldBe([database, database]);
        owner.GetAuthority(database).CollectionRequestId.ShouldBe(result.Value.RequestId);
        clock.Advance(TimeSpan.FromSeconds(31));
        (await sut.CanRequestAsync("database", database)).Value.ShouldBeFalse();
        (await sut.RequestCollectionAsync("database", [database])).IsFailure.ShouldBeTrue();
    }

    /// <summary>Expired requests cannot be dispatched or acknowledged by a later durable sample.</summary>
    /// <example><code>await tests.RenewAsync_ExpiredRequest_IgnoresLateAcknowledgement();</code></example>
    [Fact]
    public async Task RenewAsync_ExpiredRequest_IgnoresLateAcknowledgement()
    {
        // Arrange
        var clock = new MetricsTestTimeProvider();
        var provider = new InMemoryMetricsStorageProvider(new(), clock);
        await using var host = Host(provider, clock, "collector");
        var sut = host.GetRequiredService<MetricsResourceCoordinator>();
        var resource = MetricsStorageIdentity.Hash("catalog");
        var attempts = 0;
        sut.OnRequested("database", _ => { attempts++; return false; });
        var authority = await sut.AcquireAsync(resource, "database");
        var writer = (await host.GetRequiredService<MetricsStorageCoordinator>().GetSessionAsync()).Value;
        var protocol = new MetricsStorageProtocol(provider, new());
        var id = Guid.NewGuid();
        (await protocol.RequestCollectionAsync(new(resource, authority.Generation, id, TimeSpan.FromSeconds(11), "database"))).IsSuccess.ShouldBeTrue();
        clock.Advance(TimeSpan.FromSeconds(10));
        await sut.RenewAsync();
        attempts.ShouldBe(1);
        clock.Advance(TimeSpan.FromSeconds(1));
        var owner = MetricsOwner.ForResource(resource);
        var stream = MetricsStorageIdentity.OwnedStream(MetricsStorageIdentity.Hash("database_metrics"), owner);
        var point = MetricsStorageProviderContractTestsBase.Record(writer, clock, stream, 1) with
        {
            SourceKey = "database_metrics", Feature = "database", OwnershipKind = owner.Kind, OwnerKey = owner.Key,
            NodeId = "", NodeKey = "", RunId = Guid.Empty, ResourceId = resource, ResourceLeaseToken = authority.Token,
            ResourceLeaseFence = authority.Fence, CollectionRequestId = id
        };

        // Act
        await sut.RenewAsync();
        sut.GetAuthority(resource).CollectionRequestId.ShouldBeNull();
        var newer = await sut.RequestCollectionAsync("database", [resource]);
        var late = await provider.WriteBatchAsync(new(writer.WriterRunId, writer.Generation, [point], writer.Token));

        // Assert
        attempts.ShouldBe(1);
        newer.Value.RequestId.ShouldNotBe(id);
        late.Value.Accepted.ShouldBe(1);
        var lease = (await provider.ReadStateAsync(MetricsStorageIdentity.ResourceStateId(resource))).Value;
        lease.CompletedRequestId.ShouldBeNull();
        lease.PendingRequestId.ShouldBe(newer.Value.RequestId);
    }

    /// <summary>A lease lost during compare-exchange must be checked again before coalescing any marker.</summary>
    /// <example><code>await tests.RequestCollectionAsync_ConcurrentLeaseExpiry_RevalidatesEachAttempt();</code></example>
    [Fact]
    public async Task RequestCollectionAsync_ConcurrentLeaseExpiry_RevalidatesEachAttempt()
    {
        // Arrange
        var store = Substitute.For<IMetricsStorageStateStore>();
        var resource = MetricsStorageIdentity.Hash("orders");
        var lease = new MetricsStorageState
        {
            Id = MetricsStorageIdentity.ResourceStateId(resource), ResourceId = resource, Feature = "database",
            Kind = MetricsStorageStateKind.ResourceLease, Token = Guid.NewGuid(), Fence = 1, WriterRunId = Guid.NewGuid(), LeaseExpiresAt = 101
        };
        store.GetUtcNowAsync().Returns(Result<long>.Success(100), Result<long>.Success(101));
        store.ReadStateAsync(MetricsStorageIdentity.GlobalStateId).Returns(Result<MetricsStorageState>.Success(new()));
        store.ReadStateAsync(lease.Id).Returns(Result<MetricsStorageState>.Success(lease), Result<MetricsStorageState>.Success(
            lease with { PendingRequestId = Guid.NewGuid(), RequestExpiresAt = 102 }));
        store.CompareExchangeStateAsync(Arg.Any<MetricsStorageState>(), lease.ConcurrencyVersion).Returns(Result<bool>.Success(false));
        var sut = new MetricsStorageProtocol(store, new());

        // Act
        var result = await sut.RequestCollectionAsync(new(resource, lease.Generation, Guid.NewGuid(), TimeSpan.FromSeconds(60), "database"));

        // Assert
        result.IsFailure.ShouldBeTrue();
        await store.Received(1).CompareExchangeStateAsync(Arg.Any<MetricsStorageState>(), lease.ConcurrencyVersion);
    }

    /// <summary>Targeted eligibility and marker writes honor both local controls, including nested pauses.</summary>
    /// <example><code>await tests.RequestCollectionAsync_Paused_DoesNotAccessStore();</code></example>
    [Fact]
    public async Task RequestCollectionAsync_Paused_DoesNotAccessStore()
    {
        // Arrange
        var provider = Substitute.For<IMetricsStorageProvider>();
        await using var host = Host(provider, new MetricsTestTimeProvider(), "worker");
        var sut = host.GetRequiredService<MetricsResourceCoordinator>();
        var control = host.GetRequiredService<IMetricsControl>();
        var resource = MetricsStorageIdentity.Hash("orders");
        provider.ClearReceivedCalls();

        // Act
        using (control.Suspend(MetricsActivity.Storage))
        {
            (await sut.CanRequestAsync("database", resource)).IsFailure.ShouldBeTrue();
            (await sut.RequestCollectionAsync("database", [resource])).IsFailure.ShouldBeTrue();
        }

        using (control.Suspend(MetricsActivity.Collection))
        {
            (await sut.CanRequestAsync("database", resource)).IsFailure.ShouldBeTrue();
            (await sut.RequestCollectionAsync("database", [resource])).IsFailure.ShouldBeTrue();
        }

        // Assert
        provider.ReceivedCalls().ShouldBeEmpty();
    }

    private static ServiceProvider Host(IMetricsStorageProvider provider, TimeProvider clock, string node)
    {
        var services = new ServiceCollection();
        var identity = Substitute.For<INodeIdentityProvider>();
        identity.GetCurrent().Returns(new NodeIdentityProvider().GetCurrent() with { NodeId = node, RunId = Guid.NewGuid() });
        services.AddSingleton(identity); services.AddSingleton(clock);
        MetricsServiceCollectionExtensions.AddMetrics(services, _ => { }); services.AddMetricsStorage().WithProvider(_ => provider);
        return services.BuildServiceProvider();
    }
}
