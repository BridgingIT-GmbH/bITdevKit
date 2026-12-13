// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

using System.Text.Json;

/// <summary>Keeps the latest approved snapshot and bounded pending observations for each local reader.</summary>
/// <example><code>var pending = snapshots.Capture(clock.GetUtcNow());</code></example>
public sealed class DatabaseMetricsSnapshotService(MetricsStorageOptions options) : IMetricsStorageSource, IMetricsHistoryProjector
{
    /// <inheritdoc />
    public bool TryProject(MetricsStorageRecord record, out IReadOnlyList<MetricsHistoryField> fields)
    {
        fields = MetricsHistoryField.Database(record);
        return fields.Count > 0;
    }

    private readonly object gate = new();
    private readonly Dictionary<string, Sample> latest = [];
    private readonly Dictionary<string, Queue<MetricsStorageObservation>> pending = [];

    /// <inheritdoc />
    public string SourceKey => DatabaseMetricCatalog.SourceKey;

    /// <summary>Updates just the attempted fields. Only the checkpoint carries the last good value through a transient failure.</summary>
    /// <example><code>snapshots.Publish(sample, authority, control.GetState());</code></example>
    public void Publish(DatabaseMetricsSnapshot sample, MetricsResourceAuthority authority, MetricsControlState state)
    {
        var id = sample.Descriptor.ResourceId;
        if (id != authority.ResourceId) throw new ArgumentException("Measurement ownership mismatch.", nameof(authority));
        var owner = MetricsOwner.ForResource(id);
        var stream = MetricsStorageIdentity.Hash(this.SourceKey, id);
        MetricsStorageObservation Create(DatabaseMetricsSnapshot snapshot, MetricsStorageRecordKind kind) =>
            new(stream, DatabaseMetricCatalog.Feature, kind, sample.AttemptedAtUtc, JsonSerializer.Serialize(snapshot),
                PhysicalSourceKey: id, Owner: owner, ResourceLeaseToken: authority.Token, ResourceLeaseFence: authority.Fence,
                CollectionRequestId: authority.CollectionRequestId, CapturedGeneration: authority.Generation,
                CapturedCollectionVersion: state.CollectionVersion);

        lock (this.gate)
        {
            this.latest.TryGetValue(id, out var previous);
            var sameOwner = previous is not null && previous.HasAuthority(authority);
            var values = sameOwner ? previous.Snapshot.Values.ToDictionary(v => v.Name) : [];
            foreach (var value in sample.Values)
            {
                if (value.Reason is "timeout" or "busy" or "read-failed" &&
                    values.TryGetValue(value.Name, out var last) && last.Value.HasValue)
                    values[value.Name] = last with { State = "stale", Reason = value.Reason };
                else values[value.Name] = value;
            }

            var checkpoint = sample with { Values = values.Values.ToArray() };
            this.latest[id] = new(checkpoint, Create(checkpoint, MetricsStorageRecordKind.Checkpoint), state.StorageVersion);
            if (!this.pending.TryGetValue(id, out var queue)) this.pending[id] = queue = new();
            if (!sameOwner) queue.Clear();
            if (queue.Count >= options.HistoryPoints) queue.Dequeue();
            queue.Enqueue(Create(sample, MetricsStorageRecordKind.History));
        }
    }

    /// <summary>Returns a cached checkpoint only under the same lease and control versions.</summary>
    /// <example><code>var view = snapshots.GetCurrent(authority, state);</code></example>
    public DatabaseMetricsSnapshot GetCurrent(MetricsResourceAuthority authority, MetricsControlState state)
    {
        lock (this.gate)
            return this.latest.TryGetValue(authority.ResourceId, out var sample) && sample.HasAuthority(authority)
                && sample.Checkpoint.CapturedCollectionVersion == state.CollectionVersion && sample.StorageVersion == state.StorageVersion
                ? sample.Snapshot : null;
    }

    /// <inheritdoc />
    public IReadOnlyList<MetricsStorageObservation> Capture(DateTimeOffset now)
    {
        lock (this.gate)
        {
            var result = new List<MetricsStorageObservation>();
            foreach (var (id, queue) in this.pending)
            {
                while (queue.TryPeek(out var oldest) && now - oldest.ObservedAtUtc >= options.Retention)
                {
                    queue.Dequeue();
                }

                if (queue.Count == 0) continue;
                result.Add(this.latest[id].Checkpoint);
                result.AddRange(queue);
            }

            return result;
        }
    }

    /// <inheritdoc />
    public void CompleteCapture(IReadOnlyList<MetricsStorageObservation> observations)
    {
        lock (this.gate)
        {
            foreach (var item in observations)
                if (item.Kind == MetricsStorageRecordKind.History && this.pending.TryGetValue(item.PhysicalSourceKey, out var queue)
                    && queue.TryPeek(out var head) && ReferenceEquals(item, head)) queue.Dequeue();
        }
    }

    /// <inheritdoc />
    public void Restore(IReadOnlyList<MetricsStorageRecord> records)
    {
        // Retained values are read through DatabaseMetricsSnapshot.TryRead. Never seed this run's live gauges or baselines.
    }

    /// <inheritdoc />
    public void Reset()
    {
        lock (this.gate)
        {
            this.pending.Clear();
            this.latest.Clear();
        }
    }

    private sealed record Sample(DatabaseMetricsSnapshot Snapshot, MetricsStorageObservation Checkpoint, long StorageVersion)
    {
        /// <summary>Checks ownership separately from the control versions used to suppress live gauges during a pause.</summary>
        /// <example><code>var retained = sample.HasAuthority(authority);</code></example>
        public bool HasAuthority(MetricsResourceAuthority authority) =>
            this.Checkpoint.ResourceLeaseToken == authority.Token && this.Checkpoint.ResourceLeaseFence == authority.Fence &&
            this.Checkpoint.CapturedGeneration == authority.Generation;
    }
}
