// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Dashboard;

using System.Text.Json;
using BridgingIT.DevKit.Common;

/// <summary>Restores real runtime and HTTP observations into their existing bounded charts.</summary>
/// <example><code>services.AddMetricsStorage();</code></example>
public sealed partial class DashboardSystemHistory : IMetricsHistoryProjector
{
    /// <inheritdoc />
    public bool TryProject(MetricsStorageRecord record, out IReadOnlyList<MetricsHistoryField> fields)
    {
        fields = MetricsHistoryField.Chart(record);
        return fields.Count > 0;
    }

    private MetricsStorageSource storageSource;
    private MetricsStorageSource StorageSource => this.storageSource ??= new(this.SourceKey, this.CaptureStorage, this.RestoreStorage, () => this.Clear());

    /// <inheritdoc />
    public string SourceKey => "system_metrics";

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
        lock (this.gate)
        {
            if (this.samples.Count == 0 || !this.runtimeAvailable && !this.requestsAvailable) return [];
            var after = this.StorageSource.GetHistoryWatermark(MetricsStorageIdentity.Hash(this.SourceKey, "dotnet", "samples"));
            var result = new List<MetricsStorageObservation>();
            Sample latest = null;
            foreach (var point in this.samples)
            {
                latest = point;
                if (!after.HasValue || point.At > after.Value)
                    result.Add(MetricsStorageObservation.Create(this.SourceKey, "samples", "dotnet", point.At, point) with { CapturedCollectionVersion = point.CollectionVersion });
            }

            result.Add(MetricsStorageObservation.Create(this.SourceKey, "samples", "dotnet", latest.At, new { Latest = latest.At }, MetricsStorageRecordKind.Checkpoint));
            if (this.latestRuntime is not null) result.Add(MetricsStorageObservation.Create(this.SourceKey, "current", "dotnet", this.latestRuntime.CapturedAtUtc, this.latestRuntime, MetricsStorageRecordKind.Checkpoint) with { MetricName = "runtime_snapshot" });
            return result;
        }
    }

    private void RestoreStorage(IReadOnlyList<MetricsStorageRecord> records)
    {
        lock (this.gate)
        {
            var restored = records.Where(r => r.Kind == MetricsStorageRecordKind.History).Select(r => JsonSerializer.Deserialize<Sample>(r.PayloadJson));
            var merged = restored.Concat(this.samples).OrderBy(point => point.At).DistinctBy(point => point.At).TakeLast(900).ToArray();
            this.samples.Clear();
            foreach (var point in merged) this.samples.Enqueue(point);
            this.previous = null; this.previousAt = default; this.cpuSamples.Clear();
            this.runtimeAvailable |= merged.Any(point => point.Values.GetValueOrDefault("cpu").HasValue);
            this.requestsAvailable |= merged.Any(point => point.Values.GetValueOrDefault("completed").HasValue);
        }
    }
}
