// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Diagnostics.Metrics;

/// <summary>Exports cached persistence health without backend access or recursive writes.</summary>
/// <example><code>services.AddMetricsStorage();</code></example>
public sealed class MetricsStorageDiagnostics : IDisposable
{
    private long omitted;

    /// <summary>Reports summary omissions without charging the raw capture counters.</summary>
    /// <example><code>diagnostics.UpdateSummaryLosses(omitted);</code></example>
    public void UpdateSummaryLosses(long count) => Volatile.Write(ref this.omitted, count);

    private readonly Meter meter = new(Metrics.MeterName);
    private MetricsStorageStatus status = new("uninitialized", "pending", 0, 0, 0, 0, null, null);

    /// <summary>Registers bounded, tag-free live health measurements.</summary>
    /// <example><code>var diagnostics = new MetricsStorageDiagnostics();</code></example>
    public MetricsStorageDiagnostics()
    {
        this.meter.CreateObservableGauge("bdk_metrics_storage_omitted_summaries", () => Volatile.Read(ref this.omitted), "records");
        this.meter.CreateObservableGauge("bdk_metrics_storage_pending_records", () => Volatile.Read(ref this.status).Pending, "records");
        this.meter.CreateObservableGauge("bdk_metrics_storage_pending_bytes", () => Volatile.Read(ref this.status).PendingBytes, "bytes");
        this.meter.CreateObservableGauge("bdk_metrics_storage_inflight_records", () => Volatile.Read(ref this.status).InFlight, "records");
        this.meter.CreateObservableGauge("bdk_metrics_storage_dropped_records", () => Volatile.Read(ref this.status).Dropped, "records");
        this.meter.CreateObservableGauge("bdk_metrics_storage_expired_records", () => Volatile.Read(ref this.status).Expired, "records");
        this.meter.CreateObservableGauge("bdk_metrics_storage_rejected_records", () => Volatile.Read(ref this.status).Rejected, "records");
        this.meter.CreateObservableGauge("bdk_metrics_storage_evicted_records", () => Volatile.Read(ref this.status).Evicted, "records");
        this.meter.CreateObservableGauge("bdk_metrics_storage_available", () => Volatile.Read(ref this.status).Failure is null ? 1 : 0);
    }

    /// <summary>Publishes a detached status for the next ordinary observer poll.</summary>
    /// <example><code>diagnostics.Update(status);</code></example>
    public void Update(MetricsStorageStatus value) => Volatile.Write(ref this.status, value);

    /// <inheritdoc />
    public void Dispose() => this.meter.Dispose();
}
