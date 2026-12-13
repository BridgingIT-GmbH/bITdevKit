// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities.MetricsStorage;

using System.Text;
using System.Text.Json;
using BridgingIT.DevKit.Tests.Metrics;
using NSubstitute;

/// <summary>Checks independent process writers, shared-resource fences, and application clear receipts.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~MetricsMultiRunProtocolTests</code></example>
public sealed class MetricsMultiRunProtocolTests
{
    /// <summary>Two runs sharing one logical node retain separate contributions and neither fences the other.</summary>
    /// <example><code>await tests.Open_SameNodeTwoRuns_PreservesBothWriters();</code></example>
    [Fact]
    public async Task Open_SameNodeTwoRuns_PreservesBothWriters()
    {
        var clock = new MetricsTestTimeProvider();
        var options = new MetricsStorageOptions();
        var sut = new InMemoryMetricsStorageProvider(options, clock);
        var first = Node("worker_a"); var second = Node("worker_a");
        var a = (await sut.OpenAsync(new(first.RunId, first, Guid.NewGuid()))).Value;
        var b = (await sut.OpenAsync(new(second.RunId, second, Guid.NewGuid()))).Value;
        (await sut.WriteBatchAsync(new(first.RunId, a.Generation, [Record(first, a.Generation, clock)], a.Token))).IsSuccess.ShouldBeTrue();
        (await sut.WriteBatchAsync(new(second.RunId, b.Generation, [Record(second, b.Generation, clock)], b.Token))).IsSuccess.ShouldBeTrue();
        var records = await sut.ReadCheckpointsAsync(new(a.Generation, "test_metrics", clock.GetUtcNow().ToUnixTimeMilliseconds(), NodeId: "worker_a"));
        records.IsSuccess.ShouldBeTrue();
        records.Value.Records.Count.ShouldBe(2);
        records.Value.Records.Select(record => record.RunId).Distinct().Count().ShouldBe(2);
        var metadata = await sut.ReadStatesAsync(new(MetricsStorageStateKind.RunWriter, clock.GetUtcNow().ToUnixTimeMilliseconds(), NodeId: "worker_a"));
        metadata.Value.Rows.Count.ShouldBe(2);
    }

    /// <summary>Takeover rejects a former collector's result without dropping unrelated node activity.</summary>
    /// <example><code>await tests.Lease_ExpiredOwner_CannotOverwriteSuccessor();</code></example>
    [Fact]
    public async Task Lease_ExpiredOwner_CannotOverwriteSuccessor()
    {
        var clock = new MetricsTestTimeProvider(); var options = new MetricsStorageOptions();
        var sut = new InMemoryMetricsStorageProvider(options, clock);
        var protocol = new MetricsStorageProtocol(sut, options);
        var first = Node("worker_a"); var second = Node("worker_b");
        var a = (await sut.OpenAsync(new(first.RunId, first, Guid.NewGuid()))).Value;
        var b = (await sut.OpenAsync(new(second.RunId, second, Guid.NewGuid()))).Value;
        var resource = MetricsStorageIdentity.Hash("database", "documents");
        var old = await protocol.LeaseAsync(new(first, a.Generation, a.Token, resource, "documentstorage", options.ResourceLeaseDuration, MetricsResourceLeaseAction.Acquire, Guid.NewGuid()));
        old.IsSuccess.ShouldBeTrue(); old.Value.Owned.ShouldBeTrue();
        var denied = await protocol.LeaseAsync(new(second, b.Generation, b.Token, resource, "documentstorage", options.ResourceLeaseDuration, MetricsResourceLeaseAction.Acquire, Guid.NewGuid()));
        denied.Value.Owned.ShouldBeFalse();
        var delayed = Record(first, a.Generation, clock, resource, old.Value.Lease.Token, old.Value.Lease.Fence);
        clock.Advance(TimeSpan.FromSeconds(31));
        var next = await protocol.LeaseAsync(new(second, b.Generation, b.Token, resource, "documentstorage", options.ResourceLeaseDuration, MetricsResourceLeaseAction.Acquire, Guid.NewGuid()));
        next.Value.Owned.ShouldBeTrue(); next.Value.Lease.Fence.ShouldBeGreaterThan(old.Value.Lease.Fence);
        var result = await sut.WriteBatchAsync(new(first.RunId, a.Generation, [delayed, Record(first, a.Generation, clock)], a.Token));
        result.IsSuccess.ShouldBeTrue(); result.Value.Accepted.ShouldBe(1); result.Value.Rejected.ShouldBe(1);
        var accepted = await sut.WriteBatchAsync(new(second.RunId, b.Generation, [Record(second, b.Generation, clock, resource, next.Value.Lease.Token, next.Value.Lease.Fence)], b.Token));
        accepted.Value.Accepted.ShouldBe(1);
    }

    /// <summary>Retrying an older clear after another clear does not advance generation twice.</summary>
    /// <example><code>await tests.Clear_ReplayedAfterAnotherClear_UsesDurableReceipt();</code></example>
    [Fact]
    public async Task Clear_ReplayedAfterAnotherClear_UsesDurableReceipt()
    {
        var clock = new MetricsTestTimeProvider(); var options = new MetricsStorageOptions();
        var sut = new InMemoryMetricsStorageProvider(options, clock);
        var first = Node("worker_a"); var second = Node("worker_b");
        var a = (await sut.OpenAsync(new(first.RunId, first, Guid.NewGuid()))).Value;
        var b = (await sut.OpenAsync(new(second.RunId, second, Guid.NewGuid()))).Value;
        var clearA = new MetricsStorageClearRequest(first.RunId, a.Generation, Guid.NewGuid(), clock.GetUtcNow().ToUnixTimeMilliseconds(), a.Token);
        var cleared = await sut.ClearAsync(clearA);
        cleared.IsSuccess.ShouldBeTrue(); cleared.Value.Generation.ShouldBe(2);
        var late = await sut.WriteBatchAsync(new(first.RunId, a.Generation, [Record(first, a.Generation, clock)], a.Token));
        late.IsFailure.ShouldBeTrue();
        b = (await sut.OpenAsync(new(second.RunId, second, b.Token))).Value;
        var next = await sut.ClearAsync(new(second.RunId, b.Generation, Guid.NewGuid(), clock.GetUtcNow().ToUnixTimeMilliseconds(), b.Token));
        next.Value.Generation.ShouldBe(3);
        var retried = await sut.ClearAsync(clearA);
        retried.IsSuccess.ShouldBeTrue(); retried.Value.Generation.ShouldBe(3);
    }

    /// <summary>A pending request is acknowledged only by a fenced durable publication.</summary>
    /// <example><code>await tests.CollectionRequest_FencedPublication_AcknowledgesPendingWork();</code></example>
    [Fact]
    public async Task CollectionRequest_FencedPublication_AcknowledgesPendingWork()
    {
        var clock = new MetricsTestTimeProvider(); var options = new MetricsStorageOptions();
        var sut = new InMemoryMetricsStorageProvider(options, clock); var protocol = new MetricsStorageProtocol(sut, options);
        var node = Node("worker_a"); var session = (await sut.OpenAsync(new(node.RunId, node, Guid.NewGuid()))).Value;
        var resource = MetricsStorageIdentity.Hash("database", "files");
        var lease = (await protocol.LeaseAsync(new(node, session.Generation, session.Token, resource, "filestorage", options.ResourceLeaseDuration, MetricsResourceLeaseAction.Acquire, Guid.NewGuid()))).Value;
        var request = new MetricsResourceCollectionRequest(resource, session.Generation, Guid.NewGuid(), TimeSpan.FromSeconds(60));
        (await protocol.RequestCollectionAsync(request)).Value.ShouldBe(request.RequestId);
        var coalesced = await protocol.RequestCollectionAsync(request with { RequestId = Guid.NewGuid() });
        coalesced.Value.ShouldBe(request.RequestId);
        var record = Record(node, session.Generation, clock, resource, lease.Lease.Token, lease.Lease.Fence) with { CollectionRequestId = request.RequestId };

        (await sut.WriteBatchAsync(new(node.RunId, session.Generation, [record], session.Token))).Value.Accepted.ShouldBe(1);
        var metadata = (await sut.ReadStateAsync(MetricsStorageIdentity.ResourceStateId(resource))).Value;
        metadata.PendingRequestId.ShouldBeNull(); metadata.CompletedRequestId.ShouldBe(request.RequestId);
    }

    /// <summary>A clear between the state read and its compare-exchange forces a retry without the previous report.</summary>
    /// <example><code>await tests.Open_RetryAfterClearOmitsOldEvidence();</code></example>
    [Fact]
    public async Task Open_RetryAfterClearOmitsOldEvidence()
    {
        var clock = new MetricsTestTimeProvider();
        var options = new MetricsStorageOptions();
        var store = new InMemoryMetricsStorageProvider(options, clock);
        var identity = new NodeIdentityProvider();
        var node = identity.GetCurrent();
        var open = new MetricsStorageOpenRequest(node.RunId, node, Guid.NewGuid());
        var initial = (await store.OpenAsync(open)).Value;
        var registry = new MetricsHealthRegistry(new MetricsControl(new(), options, clock), new(), options, clock, identity);
        registry.RecordFailure("messaging", "definition-conflict");
        var report = registry.RunReport(new("memory", "ready", initial.Generation, 0, 0, 0, null, null));
        var state = Substitute.For<IMetricsStorageStateStore>();
        state.ReadStateAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call => store.ReadStateAsync(call.Arg<string>()));
        state.GetUtcNowAsync(Arg.Any<CancellationToken>()).Returns(_ => store.GetUtcNowAsync());
        var attempts = 0;
        state.CompareExchangeStateAsync(Arg.Any<MetricsStorageState>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var next = call.Arg<MetricsStorageState>();
                if (++attempts == 1)
                {
                    MetricsHealthMetadata.TryRead(next, out _).ShouldBeTrue();
                    (await store.ClearAsync(new(node.RunId, initial.Generation, Guid.NewGuid(),
                        clock.GetUtcNow().ToUnixTimeMilliseconds(), initial.Token))).IsSuccess.ShouldBeTrue();
                }

                return await store.CompareExchangeStateAsync(next, call.ArgAt<Guid?>(1));
            });
        var sut = new MetricsStorageProtocol(state, options);

        var renewed = await sut.OpenAsync(open with { HealthReport = report });

        attempts.ShouldBe(2);
        renewed.IsSuccess.ShouldBeTrue();
        renewed.Value.Generation.ShouldBe(initial.Generation + 1);
        MetricsHealthMetadata.TryRead(renewed.Value, out _).ShouldBeFalse();
        JsonSerializer.Deserialize<NodeRun>(renewed.Value.MetadataJson).ShouldBe(node);
    }

    private static NodeRun Node(string nodeId) => new NodeIdentityProvider().GetCurrent() with { NodeId = nodeId, RunId = Guid.NewGuid() };

    private static MetricsStorageRecord Record(NodeRun node, long generation, MetricsTestTimeProvider clock, string resource = null, Guid token = default, long fence = 0)
    {
        var owner = resource is null ? MetricsOwner.ForRun(node) : MetricsOwner.ForResource(resource);
        var stream = MetricsStorageIdentity.OwnedStream(MetricsStorageIdentity.Hash("test_metrics", "counter"), owner);
        var json = JsonSerializer.Serialize(10);
        return new()
        {
            Id = MetricsStorageIdentity.CheckpointId(generation, stream), Generation = generation, WriterRunId = node.RunId, CaptureSequence = 1,
            OwnershipKind = owner.Kind, OwnerKey = owner.Key, NodeId = owner.NodeId, RunId = owner.RunId, ResourceId = owner.ResourceId,
            NodeKey = resource is null ? MetricsStorageIdentity.Hash("node", node.NodeId) : string.Empty, CollectedByNodeId = node.NodeId, CollectedByRunId = node.RunId,
            ResourceLeaseToken = token, ResourceLeaseFence = fence, Kind = MetricsStorageRecordKind.Checkpoint, SourceKey = "test_metrics", Feature = "test",
            StreamKey = stream, PayloadJson = json, PayloadBytes = Encoding.UTF8.GetByteCount(json), ObservedAt = clock.GetUtcNow().ToUnixTimeMilliseconds(), ExpiresAt = clock.GetUtcNow().AddDays(7).ToUnixTimeMilliseconds()
        };
    }
}
