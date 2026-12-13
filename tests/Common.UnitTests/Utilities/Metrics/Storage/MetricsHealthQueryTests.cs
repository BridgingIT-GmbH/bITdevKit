// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities.MetricsStorage;

using BridgingIT.DevKit.Tests.Metrics;
using NSubstitute;

/// <summary>Checks state-only queries against real state rows and counted provider calls.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~MetricsHealthQueryTests</code></example>
public sealed class MetricsHealthQueryTests
{
    /// <summary>A shared resource page costs one read regardless of the number of owners, and calls during pause use the cache.</summary>
    /// <example><code>await tests.Read_CoalescesAndHonorsPause(3);</code></example>
    [Theory]
    [InlineData(1)]
    [InlineData(12)]
    public async Task Read_CoalescesAndHonorsPause(int count)
    {
        var clock = new MetricsTestTimeProvider();
        var options = new MetricsStorageOptions();
        var control = new MetricsControl(new(), options, clock);
        var store = new InMemoryMetricsStorageProvider(options, clock);
        var node = new NodeIdentityProvider().GetCurrent();
        var run = (await store.OpenAsync(new(node.RunId, node, Guid.NewGuid()))).Value;
        var protocol = new MetricsStorageProtocol(store, options);
        for (var index = 0; index < count; index++)
        {
            var id = MetricsStorageIdentity.Hash("sample", index.ToString());
            (await protocol.LeaseAsync(new(node, run.Generation, run.Token, id, "blobstorage", options.ResourceLeaseDuration,
                MetricsResourceLeaseAction.Acquire, Guid.NewGuid()))).Value.Owned.ShouldBeTrue();
        }

        var provider = Count(store);
        var sut = new MetricsStorageQueryService(provider, options, control, clock);
        var selection = new MetricsViewSelection(AllNodes: true);
        var results = await Task.WhenAll(Enumerable.Range(0, 100).Select(_ => sut.ReadHealthAsync(selection)));
        results.All(x => x.IsSuccess && x.Value.Owners.Count == count + 1 && x.Value.Complete).ShouldBeTrue();
        await provider.Received(2).ReadStateAsync(MetricsStorageIdentity.GlobalStateId, Arg.Any<CancellationToken>());
        await provider.Received(2).ReadStatesAsync(Arg.Any<MetricsStateQuery>(), Arg.Any<CancellationToken>());
        await provider.Received(1).GetUtcNowAsync(Arg.Any<CancellationToken>());
        provider.ReceivedCalls().Count(call => !call.GetMethodInfo().IsSpecialName).ShouldBe(5);
        provider.ClearReceivedCalls();
        using (control.Suspend(MetricsActivity.Storage))
        {
            (await sut.ReadHealthAsync(selection)).Value.Stale.ShouldBeTrue();
            (await sut.ReadHealthAsync(new(node.NodeId))).IsSuccess.ShouldBeFalse();
            provider.ReceivedCalls().ShouldBeEmpty();
        }

        clock.Advance(options.QueryCacheDuration);
        provider.GetUtcNowAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromException<Result<long>>(new OperationCanceledException()));
        (await sut.ReadHealthAsync(selection)).Value.Stale.ShouldBeTrue();
        (await store.ClearAsync(new(node.RunId, run.Generation, Guid.NewGuid(), clock.GetUtcNow().ToUnixTimeMilliseconds(), run.Token))).IsSuccess.ShouldBeTrue();
        (await sut.ReadHealthAsync(selection)).IsSuccess.ShouldBeFalse();
        using (control.Suspend(MetricsActivity.Storage)) (await sut.ReadHealthAsync(selection)).IsSuccess.ShouldBeFalse();
    }

    /// <summary>One page cannot prove both categories. Short pages, byte limits, exact filtering and historical rows remain explicit.</summary>
    /// <example><code>await tests.Read_ValidatesSelectionAndBounds();</code></example>
    [Fact]
    public async Task Read_ValidatesSelectionAndBounds()
    {
        var clock = new MetricsTestTimeProvider();
        var store = new InMemoryMetricsStorageProvider(new(), clock);
        var node = new NodeIdentityProvider().GetCurrent() with { NodeId = "ledger" };
        for (var index = 0; index < 3; index++)
        {
            var next = index == 0 ? node : node with { RunId = Guid.NewGuid(), NodeId = index == 1 ? "ledger" : "sales" };
            (await store.OpenAsync(new(next.RunId, next, Guid.NewGuid()))).IsSuccess.ShouldBeTrue();
        }

        MetricsStorageQueryService Query(MetricsStorageOptions options) => new(store, options, new MetricsControl(new(), options, clock), clock);
        var sut = Query(new() { NodePageSize = 1 });
        var result = (await sut.ReadHealthAsync(new(node.NodeId))).Value;
        result.Owners.Count.ShouldBe(2);
        result.Owners.All(o => o.NodeId == node.NodeId && o.Report is null).ShouldBeTrue();
        (await sut.ReadHealthAsync(new("sales", node.RunId))).IsSuccess.ShouldBeFalse();
        (await sut.ReadHealthAsync(new(node.NodeId, node.RunId))).Value.Owners.ShouldHaveSingleItem();
        (await Query(new() { QueryMaxPages = 1 }).ReadHealthAsync(new(node.NodeId, node.RunId))).Value.Complete.ShouldBeFalse();
        (await Query(new() { MaximumRecordBytes = 1, ReadPageBytes = 1 }).ReadHealthAsync(new(node.NodeId))).Value.Complete.ShouldBeFalse();
        clock.Advance(TimeSpan.FromMinutes(2));
        (await sut.ReadHealthAsync(new(AllNodes: true))).Value.Owners.Count(o => !o.Active).ShouldBe(3);
    }

    /// <summary>The epoch fences in-flight queries even if a provider read finishes after local invalidation.</summary>
    /// <example><code>await tests.Read_InvalidationDiscardsResult();</code></example>
    [Fact]
    public async Task Read_InvalidationDiscardsResult()
    {
        var clock = new MetricsTestTimeProvider();
        var store = new InMemoryMetricsStorageProvider(new(), clock);
        var node = new NodeIdentityProvider().GetCurrent();
        (await store.OpenAsync(new(node.RunId, node, Guid.NewGuid()))).IsSuccess.ShouldBeTrue();
        var provider = Count(store);
        var sut = new MetricsStorageQueryService(provider, new(), new MetricsControl(new(), new(), clock), clock);
        provider.GetUtcNowAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            sut.Invalidate();
            return store.GetUtcNowAsync();
        });
        (await sut.ReadHealthAsync(new(node.NodeId))).IsSuccess.ShouldBeFalse();
    }

    private static IMetricsStorageProvider Count(IMetricsStorageProvider store)
    {
        var provider = Substitute.For<IMetricsStorageProvider>();
        provider.Capabilities.Returns(store.Capabilities);
        provider.GetUtcNowAsync(Arg.Any<CancellationToken>()).Returns(call => store.GetUtcNowAsync(call.Arg<CancellationToken>()));
        provider.ReadStateAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => store.ReadStateAsync(call.Arg<string>(), call.Arg<CancellationToken>()));
        provider.ReadStatesAsync(Arg.Any<MetricsStateQuery>(), Arg.Any<CancellationToken>())
            .Returns(call => store.ReadStatesAsync(call.Arg<MetricsStateQuery>(), call.Arg<CancellationToken>()));
        return provider;
    }
}
