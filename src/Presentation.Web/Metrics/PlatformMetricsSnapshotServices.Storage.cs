// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web;

using System.Text.Json;
using BridgingIT.DevKit.Common;

/// <summary>Restores accumulated HTTP measurements while retaining current active requests.</summary>
/// <example><code>services.AddMetricsStorage();</code></example>
public sealed partial class AspNetMetricsTracker
{
    private double restoredMeasurementSeconds;

    /// <summary>Merges durable completed totals without creating obsolete active requests.</summary>
    /// <example><code>tracker.RestoreMetrics(snapshot, duration);</code></example>
    public void RestoreMetrics(AspNetMetricsSnapshotModel snapshot, double measurementSeconds)
    {
        this.resetLock.EnterWriteLock();
        try
        {
            this.totalRequests += snapshot.TotalRequests; this.failedRequests += snapshot.FailedRequests;
            this.totalLatencyMs += snapshot.TotalLatencyMs; this.status1Xx += snapshot.Status1xx;
            this.status2Xx += snapshot.Status2xx; this.status3Xx += snapshot.Status3xx;
            this.status4Xx += snapshot.Status4xx; this.status5Xx += snapshot.Status5xx;
            this.maxObservedConcurrentRequests = Math.Max(this.maxObservedConcurrentRequests, snapshot.MaxObservedConcurrentRequests);
            this.lastRequestUtcTicks = Math.Max(this.lastRequestUtcTicks, snapshot.LastRequestAtUtc?.UtcTicks ?? 0);
            this.restoredMeasurementSeconds += Math.Max(0, measurementSeconds);
            this.accumulationVersion++;
        }
        finally { this.resetLock.ExitWriteLock(); }
    }

    /// <summary>Merges a durable route aggregate into concurrent current-run route measurements.</summary>
    /// <example><code>tracker.RestoreRoute(route);</code></example>
    public void RestoreRoute(AspNetRouteMetricsModel route)
    {
        this.resetLock.EnterWriteLock();
        try { this.routes.GetOrAdd($"{route.Method} {route.Route}", _ => new(route.Method, route.Route)).RestoreMetrics(route); }
        finally { this.resetLock.ExitWriteLock(); }
    }
}

/// <summary>Restores route counts and weighted latency aggregates.</summary>
/// <example><code>accumulator.RestoreMetrics(snapshot);</code></example>
public sealed partial class AspNetRouteMetricsAccumulator
{
    /// <summary>Merges a prior process checkpoint using the tracker's reset lock.</summary>
    /// <example><code>accumulator.RestoreMetrics(snapshot);</code></example>
    public void RestoreMetrics(AspNetRouteMetricsModel route)
    {
        this.requestCount += route.RequestCount; this.failureCount += route.FailureCount;
        this.totalLatencyMs += route.TotalLatencyMs; this.status1Xx += route.Status1xx;
        this.status2Xx += route.Status2xx; this.status3Xx += route.Status3xx;
        this.status4Xx += route.Status4xx; this.status5Xx += route.Status5xx;
        this.lastRequestUtcTicks = Math.Max(this.lastRequestUtcTicks, route.LastRequestAtUtc?.UtcTicks ?? 0);
    }
}

/// <summary>Exports existing HTTP totals and exact route streams.</summary>
/// <example><code>services.AddMetricsStorage();</code></example>
public sealed partial class AspNetMetricsSnapshotService
{
    private MetricsStorageSource storageSource;
    private MetricsStorageSource StorageSource => this.storageSource ??= new(this.SourceKey, this.CaptureStorage, this.RestoreStorage, () => this.Clear());

    /// <inheritdoc />
    public string SourceKey => "http_metrics";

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
        var snapshot = this.GetSnapshot();
        var measuredSeconds = snapshot.MeasurementSeconds;
        var result = new List<MetricsStorageObservation>
        {
            MetricsStorageObservation.Create(this.SourceKey, "totals", "aspnet", now, new HttpAggregate(snapshot, measuredSeconds), MetricsStorageRecordKind.Checkpoint)
        };
        result.AddRange(this.GetRouteSnapshot().Routes.Select(route => MetricsStorageObservation.Create(this.SourceKey, "route:" + route.Method + " " + route.Route, "aspnet", now, route, MetricsStorageRecordKind.Checkpoint)
            with { ScopeKind = MetricsStorageScopeKind.Route, ScopeKey = MetricsStorageIdentity.Hash(route.Method, route.Route) }));
        return result;
    }

    private void RestoreStorage(IReadOnlyList<MetricsStorageRecord> records)
    {
        foreach (var record in records.Where(r => r.Kind == MetricsStorageRecordKind.Checkpoint))
        {
            if (record.ScopeKind == MetricsStorageScopeKind.Route) tracker.RestoreRoute(JsonSerializer.Deserialize<AspNetRouteMetricsModel>(record.PayloadJson));
            else
            {
                var value = JsonSerializer.Deserialize<HttpAggregate>(record.PayloadJson);
                tracker.RestoreMetrics(value.Snapshot, value.MeasurementSeconds);
            }
        }
    }

    private sealed record HttpAggregate(AspNetMetricsSnapshotModel Snapshot, double MeasurementSeconds);
}
