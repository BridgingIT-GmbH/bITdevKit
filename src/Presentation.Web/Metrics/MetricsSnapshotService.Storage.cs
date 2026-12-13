// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web;

using System.Text.Json;
using BridgingIT.DevKit.Common;

/// <summary>Persists raw app aggregates beneath the existing dashboard projection.</summary>
/// <example><code>services.AddMetricsStorage();</code></example>
public partial class MetricsSnapshotService
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Resource, string Name), OwnedGauge> ownedGauges = new();
    private MetricsStorageSource storageSource;
    private MetricsStorageSource StorageSource => this.storageSource ??= new(this.SourceKey, this.CaptureStorage, this.RestoreStorage, () => this.Clear());

    /// <inheritdoc />
    public string SourceKey => "app_metrics";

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
        this.CollectObservableInstruments();
        var retained = Volatile.Read(ref this.accumulators);
        var result = new List<MetricsStorageObservation>();
        foreach (var pair in retained.Counters)
            result.Add(this.Export(new(pair.Key, (int)MetricInstrumentKind.Counter, this.units.GetValueOrDefault(pair.Key, ""), 0, pair.Value, 0), now));
        foreach (var pair in this.currentCounters)
            result.Add(this.Export(new(pair.Key, (int)MetricInstrumentKind.UpDownCounter, this.units.GetValueOrDefault(pair.Key, ""), 0, pair.Value, 0), now));
        foreach (var pair in this.gauges.Where(pair => !pair.Key.Contains("storage_usage_", StringComparison.Ordinal)))
            result.Add(this.Export(new(pair.Key, (int)MetricInstrumentKind.ObservableGauge, this.units.GetValueOrDefault(pair.Key, ""), 0, pair.Value, 0), now));
        foreach (var pair in retained.Histograms)
        {
            var snapshot = pair.Value.GetSnapshot();
            result.Add(this.Export(new(pair.Key, (int)MetricInstrumentKind.Histogram, this.units.GetValueOrDefault(pair.Key, ""), snapshot.Count, snapshot.Sum, snapshot.Max), now));
        }

        foreach (var gauge in this.ownedGauges.Values)
        {
            if (this.resources?.GetAuthority(gauge.ResourceId) is not { } current || current.Token != gauge.Token || current.Fence != gauge.Fence || current.Generation != gauge.Generation) continue;
            var observation = this.Export(gauge.Value, gauge.At) with { StreamKey = MetricsStorageIdentity.Hash(this.SourceKey, gauge.Value.Name, gauge.ResourceId), Owner = MetricsOwner.ForResource(gauge.ResourceId), ResourceLeaseToken = gauge.Token, ResourceLeaseFence = gauge.Fence, CapturedGeneration = gauge.Generation };

            result.Add(observation);
        }

        return result;
    }

    private MetricsStorageObservation Export(AppAggregate value, DateTimeOffset now) =>
        MetricsStorageObservation.Create(this.SourceKey, value.Name, GetFeatureName(value.Name) ?? value.Name.Split('_').ElementAtOrDefault(1) ?? "app", now, value, MetricsStorageRecordKind.Checkpoint) with { MetricName = value.Name };

    private void RestoreStorage(IReadOnlyList<MetricsStorageRecord> records) => throw new NotSupportedException("Recording accumulators cannot import retained runs. Use Project for durable reads.");

    /// <summary>Combines independent durable contributions without creating a listener or changing live accumulators.</summary>
    /// <example><code>var snapshot = MetricsSnapshotService.Project(records);</code></example>
    public static MetricsSnapshotModel Project(IReadOnlyList<MetricsStorageRecord> records) => Project(records, out _);

    /// <summary>Projects valid aggregates and reports excluded malformed source values.</summary>
    /// <example><code>var snapshot = MetricsSnapshotService.Project(records, out var malformed);</code></example>
    public static MetricsSnapshotModel Project(IReadOnlyList<MetricsStorageRecord> records, out int malformed)
    {
        malformed = 0;
        var snapshot = new MetricsSnapshotModel { Meter = BridgingIT.DevKit.Common.Metrics.MeterName };

        var runs = records.Where(record => record.SourceKey == "app_metrics" && record.OwnershipKind == MetricsOwnershipKind.NodeRun).Select(record => record.RunId).Distinct().Take(2).Count();
        foreach (var record in records.Where(record => record.SourceKey == "app_metrics" && record.Kind == MetricsStorageRecordKind.Checkpoint))
        {
            AppAggregate value;
            try { value = JsonSerializer.Deserialize<AppAggregate>(record.PayloadJson); }
            catch (JsonException) { malformed++; continue; }

            if (value is null || string.IsNullOrEmpty(value.Name) || !double.IsFinite(value.Sum) || !double.IsFinite(value.Max) || value.Count < 0 || !Enum.IsDefined((MetricInstrumentKind)value.Kind)) { malformed++; continue; }

            var feature = GetOrAddFeature(snapshot.Features, record.Feature);
            if (runs != 1) feature.CurrentTotal = null;
            var kind = (MetricInstrumentKind)value.Kind;
            if (kind is MetricInstrumentKind.ObservableGauge or MetricInstrumentKind.UpDownCounter)
            {
                var label = value.Name + " [" + (record.OwnershipKind == MetricsOwnershipKind.SharedResource ? record.ResourceId : record.NodeId + "/" + record.RunId.ToString("N")) + "]";
                feature.Current[label] = value.Sum;
                if (runs == 1 && record.OwnershipKind == MetricsOwnershipKind.NodeRun && BaseCurrentSeries.Contains(value.Name)) feature.CurrentTotal = feature.CurrentTotal.GetValueOrDefault() + value.Sum;
            }
            else if (kind == MetricInstrumentKind.Counter) feature.Counters[value.Name] = feature.Counters.GetValueOrDefault(value.Name) + value.Sum;
            else
            {
                var multiplier = value.Unit switch { "s" => 1000d, "ms" => 1d, "us" or "µs" => .001d, "ns" => .000001d, _ => 0d };

                var target = multiplier > 0 ? feature.Durations : feature.Histograms;
                var factor = multiplier > 0 ? multiplier : 1;
                if (!target.TryGetValue(value.Name, out var aggregate)) target[value.Name] = aggregate = new() { Unit = multiplier > 0 ? "ms" : value.Unit, Max = value.Max * factor };

                aggregate.Count += value.Count; aggregate.Sum += value.Sum * factor; aggregate.Max = Math.Max(aggregate.Max, value.Max * factor);
                aggregate.Average = aggregate.Count > 0 ? aggregate.Sum / aggregate.Count : 0;
            }

            snapshot.CapturedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(record.ObservedAt, snapshot.CapturedAtUtc == default ? 0 : snapshot.CapturedAtUtc.ToUnixTimeMilliseconds()));
        }

        return CompleteSnapshot(snapshot, preserveCurrentTotals: true);
    }

    private sealed record OwnedGauge(string ResourceId, Guid Token, long Fence, long Generation, DateTimeOffset At, AppAggregate Value);

    private sealed record AppAggregate(string Name, int Kind, string Unit, long Count, double Sum, double Max);
}
