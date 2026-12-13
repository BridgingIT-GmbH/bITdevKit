// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Storage;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation.Web.Dashboard;

/// <summary>Persists existing completed chart projections and supports app-wide clear.</summary>
/// <example><code>services.AddMetricsStorage();</code></example>
public sealed partial class StorageDashboardMetrics : IMetricsHistoryProjector
{
    /// <inheritdoc />
    public bool TryProject(MetricsStorageRecord record, out IReadOnlyList<MetricsHistoryField> fields)
    {
        fields = MetricsHistoryField.Chart(record);
        return fields.Count > 0;
    }

    private readonly MetricsStorageHistory storageHistory = new();

    private MetricsStorageSource storageSource;
    private MetricsStorageSource StorageSource => this.storageSource ??= new(this.SourceKey, _ => this.CaptureStorage(), records => { this.storageHistory.Restore(records); if (records.Any(record => record.Kind == MetricsStorageRecordKind.History)) this.observed = true; }, () => this.Clear());

    /// <inheritdoc />
    public string SourceKey => "transfers_" + (this.feature switch { "blobs" => "blobstorage", "files" => "filestorage", _ => "documentstorage" });

    /// <inheritdoc />
    public IReadOnlyList<MetricsStorageObservation> Capture(DateTimeOffset now) => this.StorageSource.Capture(now);

    /// <inheritdoc />
    public void Restore(IReadOnlyList<MetricsStorageRecord> records) => this.StorageSource.Restore(records);

    /// <inheritdoc />
    public void CompleteCapture(IReadOnlyList<MetricsStorageObservation> observations) => this.StorageSource.CompleteCapture(observations);

    /// <inheritdoc />
    public void Reset() => this.StorageSource.Reset();

    /// <summary>Clears all retained diagnostic intervals and begins a fresh local baseline.</summary>
    /// <example><code>history.Clear();</code></example>
    public void Clear()
    {
        lock (this.gate)
        {
            this.buckets.Clear(); this.observed = false; this.started = this.timeProvider.GetUtcNow();
            this.storageHistory.Clear();
        }
    }

    private IReadOnlyList<MetricsStorageObservation> CaptureStorage()
    {
        lock (this.gate)
        {
            var current = this.timeProvider.GetUtcNow().ToUnixTimeSeconds() / BucketSeconds;
            this.Trim(current);
            var feature = this.feature switch { "blobs" => "blobstorage", "files" => "filestorage", _ => "documentstorage" };
            var after = this.StorageSource.GetHistoryWatermark(MetricsStorageIdentity.Hash(this.SourceKey, feature, "samples"));
            return this.storageHistory.CapturePending(this.SourceKey, feature, this.CreateSamples(current, after), sample => sample.At, after);
        }
    }
}
