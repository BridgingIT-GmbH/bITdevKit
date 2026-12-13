// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework;

using System.Diagnostics;
using Application.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

/// <summary>Includes two independent SQL-connected collectors and durable publication in foreground-impact qualification.</summary>
/// <example><code>await using var nodes = new StorageUsageResourceLoadScope(proof);</code></example>
public sealed class StorageUsageResourceLoadScope(StorageUsageProofScope proof) : IAsyncDisposable
{
    /// <summary>Identifies the native sampling connection in database blocker evidence.</summary>
    /// <example><code>var name = StorageUsageResourceLoadScope.CollectorApplicationName;</code></example>
    public const string CollectorApplicationName = "BDK.StorageUsage.Proof.Collector";

    /// <summary>Identifies only the independent nodes' publication and lease connections.</summary>
    /// <example><code>var name = StorageUsageResourceLoadScope.PublisherApplicationName;</code></example>
    public const string PublisherApplicationName = "BDK.StorageUsage.Proof.Publisher";

    private readonly ServiceProvider first = CreateNode(proof, "usage_load_a");
    private readonly ServiceProvider second = CreateNode(proof, "usage_load_b");
    private readonly Dictionary<string, (ServiceProvider Owner, string Feature, MetricsResourceAuthority Authority)> owners = [];
    private readonly Dictionary<ServiceProvider, long> capturedAt = [];
    private readonly Dictionary<ServiceProvider, long> flushedAt = [];
    private readonly List<double> publicationCosts = [];
    private readonly List<double> captureCosts = [];
    private readonly List<double> flushCosts = [];

    /// <summary>Returns bounded diagnostic timings for estimation, source capture, and durable publication.</summary>
    /// <example><code>var costs = nodes.GetPublicationCosts();</code></example>
    public object GetPublicationCosts() => new
    {
        EstimateAndPublish = Cost(this.publicationCosts), Capture = Cost(this.captureCosts), Flush = Cost(this.flushCosts)
    };

    /// <summary>Gets measured-window captures that successfully admitted additional queued records.</summary>
    /// <example><code>nodes.CaptureCount.ShouldBeGreaterThan(0);</code></example>
    public int CaptureCount { get; private set; }

    /// <summary>Gets measured-window flushes with a provider receipt accepting at least one record.</summary>
    /// <example><code>nodes.FlushCount.ShouldBeGreaterThan(0);</code></example>
    public int FlushCount { get; private set; }

    /// <summary>Gets additional records admitted by measured-window source captures.</summary>
    /// <example><code>nodes.CapturedRecords.ShouldBeGreaterThan(0);</code></example>
    public long CapturedRecords { get; private set; }

    /// <summary>Gets records accepted by committed provider writes during measured-window flushes.</summary>
    /// <example><code>nodes.AcceptedRecords.ShouldBeGreaterThan(0);</code></example>
    public long AcceptedRecords { get; private set; }

    /// <summary>Gets measured-window committed provider batches accepting at least one record.</summary>
    /// <example><code>nodes.WriteBatches.ShouldBeGreaterThan(0);</code></example>
    public int WriteBatches { get; private set; }

    /// <summary>Admits exactly one collector and verifies that the peer cannot sample the same physical resource.</summary>
    /// <example><code>var authority = await nodes.AcquireAsync(descriptor, token);</code></example>
    public async Task<MetricsResourceAuthority> AcquireAsync(StorageUsageProviderDescriptor descriptor, CancellationToken token)
    {
        var feature = descriptor.Feature == StorageUsageFeature.Documents ? "documentstorage" : descriptor.Feature == StorageUsageFeature.Blobs ? "blobstorage" : "filestorage";
        var resource = MetricsStorageIdentity.Hash(feature, descriptor.PhysicalStoreKey);
        var authorities = await Task.WhenAll(this.first.GetRequiredService<MetricsResourceCoordinator>().AcquireAsync(resource, feature, token),
            this.second.GetRequiredService<MetricsResourceCoordinator>().AcquireAsync(resource, feature, token));
        authorities.Count(authority => authority is not null).ShouldBe(1);
        var selected = authorities[0] is not null ? 0 : 1;
        this.owners[resource] = (selected == 0 ? this.first : this.second, feature, authorities[selected]);
        return authorities[selected];
    }

    /// <summary>Publishes under the original capture authority and applies the configured background flush interval.</summary>
    /// <param name="capture">The completed native capture.</param>
    /// <param name="authority">The authority originally admitted for the capture.</param>
    /// <param name="measured">Whether this publication started after foreground warmup.</param>
    /// <param name="token">The collection deadline.</param>
    /// <example><code>await nodes.PublishAsync(capture, authority, measured: true, token);</code></example>
    public async Task PublishAsync(StorageUsageCapture capture, MetricsResourceAuthority authority, bool measured, CancellationToken token)
    {
        var owner = this.owners[authority.ResourceId].Owner;
        var current = owner.GetRequiredService<MetricsResourceCoordinator>().GetAuthority(authority.ResourceId);
        if (current?.Token != authority.Token || current.Fence != authority.Fence) return;
        var receipt = owner.GetRequiredService<WriteReceiptProvider>();
        if (measured) receipt.BeginMeasurement(capture.StartedAt);
        var started = Stopwatch.GetTimestamp();
        owner.GetRequiredService<StorageUsageSnapshotService>().Publish(StorageUsageEstimator.Estimate(capture, new()), authority);
        Observe(this.publicationCosts, started);
        var writer = owner.GetRequiredService<MetricsStorageCoordinator>();
        var options = owner.GetRequiredService<MetricsStorageOptions>();
        if (!this.capturedAt.TryGetValue(owner, out var captured) || Stopwatch.GetElapsedTime(captured) >= options.CaptureInterval)
        {
            var before = writer.GetStatus();
            started = Stopwatch.GetTimestamp();
            await writer.CaptureAsync(token);
            Observe(this.captureCosts, started);
            this.capturedAt[owner] = Stopwatch.GetTimestamp();
            var after = writer.GetStatus();
            after.Failure.ShouldBeNull();
            if (measured && !token.IsCancellationRequested && after.Pending > before.Pending)
            {
                this.CaptureCount++;
                this.CapturedRecords += after.Pending - before.Pending;
            }
        }

        if (!this.flushedAt.TryGetValue(owner, out var previous) || Stopwatch.GetElapsedTime(previous) >= options.FlushInterval)
        {
            var acceptedBefore = receipt.AcceptedRecords;
            var batchesBefore = receipt.WriteBatches;
            started = Stopwatch.GetTimestamp();
            await writer.FlushAsync(token);
            Observe(this.flushCosts, started);
            this.flushedAt[owner] = Stopwatch.GetTimestamp();
            if (measured && !token.IsCancellationRequested && receipt.AcceptedRecords > acceptedBefore)
            {
                this.FlushCount++;
                this.AcceptedRecords += receipt.AcceptedRecords - acceptedBefore;
                this.WriteBatches += receipt.WriteBatches - batchesBefore;
            }
        }

        writer.GetStatus().Failure.ShouldBeNull();
    }

    /// <summary>Releases only this fixture's active resource leases before disposing its independent node services.</summary>
    /// <example><code>await nodes.DisposeAsync();</code></example>
    public async ValueTask DisposeAsync()
    {
        foreach (var item in this.owners.Values)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var writer = item.Owner.GetRequiredService<MetricsStorageCoordinator>();
            var state = await writer.GetSessionAsync(timeout.Token);
            if (state.IsSuccess)
                await item.Owner.GetRequiredService<MetricsStorageProtocol>().LeaseAsync(new(writer.Node, state.Value.Generation, state.Value.Token,
                    item.Authority.ResourceId, item.Feature, TimeSpan.FromSeconds(30), MetricsResourceLeaseAction.Release, item.Authority.Token, item.Authority.Fence), timeout.Token);
        }

        await this.second.DisposeAsync(); await this.first.DisposeAsync();
    }

    private static void Observe(List<double> values, long started)
    {
        if (values.Count < 1024) values.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }

    private static object Cost(List<double> values)
    {
        var sorted = values.Order().ToArray();
        return new { Count = sorted.Length, TotalMilliseconds = sorted.Sum(), P95Milliseconds = sorted.Length == 0 ? 0 : sorted[(int)((sorted.Length - 1) * .95)] };
    }

    private static ServiceProvider CreateNode(StorageUsageProofScope proof, string nodeId) => proof.CreateNode(nodeId, PublisherApplicationName, services =>
    {
        var registration = services.Last(item => item.ServiceType == typeof(IMetricsStorageProvider));
        services.RemoveAll<IMetricsStorageProvider>();
        services.AddSingleton(provider => new WriteReceiptProvider((IMetricsStorageProvider)(registration.ImplementationInstance
            ?? registration.ImplementationFactory?.Invoke(provider)
            ?? ActivatorUtilities.CreateInstance(provider, registration.ImplementationType))));
        services.AddSingleton<IMetricsStorageProvider>(provider => provider.GetRequiredService<WriteReceiptProvider>());
    });

    /// <summary>Observes committed background write receipts while preserving the configured provider path.</summary>
    /// <param name="inner">The original EF-connected metrics provider.</param>
    /// <example><code>var receipts = new WriteReceiptProvider(provider);</code></example>
    public sealed class WriteReceiptProvider(IMetricsStorageProvider inner) : IMetricsStorageProvider
    {
        private long measuredFrom = long.MaxValue;

        /// <summary>Gets a conservative count of measured observations accepted by successful provider writes.</summary>
        /// <example><code>receipts.AcceptedRecords.ShouldBeGreaterThan(0);</code></example>
        public long AcceptedRecords { get; private set; }

        /// <summary>Gets successful committed batches that accepted at least one record.</summary>
        /// <example><code>receipts.WriteBatches.ShouldBeGreaterThan(0);</code></example>
        public int WriteBatches { get; private set; }

        /// <summary>Excludes warmup observations from subsequent committed write evidence.</summary>
        /// <param name="from">The first measured native capture's start time for this node.</param>
        /// <example><code>receipts.BeginMeasurement(capture.StartedAt);</code></example>
        public void BeginMeasurement(DateTimeOffset from)
        {
            if (this.measuredFrom == long.MaxValue) this.measuredFrom = from.ToUnixTimeMilliseconds();
        }

        /// <inheritdoc />
        /// <example><code>var scope = receipts.Capabilities.Scope;</code></example>
        public MetricsStorageCapabilities Capabilities => inner.Capabilities;

        /// <inheritdoc />
        /// <example><code>await receipts.OpenAsync(request, token);</code></example>
        public Task<Result<MetricsStorageState>> OpenAsync(MetricsStorageOpenRequest request, CancellationToken cancellationToken = default) => inner.OpenAsync(request, cancellationToken);

        /// <inheritdoc />
        /// <example><code>await receipts.WriteBatchAsync(batch, token);</code></example>
        public async Task<Result<MetricsStorageWriteResult>> WriteBatchAsync(MetricsStorageBatch batch, CancellationToken cancellationToken = default)
        {
            var result = await inner.WriteBatchAsync(batch, cancellationToken);
            if (result.IsSuccess && result.Value.Accepted > 0)
            {
                // Receipts do not identify individual accepted records. Subtract every warmup candidate
                // so mixed batches, duplicates, or rejections can only undercount measured persistence.
                var warmup = batch.Records.Count(record => record.ObservedAt < this.measuredFrom);
                var accepted = Math.Max(0, result.Value.Accepted - warmup);
                if (accepted > 0)
                {
                    this.AcceptedRecords += accepted;
                    this.WriteBatches++;
                }
            }

            return result;
        }

        /// <inheritdoc />
        /// <example><code>await receipts.ReadCheckpointsAsync(query, token);</code></example>
        public Task<Result<MetricsStoragePage>> ReadCheckpointsAsync(MetricsCheckpointQuery query, CancellationToken cancellationToken = default) => inner.ReadCheckpointsAsync(query, cancellationToken);

        /// <inheritdoc />
        /// <example><code>await receipts.ReadHistoryAsync(query, token);</code></example>
        public Task<Result<MetricsStoragePage>> ReadHistoryAsync(MetricsHistoryQuery query, CancellationToken cancellationToken = default) => inner.ReadHistoryAsync(query, cancellationToken);

        /// <inheritdoc />
        /// <example><code>await receipts.ClearAsync(request, token);</code></example>
        public Task<Result<MetricsStorageState>> ClearAsync(MetricsStorageClearRequest request, CancellationToken cancellationToken = default) => inner.ClearAsync(request, cancellationToken);

        /// <inheritdoc />
        /// <example><code>await receipts.SweepAsync(request, token);</code></example>
        public Task<Result<MetricsStorageSweepResult>> SweepAsync(MetricsStorageSweepRequest request, CancellationToken cancellationToken = default) => inner.SweepAsync(request, cancellationToken);

        /// <inheritdoc />
        /// <example><code>await receipts.ReadStateAsync(key, token);</code></example>
        public Task<Result<MetricsStorageState>> ReadStateAsync(string key, CancellationToken cancellationToken = default) => inner.ReadStateAsync(key, cancellationToken);

        /// <inheritdoc />
        /// <example><code>await receipts.CompareExchangeStateAsync(next, expectedVersion, token);</code></example>
        public Task<Result<bool>> CompareExchangeStateAsync(MetricsStorageState next, Guid? expectedVersion, CancellationToken cancellationToken = default) => inner.CompareExchangeStateAsync(next, expectedVersion, cancellationToken);

        /// <inheritdoc />
        /// <example><code>await receipts.ReadStatesAsync(query, token);</code></example>
        public Task<Result<MetricsStorageStatePage>> ReadStatesAsync(MetricsStateQuery query, CancellationToken cancellationToken = default) => inner.ReadStatesAsync(query, cancellationToken);

        /// <inheritdoc />
        /// <example><code>await receipts.GetUtcNowAsync(token);</code></example>
        public Task<Result<long>> GetUtcNowAsync(CancellationToken cancellationToken = default) => inner.GetUtcNowAsync(cancellationToken);
    }
}
