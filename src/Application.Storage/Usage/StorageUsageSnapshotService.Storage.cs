// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Storage;

using System.Text.Json;

/// <summary>Persists typed usage sources and separately bounded scope observations.</summary>
/// <example><code>services.AddMetricsStorage();</code></example>
public sealed partial class StorageUsageSnapshotService : IMetricsHistoryProjector
{
    /// <inheritdoc />
    public bool TryProject(MetricsStorageRecord record, out IReadOnlyList<MetricsHistoryField> fields)
    {
        fields = [];
        if (record.Kind != MetricsStorageRecordKind.History ||
            JsonSerializer.Deserialize<StoredUsagePoint>(record.PayloadJson) is not { Point: { } point } stored) return false;
        var cadence = Math.Max(1L, (long)this.Options(stored.Feature).Interval.TotalMilliseconds);
        MetricsHistoryField Project(string name, StorageUsageObservation observation)
        {
            var valid = point.State is StorageUsageState.Available or StorageUsageState.Partial &&
                observation.CapturedAt.HasValue && observation.Value.HasValue && !observation.IsStale;
            return new(name, valid ? observation.CapturedAt.Value.ToUnixTimeMilliseconds() : record.ObservedAt,
                valid ? observation.Value : null, cadence, State: valid ? observation.Quality.ToString() : point.State.ToString(),
                Unit: name.EndsWith("Bytes", StringComparison.Ordinal) ? "By" : "{item}");
        }

        var items = Project("itemCount", point.ItemCount);
        if (stored.Feature == StorageUsageFeature.Files)
        {
            fields = [items, Project("directoryCount", point.DirectoryCount), Project("payloadBytes", point.PayloadBytes)];
            return true;
        }

        var original = Project("originalBytes", point.OriginalBytes);
        var encoded = Project("storedBytes", point.StoredBytes);
        var ratio = original.At == encoded.At && original.Value > 0 ? encoded.Value / original.Value : null;
        fields = [items, original, encoded, new("compressionRatio", Math.Max(original.At, encoded.At), ratio, cadence)];
        return true;
    }

    /// <summary>Restricts durable usage reads to the selected physical stores and exact recorded scope.</summary>
    /// <example><code>var filter = new StorageUsageSnapshotService.HistorySelector(feature, client, scope, clock, services);</code></example>
    public sealed class HistorySelector(StorageUsageFeature feature, string client, string scope, TimeProvider time, IServiceProvider provider) : IMetricsHistoryStreamSelector
    {
        /// <inheritdoc />
        public string Key => MetricsStorageIdentity.Hash("usage_window", feature.ToString(), client, scope);

        /// <inheritdoc />
        public IReadOnlySet<string> ResolveHistoryStreams(IReadOnlyList<MetricsStorageRecord> checkpoints)
        {
            var service = Project(checkpoints, time, provider);
            var sources = service.SelectSources(feature, client, scope)
                .Select(s => (MetricsStorageIdentity.Hash(s.PhysicalStoreKey), MetricsStorageIdentity.Hash(scope ?? BindingScope(s, client) ?? string.Empty)))
                .ToHashSet();
            var name = feature switch { StorageUsageFeature.Documents => "documentstorage", StorageUsageFeature.Blobs => "blobstorage", _ => "filestorage" };
            return checkpoints.Where(r => r.Feature == name && r.MetricName == "usage_scope" && sources.Contains((r.PhysicalSourceKey, r.ScopeKey)))
                .Select(r => r.StreamKey).ToHashSet(StringComparer.Ordinal);
        }
    }

    /// <summary>Returns field-specific traces from retained data without applying process-local history limits.</summary>
    /// <example><code>var series = usage.ProjectWindow(result, feature, client, scope, out var partial);</code></example>
    public IReadOnlyDictionary<string, double?[][]> ProjectWindow(MetricsStorageReadResult result, StorageUsageFeature feature, string client, string scope, out bool partial)
    {
        var series = MetricsHistorySeries.MergeSlices(result, row => this.TryProject(row, out var fields) ? fields : [], out partial);
        var count = this.SelectSources(feature, client, scope).Length;
        var width = Math.Max((long)this.Options(feature).Interval.TotalMilliseconds, result.Window.ResolutionSeconds * 1000L);
        var output = new Dictionary<string, double?[][]>();
        foreach (var group in series.GroupBy(s => s.Name))
        {
            if (count == 1)
            {
                output[group.Key] = group.First().Points.Select(p => new double?[] { p.At, p.Value }).ToArray();
                continue;
            }

            if (group.Key == "compressionRatio") continue;
            var totals = new List<double?[]>();
            long? previous = null;
            foreach (var bucket in group.SelectMany(s => s.Points.Select(p => (s.Stream, Point: p))).GroupBy(p => p.Point.At / width).OrderBy(g => g.Key))
            {
                if (previous.HasValue && bucket.Key - previous.Value > 1)
                {
                    totals.Add([(previous.Value + 1) * width, null]);
                    partial = true;
                }

                previous = bucket.Key;
                var last = bucket.GroupBy(p => p.Stream).Select(g => g.Last().Point).ToArray();
                var complete = last.Length == count && last.All(p => p.Value.HasValue) &&
                    !bucket.Any(p => p.Point.State == "gap");
                if (!complete && last.Any(p => p.Value.HasValue)) partial = true;
                totals.Add([last.Max(p => p.At), complete ? last.Sum(p => p.Value) : null]);
            }

            output[group.Key] = totals.ToArray();
        }

        if (count > 1 && output.TryGetValue("originalBytes", out var originals) && output.TryGetValue("storedBytes", out var encoded))
        {
            var stored = encoded.ToDictionary(p => (long)p[0].Value, p => p[1]);
            output["compressionRatio"] = originals.Select(p => new double?[]
            {
                p[0], p[1] > 0 ? stored.GetValueOrDefault((long)p[0].Value) / p[1] : null
            }).ToArray();
        }

        return output;
    }

    private bool persistenceRestored;
    private readonly HashSet<(StorageUsageFeature Feature, string Store)> restoredStores = [];
    private long storageRevision;
    private long capturedRevision = -1;
    private IReadOnlyList<MetricsStorageObservation> capturedUsage = [];
    private Dictionary<(StorageUsageFeature Feature, string Store, string Scope), (StorageUsageScopeSnapshot Point, MetricsStorageObservation Observation)> scopeCaptures = [];
    private MetricsStorageSource storageSource;
    private MetricsStorageSource StorageSource => this.storageSource ??= new(this.SourceKey, this.CaptureStorage, this.RestoreStorage, () => this.ClearStorage());

    /// <inheritdoc />
    public string SourceKey => "storage_usage";

    /// <inheritdoc />
    public IReadOnlyList<MetricsStorageObservation> Capture(DateTimeOffset now) => this.StorageSource.Capture(now);

    /// <inheritdoc />
    public void Restore(IReadOnlyList<MetricsStorageRecord> records) => this.StorageSource.Restore(records);

    /// <inheritdoc />
    public void CompleteCapture(IReadOnlyList<MetricsStorageObservation> observations) => this.StorageSource.CompleteCapture(observations);

    /// <inheritdoc />
    public void Reset() => this.StorageSource.Reset();

    private IReadOnlyList<MetricsStorageObservation> CaptureStorage(DateTimeOffset now)
    {
        lock (this.sync)
        {
            if (this.capturedRevision == this.storageRevision) return this.capturedUsage;
            var result = new List<MetricsStorageObservation>();
            // Replace the encoding cache after a successful capture so evicted scopes cannot accumulate.
            var nextScopeCaptures = new Dictionary<(StorageUsageFeature Feature, string Store, string Scope), (StorageUsageScopeSnapshot Point, MetricsStorageObservation Observation)>(this.scopeCaptures.Count);
            foreach (var source in this.stores.Values)
            {
                if (!this.authorities.TryGetValue((source.Feature, source.PhysicalStoreKey), out var authority) || authority is null) continue;
                var start = result.Count;
                var feature = source.Feature switch { StorageUsageFeature.Documents => "documentstorage", StorageUsageFeature.Blobs => "blobstorage", _ => "filestorage" };

                var key = source.Feature + ":" + source.PhysicalStoreKey;
                var physicalKey = MetricsStorageIdentity.Hash(source.PhysicalStoreKey);
                var owner = MetricsOwner.ForResource(authority.ResourceId);
                result.Add(MetricsStorageObservation.Create(this.SourceKey, key + ":metadata", feature, source.CompletedAt,
                    source with { Scopes = [], Sources = [] }, MetricsStorageRecordKind.Checkpoint) with { MetricName = "usage_source", PhysicalSourceKey = physicalKey });
                foreach (var scope in source.Scopes.Prepend(source.Totals))
                {
                    var scopeName = scope == source.Totals ? string.Empty : scope.Scope;
                    var payload = new StoredUsagePoint(source.Feature, source.PhysicalStoreKey, scopeName, scope);
                    var at = scope.RecordedAt == default ? source.CompletedAt : scope.RecordedAt;
                    var scopeKey = (source.Feature, source.PhysicalStoreKey, scopeName);
                    if (!this.scopeCaptures.TryGetValue(scopeKey, out var cached) || !ReferenceEquals(cached.Point, scope))
                    {
                        var observation = MetricsStorageObservation.Create(this.SourceKey, key + ":scope:" + scopeName, feature, at, payload, MetricsStorageRecordKind.Checkpoint)
                            with { MetricName = "usage_scope", PhysicalSourceKey = physicalKey, ScopeKey = MetricsStorageIdentity.Hash(scopeName), ScopeKind = scopeName.Length == 0 ? MetricsStorageScopeKind.Feature : source.Feature == StorageUsageFeature.Documents ? MetricsStorageScopeKind.DocumentType : source.Feature == StorageUsageFeature.Files ? MetricsStorageScopeKind.Location : MetricsStorageScopeKind.Container };
                        cached = (scope, observation);
                    }

                    nextScopeCaptures[scopeKey] = cached;
                    var point = cached.Observation.ObservedAtUtc == at ? cached.Observation : cached.Observation with { ObservedAtUtc = at };

                    result.Add(point);
                    var after = this.StorageSource.GetHistoryWatermark(point.StreamKey, owner);
                    if (this.histories.TryGetValue((source.Feature, source.PhysicalStoreKey, scopeName), out var history))
                        result.AddRange(history.Where(item => !after.HasValue || item.RecordedAt > after.Value).Select(item => Stamp(point with { Kind = MetricsStorageRecordKind.History, ObservedAtUtc = item.RecordedAt, PayloadJson = JsonSerializer.Serialize(payload with { Point = item }) }, this.historyAuthorities.GetValueOrDefault((source.Feature, source.PhysicalStoreKey, scopeName))?.GetValueOrDefault(item.RecordedAt))).Where(item => item is not null));
                }

                for (var index = start; index < result.Count; index++) if (result[index].Owner is null) result[index] = Stamp(result[index], authority, owner);
            }

            var ownerKeys = new Dictionary<MetricsOwner, string>();
            var streams = new HashSet<(string Owner, string Stream)>();
            foreach (var item in result)
            {
                if (!ownerKeys.TryGetValue(item.Owner, out var ownerKey)) ownerKeys[item.Owner] = ownerKey = item.Owner.Key;
                streams.Add((ownerKey, item.StreamKey));
            }

            this.StorageSource.RetainStreams(streams);
            this.scopeCaptures = nextScopeCaptures;
            this.capturedRevision = this.storageRevision;
            this.capturedUsage = result;
            return result;
        }
    }

    private void RestoreStorage(IReadOnlyList<MetricsStorageRecord> records)
    {
        lock (this.sync)
        {
            this.persistenceRestored = true;
            this.capturedRevision = -1;
            foreach (var record in records)
            {
                if (record.MetricName == "usage_source")
                {
                    var previous = JsonSerializer.Deserialize<StorageUsageSnapshot>(record.PayloadJson);
                    var key = (previous.Feature, previous.PhysicalStoreKey);
                    if (!this.stores.TryGetValue(key, out var current) || current.CompletedAt <= previous.CompletedAt)
                    {
                        this.restoredStores.Add(key);
                        this.stores[key] = previous with { Scopes = current?.Scopes ?? [] };
                    }

                    continue;
                }

                var value = JsonSerializer.Deserialize<StoredUsagePoint>(record.PayloadJson);
                var storeKey = (value.Feature, value.Store);
                if (record.Kind == MetricsStorageRecordKind.Checkpoint)
                {
                    if (value.Scope.Length == 0) continue;
                    var source = this.stores.GetValueOrDefault(storeKey) ?? new StorageUsageSnapshot { Feature = value.Feature, PhysicalStoreKey = value.Store, State = StorageUsageState.Stale };

                    var current = source.Scopes.FirstOrDefault(scope => scope.Scope == value.Scope);
                    if (current is null || current.RecordedAt <= value.Point.RecordedAt)
                        this.stores[storeKey] = source with { Scopes = source.Scopes.Where(scope => scope.Scope != value.Scope).Append(value.Point).ToArray() };
                }
                else
                {
                    var key = (value.Feature, value.Store, value.Scope);
                    var merged = (this.histories.GetValueOrDefault(key) ?? []).Append(value.Point).OrderBy(point => point.RecordedAt).DistinctBy(point => point.RecordedAt).TakeLast(this.Options(value.Feature).MaxSamplesPerScope).ToList();
                    this.histories[key] = merged;
                }
            }
        }
    }

    private void ClearStorage()
    {
        lock (this.sync) { this.stores.Clear(); this.authorities.Clear(); this.historyAuthorities.Clear(); this.restoredStores.Clear(); this.histories.Clear(); this.observed.Clear(); this.scopeCaptures.Clear(); this.persistenceRestored = false; this.storageRevision++; this.capturedRevision = -1; this.capturedUsage = []; }
    }

    private static MetricsStorageObservation Stamp(MetricsStorageObservation observation, MetricsResourceAuthority authority, MetricsOwner owner = null) => authority is null ? null : observation with
    {
        Owner = owner ?? MetricsOwner.ForResource(authority.ResourceId), ResourceLeaseToken = authority.Token,
        ResourceLeaseFence = authority.Fence, CapturedGeneration = authority.Generation, CollectionRequestId = authority.CollectionRequestId
    };

    private sealed record StoredUsagePoint(StorageUsageFeature Feature, string Store, string Scope, StorageUsageScopeSnapshot Point);
}
