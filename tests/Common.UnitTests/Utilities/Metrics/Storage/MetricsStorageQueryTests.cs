// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities.MetricsStorage;

using BridgingIT.DevKit.Tests.Metrics;

/// <summary>Checks selected durable views and the zero-I/O storage pause boundary.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~MetricsStorageQueryTests</code></example>
public sealed class MetricsStorageQueryTests
{
    /// <summary>A post-clear request starts a new read instead of joining a blocked pre-clear read.</summary>
    /// <example><code>await tests.Clear_PendingOldRead_DoesNotBlockTheNewGeneration();</code></example>
    [Fact]
    public async Task Clear_PendingOldRead_DoesNotBlockTheNewGeneration()
    {
        var clock = new MetricsTestTimeProvider();
        var options = new MetricsStorageOptions();
        var store = new InMemoryMetricsStorageProvider(options, clock);
        var node = Node("worker_a");
        var state = await Open(store, node);
        await Write(store, state, Point(state, clock));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var provider = Substitute.For<IMetricsStorageProvider>();
        provider.ReadStateAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call => store.ReadStateAsync(call.ArgAt<string>(0), call.ArgAt<CancellationToken>(1)));
        provider.ReadCheckpointsAsync(Arg.Any<MetricsCheckpointQuery>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var token = call.ArgAt<CancellationToken>(1);
            var page = await store.ReadCheckpointsAsync(call.ArgAt<MetricsCheckpointQuery>(0), token);
            if (Interlocked.Increment(ref reads) == 1)
            {
                entered.SetResult();
                await release.Task.WaitAsync(token);
            }

            return page;
        });
        var sut = new MetricsStorageQueryService(provider, options, new MetricsControl(new(), options, clock), clock);
        var query = new MetricsStorageReadQuery(new(node.NodeId), ["test_metrics"]);
        var previous = sut.ReadAsync(query);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            (await store.ClearAsync(new(node.RunId, state.Generation, Guid.NewGuid(), clock.GetUtcNow().ToUnixTimeMilliseconds(), state.Token))).IsSuccess.ShouldBeTrue();
            sut.Invalidate();

            var current = await sut.ReadAsync(query).WaitAsync(TimeSpan.FromSeconds(5));
            current.IsSuccess.ShouldBeTrue();
            current.Value.Generation.ShouldBe(2);
            current.Value.Checkpoints.ShouldBeEmpty();
            previous.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            release.TrySetResult();
            await previous;
        }
    }

    /// <summary>A cached larger catalog page cannot exceed a later caller's smaller page limit.</summary>
    /// <example><code>await tests.ReadRuns_CachedPage_RespectsRequestedPageSize();</code></example>
    [Fact]
    public async Task ReadRuns_CachedPage_RespectsRequestedPageSize()
    {
        var clock = new MetricsTestTimeProvider();
        var options = new MetricsStorageOptions();
        var provider = new InMemoryMetricsStorageProvider(options, clock);
        await Open(provider, Node("worker_a"));
        await Open(provider, Node("worker_b"));
        var sut = new MetricsStorageQueryService(provider, options, new MetricsControl(new(), options, clock), clock);
        var query = new MetricsStateQuery(MetricsStorageStateKind.RunWriter, clock.GetUtcNow().ToUnixTimeMilliseconds(), 2);

        (await sut.ReadRunsAsync(query)).Value.Runs.Count.ShouldBe(2);
        var smaller = await sut.ReadRunsAsync(query with { Take = 1 });
        smaller.Value.Runs.ShouldHaveSingleItem();
        smaller.Value.HasMore.ShouldBeTrue();
    }

    /// <summary>A catalog deadline returns cached stale metadata or explicit unavailability without failing the page.</summary>
    /// <example><code>await tests.ReadRuns_ProviderDeadline_UsesStaleCatalogOrUnavailable();</code></example>
    [Fact]
    public async Task ReadRuns_ProviderDeadline_UsesStaleCatalogOrUnavailable()
    {
        var clock = new MetricsTestTimeProvider();
        var options = new MetricsStorageOptions { CommandTimeout = TimeSpan.FromMilliseconds(100) };
        var store = new InMemoryMetricsStorageProvider(options, clock);
        await Open(store, Node("worker_a"));
        var unavailable = false;
        var provider = Substitute.For<IMetricsStorageProvider>();
        provider.ReadStatesAsync(Arg.Any<MetricsStateQuery>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var token = call.ArgAt<CancellationToken>(1);
            if (unavailable) await Task.Delay(Timeout.InfiniteTimeSpan, token);

            return await store.ReadStatesAsync(call.ArgAt<MetricsStateQuery>(0), token);
        });
        var sut = new MetricsStorageQueryService(provider, options, new MetricsControl(new(), options, clock), clock);
        (await sut.ReadRunsAsync()).Value.Runs.ShouldHaveSingleItem();
        unavailable = true;
        clock.Advance(TimeSpan.FromMinutes(1));

        var cached = await sut.ReadRunsAsync();
        cached.IsSuccess.ShouldBeTrue();
        cached.Value.Stale.ShouldBeTrue();
        cached.Value.Runs.ShouldHaveSingleItem();
        (await sut.ReadRunsAsync(new(MetricsStorageStateKind.RunWriter, clock.GetUtcNow().ToUnixTimeMilliseconds(), NodeId: "worker_b"))).IsFailure.ShouldBeTrue();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => sut.ReadRunsAsync(new(MetricsStorageStateKind.RunWriter, clock.GetUtcNow().ToUnixTimeMilliseconds(), NodeId: "worker_c"), canceled.Token));
    }

    /// <summary>A shared resource observed only by another node appears once in every selection.</summary>
    /// <example><code>await tests.Read_NodeAndAllNodes_IncludeUnassociatedResourceOnce();</code></example>
    [Fact]
    public async Task Read_NodeAndAllNodes_IncludeUnassociatedResourceOnce()
    {
        var clock = new MetricsTestTimeProvider(); var options = new MetricsStorageOptions();
        var provider = new InMemoryMetricsStorageProvider(options, clock);
        var first = Node("worker_a"); var restarted = Node("worker_a"); var remote = Node("worker_b");
        var a = await Open(provider, first); var b = await Open(provider, restarted); var c = await Open(provider, remote);
        await Write(provider, a, Point(a, clock)); await Write(provider, b, Point(b, clock)); await Write(provider, c, Point(c, clock));
        var resource = MetricsStorageIdentity.Hash("catalog", "documents");
        var lease = (await new MetricsStorageProtocol(provider, options).LeaseAsync(new(remote, c.Generation, c.Token, resource, "documentstorage", options.ResourceLeaseDuration, MetricsResourceLeaseAction.Acquire, Guid.NewGuid()))).Value.Lease;
        var owner = MetricsOwner.ForResource(resource);
        var stream = MetricsStorageIdentity.OwnedStream(MetricsStorageIdentity.Hash("resource"), owner);
        var shared = Point(c, clock) with { Id = MetricsStorageIdentity.CheckpointId(c.Generation, stream), StreamKey = stream,
            OwnershipKind = MetricsOwnershipKind.SharedResource, OwnerKey = owner.Key, NodeId = "", NodeKey = "", RunId = Guid.Empty, ResourceId = resource, ResourceLeaseToken = lease.Token, ResourceLeaseFence = lease.Fence };

        await Write(provider, c, shared);
        var sut = new MetricsStorageQueryService(provider, options, new MetricsControl(new(), options, clock), clock);
        var node = await sut.ReadAsync(new(new("worker_a"), ["test_metrics"]));
        node.IsSuccess.ShouldBeTrue(); node.Value.Complete.ShouldBeTrue(); node.Value.Checkpoints.Count.ShouldBe(3);
        node.Value.Checkpoints.Count(point => point.ResourceId == resource).ShouldBe(1);
        var run = await sut.ReadAsync(new(new("worker_a", first.RunId), ["test_metrics"]));
        run.Value.Checkpoints.Count.ShouldBe(2);
        var all = await sut.ReadAsync(new(new(AllNodes: true), ["test_metrics"]));
        all.Value.Checkpoints.Count.ShouldBe(4); all.Value.Checkpoints.Count(point => point.ResourceId == resource).ShouldBe(1);
        var catalog = await sut.ReadRunsAsync(); catalog.Value.Runs.Count.ShouldBe(3);
        catalog.Value.Runs.Count(run => run.Node.NodeId == "worker_a").ShouldBe(2);
    }

    /// <summary>Every millisecond belongs to one slice, including the edges at both resolution transitions.</summary>
    /// <example><code>suite.Window_UsesOnlyCompleteAlignedBuckets(900001, 60);</code></example>
    [Theory]
    [InlineData(899999, 1)]
    [InlineData(900000, 1)]
    [InlineData(900001, 60)]
    [InlineData(21599999, 60)]
    [InlineData(21600000, 60)]
    [InlineData(21600001, 900)]
    [InlineData(604800000, 900)]
    public void Window_UsesOnlyCompleteAlignedBuckets(long duration, int resolution)
    {
        foreach (var start in new long[] { -60001, 0, 123, 899999 })
        {
            var window = new MetricsHistoryWindow(start, start + duration);
            var sut = MetricsHistoryPlan.Create(window);
            sut[0].From.ShouldBe(start);
            sut[^1].To.ShouldBe(start + duration);
            sut.Max(slice => slice.Seconds).ShouldBe(resolution);
            sut.Zip(sut.Skip(1), (left, right) => left.To == right.From).ShouldAllBe(equal => equal);
            foreach (var slice in sut.Where(slice => slice.Seconds > 1))
            {
                (slice.From % (slice.Seconds * 1000)).ShouldBe(0);
                (slice.To % (slice.Seconds * 1000)).ShouldBe(0);
                slice.To.ShouldBeGreaterThan(slice.From);
            }
        }
    }

    /// <summary>Paused storage serves cached stale data and issues no provider operations, including catalog reads.</summary>
    /// <example><code>await tests.Read_StoragePaused_UsesOnlyExistingCache();</code></example>
    [Fact]
    public async Task Read_StoragePaused_UsesOnlyExistingCache()
    {
        var clock = new MetricsTestTimeProvider(); var options = new MetricsStorageOptions();
        var store = new InMemoryMetricsStorageProvider(options, clock); var provider = new CountingProvider(store);
        var node = Node("worker_a"); var state = await Open(store, node); await Write(store, state, Point(state, clock));
        var control = new MetricsControl(new(), options, clock); var sut = new MetricsStorageQueryService(provider, options, control, clock);
        var selection = new MetricsStorageReadQuery(new(node.NodeId), ["test_metrics"]);
        (await sut.ReadAsync(selection)).IsSuccess.ShouldBeTrue(); (await sut.ReadRunsAsync()).IsSuccess.ShouldBeTrue();
        var before = provider.Calls; control.Disable(MetricsActivity.Storage); clock.Advance(TimeSpan.FromMinutes(1));
        var paused = await sut.ReadAsync(selection); paused.Value.Stale.ShouldBeTrue(); paused.Value.Status.ShouldBe("paused");
        (await sut.ReadRunsAsync()).Value.Stale.ShouldBeTrue();
        (await sut.ReadAsync(selection with { Selection = new("worker_b") })).IsFailure.ShouldBeTrue();
        provider.Calls.ShouldBe(before);
        control.Enable(MetricsActivity.Storage); (await sut.ReadAsync(selection)).IsSuccess.ShouldBeTrue(); provider.Calls.ShouldBeGreaterThan(before);
    }

    /// <summary>Run membership is checked before any measurement seek and page budgets produce explicit partial coverage.</summary>
    /// <example><code>await tests.Read_MismatchedRunAndBoundedPages_AreExplicit();</code></example>
    [Fact]
    public async Task Read_MismatchedRunAndBoundedPages_AreExplicit()
    {
        var clock = new MetricsTestTimeProvider(); var options = new MetricsStorageOptions { ReadPageSize = 1, QueryMaxPages = 1 };

        var store = new InMemoryMetricsStorageProvider(options, clock); var provider = new CountingProvider(store);
        var node = Node("worker_a"); var state = await Open(store, node);
        await Write(store, state, Point(state, clock));
        var sut = new MetricsStorageQueryService(provider, options, new MetricsControl(new(), options), clock);
        (await sut.ReadAsync(new(new("worker_b", node.RunId), ["test_metrics"]))).IsFailure.ShouldBeTrue();
        provider.MeasurementReads.ShouldBe(0);
        var partial = await sut.ReadAsync(new(new(node.NodeId), ["test_metrics"]));
        partial.IsSuccess.ShouldBeTrue(); partial.Value.Complete.ShouldBeFalse(); partial.Value.Status.ShouldBe("partial");
        provider.MeasurementReads.ShouldBe(1);
    }

    /// <summary>Invalidation after clear prevents a cached earlier generation from being displayed.</summary>
    /// <example><code>await tests.Clear_InvalidatedQuery_DoesNotResurrectOldContributions();</code></example>
    [Fact]
    public async Task Clear_InvalidatedQuery_DoesNotResurrectOldContributions()
    {
        var clock = new MetricsTestTimeProvider(); var options = new MetricsStorageOptions();
        var store = new InMemoryMetricsStorageProvider(options, clock); var node = Node("worker_a"); var state = await Open(store, node);
        await Write(store, state, Point(state, clock));
        var sut = new MetricsStorageQueryService(store, options, new MetricsControl(new(), options), clock);
        var selection = new MetricsStorageReadQuery(new(node.NodeId), ["test_metrics"]);
        (await sut.ReadAsync(selection)).Value.Checkpoints.ShouldHaveSingleItem();
        (await store.ClearAsync(new(node.RunId, state.Generation, Guid.NewGuid(), clock.GetUtcNow().ToUnixTimeMilliseconds(), state.Token))).IsSuccess.ShouldBeTrue();
        sut.Invalidate();
        var result = await sut.ReadAsync(selection); result.Value.Generation.ShouldBe(2); result.Value.Checkpoints.ShouldBeEmpty();
    }

    /// <summary>Capacity loss cannot turn an incomplete history into a complete suffix.</summary>
    /// <example><code>await suite.Window_MemoryEvictionReportsPartialCoverage();</code></example>
    [Fact]
    public async Task Window_MemoryEvictionReportsPartialCoverage()
    {
        var clock = new MetricsTestTimeProvider();
        var options = new MetricsStorageOptions { MemoryMaximumRecords = 2 };
        var store = new InMemoryMetricsStorageProvider(options, clock);
        var node = Node("worker_a");
        var state = await Open(store, node);
        var header = Point(state, clock);
        await Write(store, state, header);
        foreach (var seconds in new[] { 10, 1 })
        {
            var raw = header with
            {
                Id = MetricsStorageIdentity.Hash("sample", seconds.ToString()), Kind = MetricsStorageRecordKind.History,
                ObservedAt = header.ObservedAt - seconds * 1000, ExpiresAt = header.ExpiresAt - seconds * 1000
            };
            await Write(store, state, raw);
        }

        var sut = new MetricsStorageQueryService(store, options, new MetricsControl(new(), options), clock);
        var request = new MetricsStorageReadQuery(new(node.NodeId), ["test_metrics"], ["test_metrics"]) { Window = new(header.ObservedAt - 30000, header.ObservedAt) };
        var result = (await sut.ReadAsync(request)).Value;
        store.EvictedRecords.ShouldBe(1);
        result.History.ShouldHaveSingleItem();
        result.Coverage.Coverage.ShouldBe("partial");
        result.Coverage.Reasons.ShouldContain("budget");
    }

    /// <summary>Reads extrema from a full bucket and excludes the adjacent observations at millisecond bounds.</summary>
    /// <example><code>await suite.Window_UsesAlignedInteriorAndExactRawEdges();</code></example>
    [Fact]
    public async Task Window_UsesAlignedInteriorAndExactRawEdges()
    {
        var clock = new MetricsTestTimeProvider();
        var options = new MetricsStorageOptions();
        var store = new InMemoryMetricsStorageProvider(options, clock);
        var node = Node("worker_a");
        var state = await Open(store, node);
        var header = Point(state, clock);
        await Write(store, state, header);
        var end = header.ObservedAt / 60000 * 60000;
        var start = end - 1800000;
        var accumulator = new MetricsHistoryAccumulator();
        for (var index = 0; index < 30; index++)
        {
            var time = start + index * 60000 + 123;
            var raw = header with { ObservedAt = time, Kind = MetricsStorageRecordKind.History, Id = MetricsStorageIdentity.Hash("sample", index.ToString()) };
            accumulator.Accumulate(raw, [new("cpu", time, index == 11 ? 99 : 1, 60000)]);
            await Write(store, state, raw);
        }

        foreach (var row in accumulator.CloseBefore(end)) await Write(store, state, row);
        var sut = new MetricsStorageQueryService(store, options, new MetricsControl(new(), options), clock);
        var request = new MetricsStorageReadQuery(new(node.NodeId), ["test_metrics"], ["test_metrics"]) { Window = new(start, end) };
        var result = (await sut.ReadAsync(request)).Value;
        result.History.ShouldBeEmpty();
        result.Summaries.Count.ShouldBe(30);
        var trace = MetricsHistorySeries.MergeSlices(result, _ => [], out var partial).Single();
        trace.Points.Single(p => p.Value == 99).At.ShouldBe(start + 660123);
        partial.ShouldBeFalse();
        var zoom = (await sut.ReadAsync(request with { Window = new(start + 123, start + 60123) })).Value;
        zoom.History.Single().ObservedAt.ShouldBe(start + 123);
        zoom.Summaries.ShouldBeEmpty();
        var wrong = await sut.ReadAsync(request with { Window = new(start, end, [MetricsStorageIdentity.Hash("not-owned")]) });
        wrong.Value.Summaries.ShouldBeEmpty();
        wrong.Value.Coverage.Coverage.ShouldBe("empty");
    }

    /// <summary>Checks coverage of unaligned edges without any overlap or gaps.</summary>
    /// <example><code>suite.HistoryPlan_PreservesBoundaries(604800000, 900);</code></example>
    [Theory]
    [InlineData(900000, 1)]
    [InlineData(900001, 60)]
    [InlineData(21600000, 60)]
    [InlineData(21600001, 900)]
    [InlineData(604800000, 900)]
    public void HistoryPlan_PreservesBoundaries(long length, int tier)
    {
        var sut = MetricsHistoryPlan.Create(new(345, 345 + length));
        sut[0].From.ShouldBe(345);
        sut[^1].To.ShouldBe(345 + length);
        sut.Max(slice => slice.Seconds).ShouldBe(tier);
        sut.Sum(slice => slice.To - slice.From).ShouldBe(length);
        for (var i = 1; i < sut.Count; i++) sut[i].From.ShouldBe(sut[i - 1].To);
    }

    private static NodeRun Node(string node) => new NodeIdentityProvider().GetCurrent() with { NodeId = node, RunId = Guid.NewGuid() };

    private static async Task<MetricsStorageState> Open(IMetricsStorageProvider provider, NodeRun node) => (await provider.OpenAsync(new(node.RunId, node, Guid.NewGuid()))).Value;

    private static MetricsStorageRecord Point(MetricsStorageState state, TimeProvider clock) => MetricsStorageProviderContractTestsBase.Record(state, clock,
        MetricsStorageIdentity.OwnedStream(MetricsStorageIdentity.Hash("counter"), new(MetricsOwnershipKind.NodeRun, state.NodeId, state.WriterRunId, "")), 1, MetricsStorageRecordKind.Checkpoint);

    private static async Task Write(IMetricsStorageProvider provider, MetricsStorageState state, MetricsStorageRecord record) => (await provider.WriteBatchAsync(new(state.WriterRunId, state.Generation, [record], state.Token))).IsSuccess.ShouldBeTrue();

    private sealed class CountingProvider(IMetricsStorageProvider provider) : IMetricsStorageProvider
    {
        public int Calls { get; private set; }

        public int MeasurementReads { get; private set; }

        public MetricsStorageCapabilities Capabilities => provider.Capabilities;

        public Task<Result<MetricsStorageState>> OpenAsync(MetricsStorageOpenRequest request, CancellationToken cancellationToken = default) { this.Calls++; return provider.OpenAsync(request, cancellationToken); }

        public Task<Result<MetricsStorageWriteResult>> WriteBatchAsync(MetricsStorageBatch batch, CancellationToken cancellationToken = default) { this.Calls++; return provider.WriteBatchAsync(batch, cancellationToken); }

        public Task<Result<MetricsStoragePage>> ReadCheckpointsAsync(MetricsCheckpointQuery query, CancellationToken cancellationToken = default) { this.Calls++; this.MeasurementReads++; return provider.ReadCheckpointsAsync(query, cancellationToken); }

        public Task<Result<MetricsStoragePage>> ReadHistoryAsync(MetricsHistoryQuery query, CancellationToken cancellationToken = default) { this.Calls++; this.MeasurementReads++; return provider.ReadHistoryAsync(query, cancellationToken); }

        public Task<Result<MetricsStorageState>> ClearAsync(MetricsStorageClearRequest request, CancellationToken cancellationToken = default) { this.Calls++; return provider.ClearAsync(request, cancellationToken); }

        public Task<Result<MetricsStorageSweepResult>> SweepAsync(MetricsStorageSweepRequest request, CancellationToken cancellationToken = default) { this.Calls++; return provider.SweepAsync(request, cancellationToken); }

        public Task<Result<MetricsStorageState>> ReadStateAsync(string key, CancellationToken cancellationToken = default) { this.Calls++; return provider.ReadStateAsync(key, cancellationToken); }

        public Task<Result<bool>> CompareExchangeStateAsync(MetricsStorageState next, Guid? expectedVersion, CancellationToken cancellationToken = default) { this.Calls++; return provider.CompareExchangeStateAsync(next, expectedVersion, cancellationToken); }

        public Task<Result<MetricsStorageStatePage>> ReadStatesAsync(MetricsStateQuery query, CancellationToken cancellationToken = default) { this.Calls++; return provider.ReadStatesAsync(query, cancellationToken); }

        public Task<Result<long>> GetUtcNowAsync(CancellationToken cancellationToken = default) { this.Calls++; return provider.GetUtcNowAsync(cancellationToken); }
    }
}
