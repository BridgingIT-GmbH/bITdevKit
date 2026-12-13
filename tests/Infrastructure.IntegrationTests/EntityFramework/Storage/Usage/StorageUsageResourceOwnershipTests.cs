// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework;

using Application.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static StorageUsageProofScope;

/// <summary>Exercises shared SQL collection from independent node services without Broadcasting.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~StorageUsageResourceOwnershipTests</code></example>
[Collection("Storage usage scale")]
public sealed class StorageUsageResourceOwnershipTests
{
    /// <summary>A non-owner queues a background request, reads the owner's publication, and takes over with a higher fence.</summary>
    /// <example><code>await tests.NonOwnerRequest_PublicationAndTakeover_UsesOneCollector("postgres", StorageUsageFeature.Documents);</code></example>
    [Theory]
    [InlineData("postgres", StorageUsageFeature.Documents)]
    [InlineData("sqlserver", StorageUsageFeature.Documents)]
    [InlineData("postgres", StorageUsageFeature.Blobs)]
    [InlineData("sqlserver", StorageUsageFeature.Blobs)]
    [InlineData("postgres", StorageUsageFeature.Files)]
    [InlineData("sqlserver", StorageUsageFeature.Files)]
    public async Task NonOwnerRequest_PublicationAndTakeover_UsesOneCollector(string engine, StorageUsageFeature feature)
    {
        await using var proof = await CreateAsync(engine, files: feature == StorageUsageFeature.Files, metrics: true, fastRenewal: true);
        await SeedAsync(proof.Services, feature);
        await using var first = proof.CreateNode("usage_a");
        await using var second = proof.CreateNode("usage_b");
        var a = new CountedProvider(await AdapterAsync(first, feature));
        var b = new CountedProvider(await AdapterAsync(second, feature));
        var owner = Collector(first, a); var follower = Collector(second, b);
        (await owner.PrepareAsync(feature)).ShouldBeTrue();
        (await follower.PrepareAsync(feature)).ShouldBeTrue();
        var descriptor = (await a.DescribeAsync()).Value;
        var featureName = feature == StorageUsageFeature.Documents ? "documentstorage" : feature == StorageUsageFeature.Blobs ? "blobstorage" : "filestorage";
        var resource = MetricsStorageIdentity.Hash(featureName, descriptor.PhysicalStoreKey);
        var resourcesA = first.GetRequiredService<MetricsResourceCoordinator>();
        var resourcesB = second.GetRequiredService<MetricsResourceCoordinator>();
        var original = resourcesA.GetAuthority(resource);
        original.ShouldNotBeNull(); resourcesB.GetAuthority(resource).ShouldBeNull();
        var queued = 0;
        owner.OnRequested(feature, () => { queued++; return true; });
        var request = await resourcesB.RequestCollectionAsync(featureName);
        request.IsSuccess.ShouldBeTrue();
        a.Calls.ShouldBe(0); b.Calls.ShouldBe(0);
        await Task.Delay(5);
        await resourcesA.RenewAsync(); queued.ShouldBe(1);
        await Task.WhenAll(owner.CollectAsync(feature, new()), follower.CollectAsync(feature, new()));
        a.Calls.ShouldBe(1); b.Calls.ShouldBe(0);
        var writerA = first.GetRequiredService<MetricsStorageCoordinator>();
        await writerA.CaptureAsync(force: true); await writerA.FlushAsync(force: true);
        writerA.GetStatus().Pending.ShouldBe(0);
        await resourcesA.RenewAsync();
        await AssertHealthAsync(second, writerA.Node, original, featureName);
        var reader = second.GetRequiredService<IMetricsStorageQueryService>();
        var selection = new MetricsStorageReadQuery(new("usage_b"), ["storage_usage"]);
        var retained = await reader.ReadAsync(selection);
        retained.IsSuccess.ShouldBeTrue(); retained.Value.Checkpoints.ShouldNotBeEmpty();
        var originalPoints = retained.Value.Checkpoints.ToDictionary(point => point.Id);
        retained.Value.Checkpoints.ShouldAllBe(point => point.OwnershipKind == MetricsOwnershipKind.SharedResource && point.ResourceId == resource);
        var projected = StorageUsageSnapshotService.Project(retained.Value.Checkpoints, TimeProvider.System, second).GetSnapshot(feature);
        projected.Sources.ShouldHaveSingleItem(); projected.PhysicalSize.TotalBytes.ShouldNotBeNull();
        var store = first.GetRequiredService<IMetricsStorageProvider>();
        var state = (await writerA.GetSessionAsync()).Value;
        (await store.ReadStateAsync(MetricsStorageIdentity.ResourceStateId(resource))).Value.CompletedRequestId.ShouldBe(request.Value.RequestId);
        var protocol = first.GetRequiredService<MetricsStorageProtocol>();
        var released = await protocol.LeaseAsync(new(writerA.Node, state.Generation, state.Token, resource, featureName, TimeSpan.FromSeconds(30), MetricsResourceLeaseAction.Release, original.Token, original.Fence));
        released.IsSuccess.ShouldBeTrue();
        await Task.Delay(5);
        var successor = await resourcesB.AcquireAsync(resource, featureName);
        successor.ShouldNotBeNull(); successor.Fence.ShouldBeGreaterThan(original.Fence);
        await resourcesA.RenewAsync(); resourcesA.GetAuthority(resource).ShouldBeNull();
        await Task.WhenAll(owner.CollectAsync(feature, new()), follower.CollectAsync(feature, new()));
        a.Calls.ShouldBe(1); b.Calls.ShouldBe(1);
        var writerB = second.GetRequiredService<MetricsStorageCoordinator>();
        await writerB.CaptureAsync(force: true); await writerB.FlushAsync(force: true);
        writerB.GetStatus().Pending.ShouldBe(0);
        first.GetRequiredService<IMetricsControl>().Disable(MetricsActivity.Collection);
        await resourcesB.RenewAsync();
        await AssertHealthAsync(first, writerB.Node, successor, featureName);
        a.Calls.ShouldBe(1);
        b.Calls.ShouldBe(1);
        reader.Invalidate(); retained = await reader.ReadAsync(selection);
        var latestAttempt = retained.Value.Checkpoints.Where(point => point.MetricName == "usage_source" || point.ScopeKind == MetricsStorageScopeKind.Feature).ToArray();
        latestAttempt.ShouldNotBeEmpty();
        latestAttempt.ShouldAllBe(point => point.CollectedByRunId == writerB.Node.RunId && point.ResourceLeaseFence == successor.Fence);
        // Native samples may miss a small scope. Its retained observation keeps its original authority and timestamp.
        foreach (var previous in retained.Value.Checkpoints.Where(point => point.CollectedByRunId != writerB.Node.RunId))
        {
            previous.ShouldBe(originalPoints[previous.Id]);
        }

        StorageUsageSnapshotService.Project(retained.Value.Checkpoints, TimeProvider.System, second).GetSnapshot(feature).Sources.ShouldHaveSingleItem();
    }

    private static StorageUsageCollectionCoordinator Collector(IServiceProvider services, IStorageUsageProvider provider) => new([provider],
        services.GetRequiredService<IStorageUsageSnapshotWriter>(), services.GetRequiredService<TimeProvider>(), NullLogger<StorageUsageCollectionCoordinator>.Instance,
        services.GetRequiredService<StorageUsageMetricsPublisher>(), control: services.GetRequiredService<IMetricsControl>(),
        resources: services.GetRequiredService<MetricsResourceCoordinator>(), health: services.GetRequiredService<MetricsHealthRegistry>());

    private static async Task AssertHealthAsync(IServiceProvider viewer, NodeRun owner, MetricsResourceAuthority authority, string feature)
    {
        var local = viewer.GetRequiredService<MetricsStorageCoordinator>().Node;
        var health = viewer.GetRequiredService<IMetricsHealthQueryService>();
        var choices = new MetricsViewSelection[]
        {
            new(local.NodeId), new(owner.NodeId), new(local.NodeId, local.RunId), new(owner.NodeId, owner.RunId), new(AllNodes: true)
        };
        foreach (var selection in choices)
        {
            var result = await health.ReadAsync(selection);
            result.IsSuccess.ShouldBeTrue();
            var entry = result.Value.Owners.Single(item => item.ResourceId == authority.ResourceId);
            entry.RunId.ShouldBe(owner.RunId);
            entry.Fence.ShouldBe(authority.Fence);
            entry.Active.ShouldBeTrue();
            entry.Report.ShouldNotBeNull();
            var group = entry.Report.Groups.ShouldHaveSingleItem();
            group.Key.ShouldBe(new MetricsGroupKey(feature, "usage", authority.ResourceId));
            group.State.ShouldBe(MetricsHealthState.Healthy);
            group.LastSuccessAtUtc.ShouldNotBeNull();
        }
    }

    private static async Task<IStorageUsageProvider> AdapterAsync(IServiceProvider services, StorageUsageFeature feature)
    {
        foreach (var adapter in services.GetServices<IStorageUsageProvider>().Concat(services.GetServices<IStorageUsageProviderSource>().SelectMany(source => source.GetProviders())))
            if ((await adapter.DescribeAsync()).Value.Feature == feature) return adapter;
        throw new InvalidOperationException("Usage adapter unavailable.");
    }

    private static async Task SeedAsync(IServiceProvider services, StorageUsageFeature feature)
    {
        for (var index = 0; index < 32; index++)
        {
            if (feature == StorageUsageFeature.Documents)
                (await services.GetRequiredService<IDocumentStoreClientFactory>().CreateClient<UsageDocument>("default").UpsertAsync(new("archive", index.ToString()), new() { Text = new string('a', 1024) })).IsSuccess.ShouldBeTrue();
            else if (feature == StorageUsageFeature.Blobs)
                (await services.GetRequiredService<IBlobStoreClientFactory>().CreateClient("archive").UploadAsync(new() { Key = new("archive", index.ToString()), Content = new MemoryStream(new byte[128]) })).IsSuccess.ShouldBeTrue();
            else
            {
                using var content = new MemoryStream(new byte[128]);
                (await services.GetRequiredService<IFileStorageProviderFactory>().CreateProvider("archive").WriteFileAsync($"parent/item-{index}.bin", content)).IsSuccess.ShouldBeTrue();
            }
        }
    }

    private sealed class CountedProvider(IStorageUsageProvider provider) : IStorageUsageProvider
    {
        private int calls;

        public int Calls => Volatile.Read(ref this.calls);

        public Task<Result<StorageUsageProviderDescriptor>> DescribeAsync(CancellationToken cancellationToken = default) => provider.DescribeAsync(cancellationToken);

        public Task<Result<StorageUsageCapture>> CaptureAsync(StorageUsageCollectionOptions options, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref this.calls);
            return provider.CaptureAsync(options, cancellationToken);
        }
    }
}
