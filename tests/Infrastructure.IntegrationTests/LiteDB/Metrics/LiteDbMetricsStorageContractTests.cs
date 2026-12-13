// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.LiteDB.MetricsStorage;

using System.Globalization;
using BridgingIT.DevKit.Infrastructure.LiteDb;
using BridgingIT.DevKit.Tests.Metrics;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Runs the shared metrics protocol against a registry-owned native file.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~LiteDbMetricsStorageContractTests</code></example>
public sealed class LiteDbMetricsStorageContractTests : MetricsStorageProviderContractTestsBase, IAsyncDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("bdk-metrics-contract-");
    private ServiceProvider host;

    /// <inheritdoc />
    protected override Task<IMetricsStorageProvider> CreateProviderAsync(MetricsStorageOptions options, MetricsTestTimeProvider clock)
    {
        global::LiteDB.LiteDBPragmas.I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS();
        var services = new ServiceCollection(); services.AddSingleton(options); services.AddSingleton<TimeProvider>(clock);
        services.AddLiteDbDatabase(o => o.ConnectionString = Path.Combine(this.directory.FullName, "metrics.db"));
        services.AddMetricsStorage().WithLiteDbProvider();
        this.host = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        return Task.FromResult(this.host.GetRequiredService<IMetricsStorageProvider>());
    }

    /// <summary>Restores retained rows after closing and reopening the actual native file.</summary>
    /// <example><code>await tests.FileReopen_RetainsMeasurementsAndControlState();</code></example>
    [Fact]
    public async Task FileReopen_RetainsMeasurementsAndControlState()
    {
        var clock = new MetricsTestTimeProvider(); var options = new MetricsStorageOptions();
        var first = await this.CreateProviderAsync(options, clock);
        var state = (await first.OpenAsync(new(Guid.NewGuid()))).Value;
        var stream = MetricsStorageIdentity.Hash("file-reopen");
        await first.WriteBatchAsync(new(state.WriterRunId, state.Generation, [Record(state, clock, stream, 1)], state.Token));
        await this.host.DisposeAsync(); this.host = null;
        var sut = await this.CreateProviderAsync(options, clock);
        var reopened = (await sut.OpenAsync(new(Guid.NewGuid()))).Value;
        reopened.Generation.ShouldBe(state.Generation);
        (await sut.ReadHistoryAsync(new(reopened.Generation, stream, clock.GetUtcNow().ToUnixTimeMilliseconds()))).Value.Records.ShouldHaveSingleItem();
    }

    /// <summary>Aggregates full batches without losing resource requests, maximum reference expiry, or retry stability.</summary>
    /// <example><code>await tests.WriteBatch_FullBatch_PreservesMetadataAndRetries();</code></example>
    [Fact]
    public async Task WriteBatch_FullBatch_PreservesMetadataAndRetries()
    {
        // Arrange
        var clock = new MetricsTestTimeProvider(); var options = new MetricsStorageOptions();
        var sut = await this.CreateProviderAsync(options, clock);
        var node = new NodeIdentityProvider().GetCurrent() with { RunId = Guid.NewGuid() };
        var writer = (await sut.OpenAsync(new(node.RunId, node, Guid.NewGuid()))).Value;
        var protocol = new MetricsStorageProtocol(sut, options);
        var resourceA = MetricsStorageIdentity.Hash("batch-metadata", "a");
        var resourceB = MetricsStorageIdentity.Hash("batch-metadata", "b");
        var leaseA = (await protocol.LeaseAsync(new(node, writer.Generation, writer.Token, resourceA, "metrics", options.ResourceLeaseDuration, MetricsResourceLeaseAction.Acquire, Guid.NewGuid()))).Value.Lease;
        var leaseB = (await protocol.LeaseAsync(new(node, writer.Generation, writer.Token, resourceB, "metrics", options.ResourceLeaseDuration, MetricsResourceLeaseAction.Acquire, Guid.NewGuid()))).Value.Lease;
        var requestA = Guid.NewGuid(); var requestB = Guid.NewGuid();
        (await protocol.RequestCollectionAsync(new(resourceA, writer.Generation, requestA, TimeSpan.FromSeconds(60)))).Value.ShouldBe(requestA);
        (await protocol.RequestCollectionAsync(new(resourceB, writer.Generation, requestB, TimeSpan.FromSeconds(60)))).Value.ShouldBe(requestB);
        var beforeA = (await sut.ReadStateAsync(leaseA.Id)).Value;
        var beforeB = (await sut.ReadStateAsync(leaseB.Id)).Value;
        clock.Advance(TimeSpan.FromSeconds(2));
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var records = Enumerable.Range(0, 512).Select(index =>
        {
            var kind = index % 2 == 0 ? MetricsStorageRecordKind.History : MetricsStorageRecordKind.Checkpoint;
            var record = index % 3 == 0
                ? Record(writer, clock, MetricsStorageIdentity.Hash("batch-metadata", index.ToString(CultureInfo.InvariantCulture)), index + 1, kind)
                : ResourceRecord(writer, clock, index % 3 == 1 ? leaseA : leaseB, index + 1, kind);
            return record with { ExpiresAt = clock.GetUtcNow().AddDays(8 + index % 5).ToUnixTimeMilliseconds(), CollectionRequestId = index == 1 ? requestA : null };
        }).ToArray();
        var batch = new MetricsStorageBatch(writer.WriterRunId, writer.Generation, records, writer.Token);

        // Act
        var written = await sut.WriteBatchAsync(batch);

        // Assert
        written.IsSuccess.ShouldBeTrue(); written.Value.Accepted.ShouldBe(512);
        written.Value.Duplicates.ShouldBe(0); written.Value.Rejected.ShouldBe(0); written.Value.Expired.ShouldBe(0);
        var afterWriter = (await sut.ReadStateAsync(writer.Id)).Value;
        afterWriter.ConcurrencyVersion.ShouldNotBe(writer.ConcurrencyVersion);
        afterWriter.ShouldBe(writer with { ReferencedExpiresAt = records.Max(record => record.ExpiresAt), LastSeenAt = now,
            KeepUntil = clock.GetUtcNow().Add(options.Retention).ToUnixTimeMilliseconds(), ConcurrencyVersion = afterWriter.ConcurrencyVersion });
        var afterA = (await sut.ReadStateAsync(leaseA.Id)).Value;
        afterA.ConcurrencyVersion.ShouldNotBe(beforeA.ConcurrencyVersion);
        afterA.ShouldBe(beforeA with { ReferencedExpiresAt = records.Where(record => record.ResourceId == resourceA).Max(record => record.ExpiresAt),
            PendingRequestId = null, RequestedAt = null, RequestExpiresAt = null, CompletedRequestId = requestA,
            CompletedRequestAt = now, ConcurrencyVersion = afterA.ConcurrencyVersion });
        var afterB = (await sut.ReadStateAsync(leaseB.Id)).Value;
        afterB.ConcurrencyVersion.ShouldNotBe(beforeB.ConcurrencyVersion);
        afterB.ShouldBe(beforeB with { ReferencedExpiresAt = records.Where(record => record.ResourceId == resourceB).Max(record => record.ExpiresAt), ConcurrencyVersion = afterB.ConcurrencyVersion });
        var checkpoints = await sut.ReadCheckpointsAsync(new(writer.Generation, "test_metrics", now));
        checkpoints.IsSuccess.ShouldBeTrue(); checkpoints.Value.Records.Count.ShouldBe(256);

        clock.Advance(TimeSpan.FromSeconds(1));
        var shorter = ResourceRecord(writer, clock, leaseA, 1000) with { ExpiresAt = clock.GetUtcNow().AddDays(8).ToUnixTimeMilliseconds() };
        (await sut.WriteBatchAsync(new(writer.WriterRunId, writer.Generation, [shorter], writer.Token))).Value.Accepted.ShouldBe(1);
        var retainedWriter = (await sut.ReadStateAsync(writer.Id)).Value;
        retainedWriter.ReferencedExpiresAt.ShouldBe(afterWriter.ReferencedExpiresAt);
        var retainedA = (await sut.ReadStateAsync(leaseA.Id)).Value;
        retainedA.ShouldBe(afterA with { ConcurrencyVersion = retainedA.ConcurrencyVersion });
        (await sut.ReadStateAsync(leaseB.Id)).Value.ShouldBe(afterB);

        clock.Advance(TimeSpan.FromSeconds(1));
        var retry = await sut.WriteBatchAsync(batch);
        retry.IsSuccess.ShouldBeTrue(); retry.Value.Accepted.ShouldBe(0);
        retry.Value.Duplicates.ShouldBe(256); retry.Value.Rejected.ShouldBe(256); retry.Value.Expired.ShouldBe(0);
        (await sut.ReadStateAsync(writer.Id)).Value.ShouldBe(retainedWriter);
        (await sut.ReadStateAsync(leaseA.Id)).Value.ShouldBe(retainedA);
        (await sut.ReadStateAsync(leaseB.Id)).Value.ShouldBe(afterB);
    }

    /// <summary>Excludes duplicate, rejected, and expired records from reference extension and request acknowledgement.</summary>
    /// <example><code>await tests.WriteBatch_MixedAcceptance_OnlyReferencesAcceptedRecords();</code></example>
    [Fact]
    public async Task WriteBatch_MixedAcceptance_OnlyReferencesAcceptedRecords()
    {
        // Arrange
        var clock = new MetricsTestTimeProvider(); var options = new MetricsStorageOptions();
        var sut = await this.CreateProviderAsync(options, clock);
        var node = new NodeIdentityProvider().GetCurrent() with { RunId = Guid.NewGuid() };
        var writer = (await sut.OpenAsync(new(node.RunId, node, Guid.NewGuid()))).Value;
        var protocol = new MetricsStorageProtocol(sut, options);
        var resource = MetricsStorageIdentity.Hash("mixed-metadata");
        var lease = (await protocol.LeaseAsync(new(node, writer.Generation, writer.Token, resource, "metrics", options.ResourceLeaseDuration, MetricsResourceLeaseAction.Acquire, Guid.NewGuid()))).Value.Lease;
        var history = ResourceRecord(writer, clock, lease, 1) with { ExpiresAt = clock.GetUtcNow().AddDays(9).ToUnixTimeMilliseconds() };
        var checkpoint = ResourceRecord(writer, clock, lease, 20, MetricsStorageRecordKind.Checkpoint);
        (await sut.WriteBatchAsync(new(writer.WriterRunId, writer.Generation, [history, checkpoint], writer.Token))).Value.Accepted.ShouldBe(2);
        var request = Guid.NewGuid();
        (await protocol.RequestCollectionAsync(new(resource, writer.Generation, request, TimeSpan.FromSeconds(60)))).Value.ShouldBe(request);
        var beforeWriter = (await sut.ReadStateAsync(writer.Id)).Value;
        var beforeLease = (await sut.ReadStateAsync(lease.Id)).Value;
        clock.Advance(TimeSpan.FromSeconds(1));
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var records = new[]
        {
            history with { CollectionRequestId = request, ExpiresAt = clock.GetUtcNow().AddDays(30).ToUnixTimeMilliseconds() },
            checkpoint with { CaptureSequence = 10, CollectionRequestId = request, ExpiresAt = clock.GetUtcNow().AddDays(31).ToUnixTimeMilliseconds() },
            ResourceRecord(writer, clock, lease, 2) with { ResourceLeaseToken = Guid.NewGuid(), CollectionRequestId = request, ExpiresAt = clock.GetUtcNow().AddDays(32).ToUnixTimeMilliseconds() },
            ResourceRecord(writer, clock, lease, 3) with { CollectionRequestId = request, ObservedAt = now - 1000, ExpiresAt = now },
            Record(writer, clock, MetricsStorageIdentity.Hash("accepted-node"), 4) with { ExpiresAt = clock.GetUtcNow().AddDays(8).ToUnixTimeMilliseconds() }
        };
        var batch = new MetricsStorageBatch(writer.WriterRunId, writer.Generation, records, writer.Token);

        // Act
        var written = await sut.WriteBatchAsync(batch);

        // Assert
        written.IsSuccess.ShouldBeTrue(); written.Value.Accepted.ShouldBe(1);
        written.Value.Duplicates.ShouldBe(1); written.Value.Rejected.ShouldBe(2); written.Value.Expired.ShouldBe(1);
        var afterWriter = (await sut.ReadStateAsync(writer.Id)).Value;
        afterWriter.ShouldBe(beforeWriter with { LastSeenAt = now, KeepUntil = clock.GetUtcNow().Add(options.Retention).ToUnixTimeMilliseconds(), ConcurrencyVersion = afterWriter.ConcurrencyVersion });
        (await sut.ReadStateAsync(lease.Id)).Value.ShouldBe(beforeLease);

        clock.Advance(TimeSpan.FromSeconds(1));
        var accepted = ResourceRecord(writer, clock, lease, 21) with { CollectionRequestId = request, ExpiresAt = clock.GetUtcNow().AddDays(10).ToUnixTimeMilliseconds() };
        (await sut.WriteBatchAsync(new(writer.WriterRunId, writer.Generation, [accepted], writer.Token))).Value.Accepted.ShouldBe(1);
        var completedWriter = (await sut.ReadStateAsync(writer.Id)).Value;
        completedWriter.ReferencedExpiresAt.ShouldBe(accepted.ExpiresAt);
        var completedLease = (await sut.ReadStateAsync(lease.Id)).Value;
        completedLease.ShouldBe(beforeLease with { ReferencedExpiresAt = accepted.ExpiresAt, PendingRequestId = null,
            RequestedAt = null, RequestExpiresAt = null, CompletedRequestId = request, CompletedRequestAt = clock.GetUtcNow().ToUnixTimeMilliseconds(), ConcurrencyVersion = completedLease.ConcurrencyVersion });

        clock.Advance(TimeSpan.FromSeconds(1));
        var retry = await sut.WriteBatchAsync(batch);
        retry.IsSuccess.ShouldBeTrue(); retry.Value.Accepted.ShouldBe(0);
        retry.Value.Duplicates.ShouldBe(2); retry.Value.Rejected.ShouldBe(2); retry.Value.Expired.ShouldBe(1);
        (await sut.ReadStateAsync(writer.Id)).Value.ShouldBe(completedWriter);
        (await sut.ReadStateAsync(lease.Id)).Value.ShouldBe(completedLease);

        var expiredRequest = Guid.NewGuid();
        (await protocol.RequestCollectionAsync(new(resource, writer.Generation, expiredRequest, TimeSpan.FromSeconds(1)))).Value.ShouldBe(expiredRequest);
        var pendingLease = (await sut.ReadStateAsync(lease.Id)).Value;
        clock.Advance(TimeSpan.FromSeconds(2));
        var late = ResourceRecord(writer, clock, lease, 22) with { CollectionRequestId = expiredRequest, ExpiresAt = clock.GetUtcNow().AddDays(11).ToUnixTimeMilliseconds() };
        (await sut.WriteBatchAsync(new(writer.WriterRunId, writer.Generation, [late], writer.Token))).Value.Accepted.ShouldBe(1);
        var lateLease = (await sut.ReadStateAsync(lease.Id)).Value;
        lateLease.ShouldBe(pendingLease with { ReferencedExpiresAt = late.ExpiresAt, ConcurrencyVersion = lateLease.ConcurrencyVersion });
    }

    /// <summary>Closes the native owner before removing the test's file.</summary>
    /// <example><code>await fixture.DisposeAsync();</code></example>
    public async ValueTask DisposeAsync()
    {
        if (this.host is not null) await this.host.DisposeAsync();
        this.directory.Delete(true);
    }

    private static MetricsStorageRecord ResourceRecord(MetricsStorageState writer, TimeProvider clock, MetricsStorageState lease, int sequence,
        MetricsStorageRecordKind kind = MetricsStorageRecordKind.History)
    {
        var owner = MetricsOwner.ForResource(lease.ResourceId);
        var stream = MetricsStorageIdentity.OwnedStream(MetricsStorageIdentity.Hash("metadata", sequence.ToString(CultureInfo.InvariantCulture)), owner);
        return Record(writer, clock, stream, sequence, kind) with
        {
            OwnershipKind = owner.Kind, OwnerKey = owner.Key, NodeId = string.Empty, NodeKey = string.Empty,
            RunId = Guid.Empty, ResourceId = owner.ResourceId, ResourceLeaseToken = lease.Token, ResourceLeaseFence = lease.Fence
        };
    }
}
