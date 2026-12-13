// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities.MetricsStorage;

using BridgingIT.DevKit.Tests.Metrics;

/// <summary>Verifies bounded discovery and exact shared history reads against indexed memory storage.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~DatabaseMetricsQueryTests</code></example>
public sealed class DatabaseMetricsQueryTests
{
    private const string Source = "database_metrics";
    private const string Feature = "database";
    private static readonly string[] ResourceNames = ["catalog", "orders", "billing", "east", "west"];
    private readonly MetricsTestTimeProvider clock = new();
    private readonly MetricsStorageOptions options = new() { ReadPageSize = 2, NodePageSize = 2, QueryMaxSeries = 2 };
    private readonly string[] ids = ResourceNames.Select(name => MetricsStorageIdentity.Hash(Feature, name)).ToArray();

    /// <summary>Discovers all five resources independently of histories and seeks only the two selected streams.</summary>
    /// <example><code>await tests.ReadAsync_DatabaseAndParent_SeeksOnlyExactSharedStreams();</code></example>
    [Fact]
    public async Task ReadAsync_DatabaseAndParent_SeeksOnlyExactSharedStreams()
    {
        // Arrange
        var (provider, _) = await this.SeedAsync();
        var spy = Observe(provider);
        var sut = this.Queries(spy);
        var catalog = new List<string>();
        string cursor = null;
        do
        {
            var page = (await sut.ReadResourcesAsync(Source, Feature, cursor)).Value;
            page.Complete.ShouldBeTrue();
            page.Capabilities.ShouldBe(provider.Capabilities);
            page.Resources.Count.ShouldBeInRange(1, 2);
            page.Resources.ShouldAllBe(row => row.Active == true);
            catalog.AddRange(page.Resources.Select(row => row.Checkpoint.ResourceId));
            cursor = page.Cursor;
            page.HasMore.ShouldBe(cursor is not null);
        }
        while (cursor is not null);
        catalog.Order().ShouldBe(this.ids.Order());
        await spy.DidNotReceiveWithAnyArgs().ReadHistoryAsync(default);
        spy.ClearReceivedCalls();
        var targets = new[] { this.ids[0], this.ids[3] };
        var query = new MetricsStorageReadQuery(new("remote", Guid.NewGuid()), [Source], [Source], ResourceIds: [.. targets, targets[0]]);

        // Act
        var result = (await sut.ReadAsync(query)).Value;
        var repeated = await sut.ReadAsync(query with { ResourceIds = targets.Reverse().ToArray() });

        // Assert
        repeated.Value.ShouldBeSameAs(result);
        result.Checkpoints.Select(point => point.ResourceId).ShouldBe(targets.Order(StringComparer.Ordinal));
        result.History.Select(point => point.ResourceId).Order().ShouldBe(targets.Order());
        result.History.ShouldAllBe(point => point.CollectedByNodeId == "collector");
        await spy.ReceivedWithAnyArgs(2).ReadCheckpointsAsync(default);
        await spy.ReceivedWithAnyArgs(2).ReadHistoryAsync(default);
        foreach (var target in targets)
        {
            var stream = Stream(target);
            await spy.Received(1).ReadCheckpointsAsync(Arg.Is<MetricsCheckpointQuery>(q => q.ResourceId == target
                && q.OwnershipKind == MetricsOwnershipKind.SharedResource && q.NodeId == null && q.RunId == null), Arg.Any<CancellationToken>());
            await spy.Received(1).ReadHistoryAsync(Arg.Is<MetricsHistoryQuery>(q => q.StreamKey == stream), Arg.Any<CancellationToken>());
        }
    }

    /// <summary>Distinguishes empty, omitted and disjoint filters, including while storage is paused.</summary>
    /// <example><code>await tests.ReadAsync_DifferentSelections_SeparatesCachesAndHonorsPause();</code></example>
    [Fact]
    public async Task ReadAsync_DifferentSelections_SeparatesCachesAndHonorsPause()
    {
        // Arrange
        var (provider, _) = await this.SeedAsync();
        var spy = Observe(provider);
        var control = new MetricsControl(new(), this.options, this.clock);
        var sut = this.Queries(spy, control);
        var query = new MetricsStorageReadQuery(new(AllNodes: true), [Source]);
        (await sut.ReadAsync(query with { ResourceIds = [] })).Value.Checkpoints.ShouldBeEmpty();
        await spy.DidNotReceiveWithAnyArgs().ReadCheckpointsAsync(default);
        (await sut.ReadAsync(query)).Value.Checkpoints.Count.ShouldBe(6);
        (await sut.ReadAsync(query with { ResourceIds = [this.ids[0]] })).Value.Checkpoints.Single().ResourceId.ShouldBe(this.ids[0]);
        (await sut.ReadAsync(query with { ResourceIds = [this.ids[1]] })).Value.Checkpoints.Single().ResourceId.ShouldBe(this.ids[1]);
        var first = (await sut.ReadResourcesAsync(Source, Feature)).Value;
        spy.ClearReceivedCalls();

        // Act
        using var pause = control.Suspend(MetricsActivity.Storage);
        this.clock.Advance(TimeSpan.FromMinutes(1));

        // Assert
        (await sut.ReadResourcesAsync(Source, Feature)).Value.Stale.ShouldBeTrue();
        (await sut.ReadResourcesAsync(Source, Feature, first.Cursor)).IsFailure.ShouldBeTrue();
        (await sut.ReadAsync(query with { ResourceIds = [this.ids[0]] })).Value.Stale.ShouldBeTrue();
        (await sut.ReadAsync(query with { ResourceIds = [this.ids[2]] })).IsFailure.ShouldBeTrue();
        sut.Invalidate();
        (await sut.ReadResourcesAsync(Source, Feature)).IsFailure.ShouldBeTrue();
        (await sut.ReadAsync(query)).IsFailure.ShouldBeTrue();
        spy.ReceivedCalls().ShouldBeEmpty();
    }

    /// <summary>Rejects invalid keys, excessive series and cursors reused across feature, source or generation.</summary>
    /// <example><code>await tests.ReadResourcesAsync_InvalidOrStaleSelection_RejectsContinuation();</code></example>
    [Fact]
    public async Task ReadResourcesAsync_InvalidOrStaleSelection_RejectsContinuation()
    {
        // Arrange
        var (provider, writer) = await this.SeedAsync();
        var sut = this.Queries(provider);
        var query = new MetricsStorageReadQuery(new(AllNodes: true), [Source]);
        var cursor = (await sut.ReadResourcesAsync(Source, Feature)).Value.Cursor;
        (await sut.ReadAsync(query with { ResourceIds = ["not-an-id"] })).IsFailure.ShouldBeTrue();
        (await sut.ReadAsync(query with { ResourceIds = this.ids })).IsFailure.ShouldBeTrue();
        (await sut.ReadResourcesAsync(Source, Feature, "malformed")).IsFailure.ShouldBeTrue();
        (await sut.ReadResourcesAsync(Source, "other", cursor)).IsFailure.ShouldBeTrue();
        (await sut.ReadResourcesAsync("other_metrics", Feature, cursor)).IsFailure.ShouldBeTrue();

        // Act
        var cleared = await provider.ClearAsync(new(writer.WriterRunId, writer.Generation, Guid.NewGuid(), this.clock.GetUtcNow().ToUnixTimeMilliseconds(), writer.Token));
        sut.Invalidate();

        // Assert
        cleared.IsSuccess.ShouldBeTrue();
        (await sut.ReadResourcesAsync(Source, Feature, cursor)).IsFailure.ShouldBeTrue();
        (await sut.ReadResourcesAsync(Source, Feature)).Value.Resources.ShouldBeEmpty();
        (await sut.ReadAsync(query with { ResourceIds = [this.ids[0]] })).Value.Checkpoints.ShouldBeEmpty();
    }

    /// <summary>Preserves unknown eligibility and exact continuations when page and byte budgets run out.</summary>
    /// <example><code>await tests.ReadResourcesAsync_BoundedBudget_LeavesUnverifiedActivityUnknown();</code></example>
    [Fact]
    public async Task ReadResourcesAsync_BoundedBudget_LeavesUnverifiedActivityUnknown()
    {
        // Arrange
        var (provider, _) = await this.SeedAsync();
        var options = new MetricsStorageOptions { ReadPageSize = 2, QueryMaxPages = 1 };
        var sut = new MetricsStorageQueryService(provider, options, new MetricsControl(new(), options, this.clock), this.clock);
        var selection = new MetricsStorageReadQuery(new(AllNodes: true), [Source], ResourceIds: this.ids[..2]);

        // Act
        var catalog = (await sut.ReadResourcesAsync(Source, Feature)).Value;
        var first = (await sut.ReadAsync(selection)).Value;
        var next = (await sut.ReadAsync(selection with { CheckpointsAfter = first.CheckpointsAfter })).Value;

        // Assert
        catalog.Complete.ShouldBeFalse();
        catalog.HasMore.ShouldBeTrue();
        catalog.Resources.ShouldAllBe(row => row.Active == null);
        first.Complete.ShouldBeFalse();
        first.Pages.ShouldBe(1);
        next.Complete.ShouldBeTrue();
        first.Checkpoints.Single().ResourceId.ShouldNotBe(next.Checkpoints.Single().ResourceId);
        var tiny = new MetricsStorageOptions { ReadPageSize = 2, QueryCacheBytes = MetricsStorageRecord.HeaderBytes + 100 };
        var limited = new MetricsStorageQueryService(provider, tiny, new MetricsControl(new(), tiny, this.clock), this.clock);
        var partial = (await limited.ReadResourcesAsync(Source, Feature)).Value;
        partial.Complete.ShouldBeFalse();
        partial.Resources.Single().Active.ShouldBeNull();
        var resumed = (await limited.ReadResourcesAsync(Source, Feature, partial.Cursor)).Value;
        resumed.Resources.Single().Checkpoint.ResourceId.ShouldNotBe(partial.Resources.Single().Checkpoint.ResourceId);
    }

    /// <summary>Uses the store clock for eligibility and retention even when the dashboard clock is ahead.</summary>
    /// <example><code>await tests.ReadResourcesAsync_ExpiredLease_RetainsInactiveHistoryUntilExpiry();</code></example>
    [Fact]
    public async Task ReadResourcesAsync_ExpiredLease_RetainsInactiveHistoryUntilExpiry()
    {
        // Arrange
        var (provider, _) = await this.SeedAsync();
        var ahead = new MetricsTestTimeProvider();
        ahead.Advance(TimeSpan.FromDays(10));
        var sut = new MetricsStorageQueryService(provider, this.options, new MetricsControl(new(), this.options, ahead), ahead);
        var initial = (await sut.ReadResourcesAsync(Source, Feature)).Value.Resources.First();
        initial.Active.ShouldBe(true);
        var selection = new MetricsStorageReadQuery(new(AllNodes: true), [Source], [Source], ResourceIds: [initial.Checkpoint.ResourceId]);

        // Act
        this.clock.Advance(TimeSpan.FromMinutes(1));
        ahead.Advance(TimeSpan.FromMinutes(1));

        // Assert
        (await sut.ReadResourcesAsync(Source, Feature)).Value.Resources.ShouldAllBe(row => row.Active == false);
        (await sut.ReadAsync(selection)).Value.History.ShouldHaveSingleItem();
        this.clock.Advance(TimeSpan.FromDays(7));
        ahead.Advance(TimeSpan.FromDays(7));
        (await sut.ReadResourcesAsync(Source, Feature)).Value.Resources.ShouldBeEmpty();
        (await sut.ReadAsync(selection)).Value.Checkpoints.ShouldBeEmpty();
    }

    /// <summary>Returns a stale page on a lease lookup deadline and propagates explicit caller cancellation.</summary>
    /// <example><code>await tests.ReadResourcesAsync_LeaseDeadline_DistinguishesStaleFromUnavailable();</code></example>
    [Fact]
    public async Task ReadResourcesAsync_LeaseDeadline_DistinguishesStaleFromUnavailable()
    {
        // Arrange
        this.options.CommandTimeout = TimeSpan.FromMilliseconds(100);
        var (provider, _) = await this.SeedAsync();
        var spy = Observe(provider);
        var sut = this.Queries(spy);
        var first = (await sut.ReadResourcesAsync(Source, Feature)).Value;
        this.clock.Advance(TimeSpan.FromMinutes(1));
        spy.ReadStatesAsync(Arg.Any<MetricsStateQuery>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());
            return Result<MetricsStorageStatePage>.Failure("timeout");
        });

        // Act
        var stale = await sut.ReadResourcesAsync(Source, Feature);
        var uncached = await sut.ReadResourcesAsync(Source, Feature, first.Cursor);

        // Assert
        stale.Value.Stale.ShouldBeTrue();
        stale.Value.Resources.ShouldBe(first.Resources);
        uncached.IsFailure.ShouldBeTrue();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => sut.ReadResourcesAsync(Source, Feature, first.Cursor, canceled.Token));
    }

    /// <summary>Completing the last history page exactly at the budget remains a complete read.</summary>
    /// <example><code>await tests.ReadAsync_ExactBudget_DetectsCompletionAndRecordExpiry();</code></example>
    [Fact]
    public async Task ReadAsync_ExactBudget_DetectsCompletionAndRecordExpiry()
    {
        // Arrange
        this.options.QueryMaxPages = 4;
        this.options.QueryCacheDuration = TimeSpan.FromSeconds(10);
        var (provider, _) = await this.SeedAsync();
        var sut = this.Queries(provider);
        var selection = new MetricsStorageReadQuery(new(AllNodes: true), [Source], [Source], ResourceIds: this.ids[..2]);
        this.clock.Advance(TimeSpan.FromDays(7) - TimeSpan.FromSeconds(1));

        // Act
        var retained = (await sut.ReadAsync(selection)).Value;
        this.clock.Advance(TimeSpan.FromSeconds(1));
        var expired = (await sut.ReadAsync(selection)).Value;

        // Assert
        retained.Pages.ShouldBe(4);
        retained.History.Count.ShouldBe(2);
        retained.HistoryComplete.ShouldBeTrue();
        expired.Checkpoints.ShouldBeEmpty();
        expired.History.ShouldBeEmpty();
    }

    private MetricsStorageQueryService Queries(IMetricsStorageProvider provider, IMetricsControl control = null) =>
        new(provider, this.options, control ?? new MetricsControl(new(), this.options, this.clock), this.clock);

    private static string Stream(string id) => MetricsStorageIdentity.OwnedStream(MetricsStorageIdentity.Hash(Source), MetricsOwner.ForResource(id));

    private static IMetricsStorageProvider Observe(IMetricsStorageProvider store)
    {
        var spy = Substitute.For<IMetricsStorageProvider>();
        spy.Capabilities.Returns(store.Capabilities);
        spy.GetUtcNowAsync(Arg.Any<CancellationToken>()).Returns(call => store.GetUtcNowAsync(call.Arg<CancellationToken>()));
        spy.ReadStateAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call => store.ReadStateAsync(call.Arg<string>(), call.Arg<CancellationToken>()));
        spy.ReadStatesAsync(Arg.Any<MetricsStateQuery>(), Arg.Any<CancellationToken>()).Returns(call => store.ReadStatesAsync(call.Arg<MetricsStateQuery>(), call.Arg<CancellationToken>()));
        spy.ReadCheckpointsAsync(Arg.Any<MetricsCheckpointQuery>(), Arg.Any<CancellationToken>()).Returns(call => store.ReadCheckpointsAsync(call.Arg<MetricsCheckpointQuery>(), call.Arg<CancellationToken>()));
        spy.ReadHistoryAsync(Arg.Any<MetricsHistoryQuery>(), Arg.Any<CancellationToken>()).Returns(call => store.ReadHistoryAsync(call.Arg<MetricsHistoryQuery>(), call.Arg<CancellationToken>()));
        return spy;
    }

    private async Task<(IMetricsStorageProvider Store, MetricsStorageState Writer)> SeedAsync()
    {
        var store = new InMemoryMetricsStorageProvider(this.options, this.clock);
        var protocol = new MetricsStorageProtocol(store, this.options);
        var node = new NodeIdentityProvider().GetCurrent() with { NodeId = "collector", RunId = Guid.NewGuid() };
        var writer = (await store.OpenAsync(new(node.RunId, node, Guid.NewGuid()))).Value;
        var records = new List<MetricsStorageRecord>
        {
            MetricsStorageProviderContractTestsBase.Record(writer, this.clock, MetricsStorageIdentity.Hash("node"), 1,
                MetricsStorageRecordKind.Checkpoint) with { SourceKey = Source }
        };
        foreach (var id in this.ids)
        {
            var lease = (await protocol.LeaseAsync(new(node, writer.Generation, writer.Token, id, Feature, this.options.ResourceLeaseDuration,
                MetricsResourceLeaseAction.Acquire, Guid.NewGuid()))).Value.Lease;
            var point = MetricsStorageProviderContractTestsBase.Record(writer, this.clock, Stream(id), 1) with
            {
                SourceKey = Source, Feature = Feature, ResourceId = id, OwnershipKind = MetricsOwnershipKind.SharedResource,
                NodeId = "", NodeKey = "", RunId = Guid.Empty, OwnerKey = MetricsOwner.ForResource(id).Key,
                ResourceLeaseToken = lease.Token, ResourceLeaseFence = lease.Fence
            };
            records.Add(point);
            records.Add(point with { Id = MetricsStorageIdentity.CheckpointId(writer.Generation, point.StreamKey), Kind = MetricsStorageRecordKind.Checkpoint });
        }

        (await store.WriteBatchAsync(new(node.RunId, writer.Generation, records, writer.Token))).Value.Accepted.ShouldBe(records.Count);
        return (store, writer);
    }
}
