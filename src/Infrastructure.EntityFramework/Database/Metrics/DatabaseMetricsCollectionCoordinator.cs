// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

using DevKitMetrics = BridgingIT.DevKit.Common.Metrics;

/// <summary>Schedules independently due groups under the resource lease captured before a read.</summary>
/// <example><code>await coordinator.CollectAsync(resourceId, token);</code></example>
public sealed class DatabaseMetricsCollectionCoordinator
{
    private readonly Dictionary<string, Slot> slots = [];
    private readonly MetricsResourceCoordinator resources;
    private readonly DatabaseMetricsSnapshotService snapshots;
    private readonly IMetricsControl control;
    private readonly TimeProvider clock;
    private readonly ILogger<DatabaseMetricsCollectionCoordinator> logger;
    private readonly MetricsHealthRegistry health;

    /// <summary>Registers eligible identities with the existing lease renewal worker without opening a connection.</summary>
    /// <example><code>var coordinator = services.GetRequiredService&lt;DatabaseMetricsCollectionCoordinator&gt;();</code></example>
    public DatabaseMetricsCollectionCoordinator(DatabaseMetricsRegistry registry, MetricsResourceCoordinator resources,
        DatabaseMetricsSnapshotService snapshots, IMetricsControl control, TimeProvider clock, ILogger<DatabaseMetricsCollectionCoordinator> logger,
        MetricsHealthRegistry health = null)
    {
        this.resources = resources;
        this.snapshots = snapshots;
        this.control = control;
        this.clock = clock;
        this.logger = logger;
        this.health = health;

        foreach (var target in registry.Targets)
        {
            var id = target.Descriptor.ResourceId;
            try
            {
                resources.Register(id, DatabaseMetricCatalog.Feature);
                var slot = new Slot(target);
                this.slots.Add(id, slot);
                var descriptor = target.Descriptor;
                if (slot.HasRates) health?.RegisterGroup(slot.Rates, descriptor.CollectionInterval, descriptor.DisplayName);
                if (slot.HasSizes) health?.RegisterGroup(slot.Sizes, descriptor.SizeInterval, descriptor.DisplayName);
            }
            catch (InvalidOperationException)
            {
                logger.LogWarning("[{LogKey}] database metrics registration unavailable for {ResourceId}", DevKitMetrics.LogKey, id);
            }
        }

        if (this.slots.Count > 0) resources.OnRequested(DatabaseMetricCatalog.Feature, this.RequestCollection);
    }

    /// <summary>Returns the fixed local resource set with on-demand work first.</summary>
    /// <example><code>foreach (var id in coordinator.GetResources()) await coordinator.CollectAsync(id, token);</code></example>
    public IEnumerable<string> GetResources() => this.slots.OrderByDescending(pair => Volatile.Read(ref pair.Value.Pending))
        .Select(pair => pair.Key);

    /// <summary>Coalesces a marker into the next background attempt.</summary>
    /// <example><code>var queued = coordinator.RequestCollection(resourceId);</code></example>
    public bool RequestCollection(string resourceId)
    {
        if (!this.slots.TryGetValue(resourceId, out var slot) || this.resources.GetAuthority(resourceId) is null) return false;
        Interlocked.Exchange(ref slot.Pending, 1);
        return true;
    }

    /// <summary>Reads due groups at most once per resource. Other resources can progress while a connection is busy.</summary>
    /// <example><code>await coordinator.CollectAsync(resourceId, token);</code></example>
    public async Task CollectAsync(string resourceId, CancellationToken cancellationToken = default)
    {
        if (!this.slots.TryGetValue(resourceId, out var slot) || Interlocked.Exchange(ref slot.Running, 1) != 0) return;
        try
        {
            var authority = this.resources.GetAuthority(resourceId);
            if (authority is null) return;
            var state = this.control.GetState();
            var epoch = (authority.Token, authority.Fence, authority.Generation, state.CollectionVersion, state.StorageVersion);
            if (slot.Epoch != epoch)
            {
                slot.Calculator.Reset();
                slot.LastRate = slot.LastSize = null;
                slot.Epoch = epoch;
            }

            var descriptor = slot.Target.Descriptor;
            var stamp = this.clock.GetTimestamp();
            var manual = Volatile.Read(ref slot.Pending) != 0 && authority.CollectionRequestId.HasValue;
            var rates = slot.HasRates && (manual || slot.LastRate is null ||
                this.clock.GetElapsedTime(slot.LastRate.Value, stamp) >= descriptor.CollectionInterval);
            var sizes = slot.HasSizes && (manual || slot.LastSize is null ||
                this.clock.GetElapsedTime(slot.LastSize.Value, stamp) >= descriptor.SizeInterval);
            if (!rates && !sizes) return;

            using var collection = this.control.TryBeginOperation(MetricsActivity.Collection);
            using var storage = this.control.TryBeginOperation(MetricsActivity.Storage);
            if (collection is null || storage is null || !Current() || cancellationToken.IsCancellationRequested) return;
            if (rates) slot.LastRate = stamp;
            if (sizes) slot.LastSize = stamp;
            var request = new DatabaseMetricsReadRequest(descriptor, rates, sizes, slot.Target.Timeout, this.clock)
            {
                CpuCapacityCores = slot.Target.CpuCapacityCores
            };
            var rateAttempt = rates ? this.health?.BeginAttempt(slot.Rates, authority) : null;
            var sizeAttempt = sizes ? this.health?.BeginAttempt(slot.Sizes, authority) : null;
            IReadOnlyList<DatabaseMetricValue> measured;
            try
            {
                var result = await this.ReadAsync(slot, request, cancellationToken).ConfigureAwait(false);
                if (!Current() || cancellationToken.IsCancellationRequested) return;
                measured = slot.Calculator.Calculate(result);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
            {
                // Finish only this worker's still-open receipts before releasing the slot to another attempt.
                if (Current() && !cancellationToken.IsCancellationRequested)
                {
                    if (rateAttempt is not null) this.health.CompleteAttempt(rateAttempt, null, "read-failed");
                    if (sizeAttempt is not null) this.health.CompleteAttempt(sizeAttempt, null, "read-failed");
                }

                throw;
            }

            if (!Current() || cancellationToken.IsCancellationRequested) return;
            DatabaseMetricsHealth.Complete(this.health, rateAttempt, descriptor, measured, sizes: false);
            DatabaseMetricsHealth.Complete(this.health, sizeAttempt, descriptor, measured, sizes: true);
            var sample = new DatabaseMetricsSnapshot(descriptor, this.clock.GetUtcNow(), rates, sizes, measured);
            this.snapshots.Publish(sample, manual ? authority : authority with { CollectionRequestId = null }, state);
            // A pause or clear can discard an in-flight read. Consume the marker only after publication.
            if (manual && this.resources.GetAuthority(resourceId)?.CollectionRequestId == authority.CollectionRequestId)
                Interlocked.Exchange(ref slot.Pending, 0);

            try
            {
                this.logger.LogTrace("[{LogKey}] published database metrics (resourceId={ResourceId}, rates={Rates}, sizes={Sizes})",
                    DevKitMetrics.LogKey, resourceId, rates, sizes);
            }
            catch (Exception)
            {
                // A logging failure must not turn a published snapshot into a failed read.
            }

            bool Current()
            {
                var current = this.resources.GetAuthority(resourceId);
                var controls = this.control.GetState();
                return current is not null && (current.Token, current.Fence, current.Generation, controls.CollectionVersion, controls.StorageVersion) == epoch;
            }
        }
        finally
        {
            Volatile.Write(ref slot.Running, 0);
        }
    }

    private async Task<DatabaseMetricsReadResult> ReadAsync(Slot slot, DatabaseMetricsReadRequest request, CancellationToken cancellationToken)
    {
        try
        {
            slot.Reader ??= slot.Target.CreateReader();
            return await slot.Reader.ReadAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            this.logger.LogWarning("[{LogKey}] database metrics read unavailable for {ResourceId}", DevKitMetrics.LogKey, request.Descriptor.ResourceId);
            return DatabaseMetricsReadResult.Failed(request, exception is OperationCanceledException ? "timeout" : "read-failed");
        }
    }

    private sealed class Slot(DatabaseMetricsTarget target)
    {
        public readonly DatabaseMetricsTarget Target = target;

        public readonly DatabaseMetricsCalculator Calculator = new();

        public readonly MetricsGroupKey Rates = new(target.Descriptor.Scope, "rates", target.Descriptor.ResourceId);

        public readonly MetricsGroupKey Sizes = new(target.Descriptor.Scope, "sizes", target.Descriptor.ResourceId);

        public readonly bool HasRates = DatabaseMetricCatalog.GetDefinitions(target.Descriptor.Provider, target.Descriptor.Scope).Any(f => !f.IsSize);

        public readonly bool HasSizes = DatabaseMetricCatalog.GetDefinitions(target.Descriptor.Provider, target.Descriptor.Scope).Any(f => f.IsSize);

        public IDatabaseMetricsReader Reader;

        public int Pending;

        public int Running;

        public long? LastRate;

        public long? LastSize;

        public (Guid, long, long, long, long) Epoch;
    }
}
