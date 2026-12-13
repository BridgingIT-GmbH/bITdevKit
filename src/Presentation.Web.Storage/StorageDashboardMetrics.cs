// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
namespace BridgingIT.DevKit.Presentation.Web.Storage;

using System.Diagnostics.Metrics;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation.Web.Dashboard;

/// <summary>Retains bounded read and write transfer histories from the DevKit storage instruments.</summary>
/// <example><code>using var history = new StorageDashboardMetrics("blobs");</code></example>
public sealed partial class StorageDashboardMetrics : IDisposable, IMetricsStorageSource
{
    private const int BucketSeconds = 1;
    private const int BucketCount = 900;
    private readonly IMetricsControl control;
    private readonly object gate = new();
    private readonly MeterListener listener = new();
    private readonly SortedDictionary<long, TransferBucket[]> buckets = [];
    private readonly string feature;
    private readonly TimeProvider timeProvider;
    private DateTimeOffset started;
    private bool observed;

    /// <summary>Starts a listener for one storage feature's canonical metric names.</summary>
    /// <param name="feature">The storage feature: blobs, files, or documents.</param>
    /// <param name="timeProvider">The optional clock used for history buckets.</param>
    /// <param name="control">Optional shared runtime collection controls.</param>
    /// <example><code>using var history = new StorageDashboardMetrics("documents", TimeProvider.System);</code></example>
    public StorageDashboardMetrics(string feature, TimeProvider timeProvider = null, IMetricsControl control = null)
    {
        this.control = control;
        this.feature = feature;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.started = this.timeProvider.GetUtcNow();
        var prefix = feature switch
        {
            "blobs" => "bdk_blobstorage_",
            "files" => "bdk_filestorage_",
            _ => "bdk_documentstorage_"
        };
        this.listener.InstrumentPublished = (instrument, owner) =>
        {
            var storageMetric = instrument.Name == prefix + "bytes"
                || instrument.Name == prefix + "items"
                || instrument.Name == prefix + "bytes_per_second"
                || instrument.Name == prefix + "operation_duration";
            var loadMetric = instrument.Name is "bdk_storage_load_bytes" or "bdk_storage_load_items"
                or "bdk_storage_load_duration" or "bdk_storage_load_bytes_per_second";

            if (instrument.Meter.Name == Metrics.MeterName && (storageMetric || loadMetric))
            {
                owner.EnableMeasurementEvents(instrument);
            }
        };
        this.listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => this.Record(instrument.Name, value, tags));
        this.listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => this.Record(instrument.Name, value, tags));
        this.listener.Start();
    }

    /// <summary>Returns completed transfer intervals and retained prior-run observations without backend I/O.</summary>
    /// <param name="load">Optional current diagnostic-load state.</param>
    /// <example><code>var snapshot = history.Snapshot();</code></example>
    public object Snapshot(object load = null)
    {
        lock (this.gate)
        {
            var current = this.timeProvider.GetUtcNow().ToUnixTimeSeconds() / BucketSeconds;
            this.Trim(current);
            var samples = this.CreateSamples(current);

            return new
            {
                sourceStatus = this.control?.IsCollectionEnabled == false ? "Collection paused" : null,
                observed = this.observed,
                bucketSeconds = BucketSeconds,
                samples = this.storageHistory.Merge(samples),
                load
            };
        }
    }

    private TransferSample[] CreateSamples(long current, DateTimeOffset? after = null)
    {
        // Return completed intervals only, so a partial current bucket cannot depress the rate.
        var first = Math.Max(this.started.ToUnixTimeSeconds() / BucketSeconds, current - BucketCount);
        var offsets = Enumerable.Range(0, (int)Math.Max(0, current - first)).Where(offset => this.control?.WasCollectionPaused(DateTimeOffset.FromUnixTimeSeconds((first + offset) * BucketSeconds), DateTimeOffset.FromUnixTimeSeconds((first + offset + 1) * BucketSeconds)) != true);
        if (after.HasValue)
        {
            var completed = offsets.ToArray();
            var latest = completed.Length > 0 ? completed[^1] : -1;
            // Preserve the latest valid checkpoint even when the most recent intervals were paused.
            offsets = completed.Where(offset => offset == latest || DateTimeOffset.FromUnixTimeSeconds((first + offset + 1) * BucketSeconds) > after.Value);
        }

        return offsets.Select(offset =>
        {
            var bucket = first + offset;
            var values = this.buckets.GetValueOrDefault(bucket) ?? [new TransferBucket(), new TransferBucket()];
            var seconds = Math.Min(BucketSeconds, ((bucket + 1) * BucketSeconds * 1000 - this.started.ToUnixTimeMilliseconds()) / 1000d);

            return new TransferSample(
                DateTimeOffset.FromUnixTimeSeconds((bucket + 1) * BucketSeconds),
                values[0].Bytes / seconds / 1048576,
                values[1].Bytes / seconds / 1048576,
                values[0].Items,
                values[1].Items,
                values[0].SpeedCount > 0 ? (double?)(values[0].SpeedSum / values[0].SpeedCount / 1048576) : null,
                values[1].SpeedCount > 0 ? (double?)(values[1].SpeedSum / values[1].SpeedCount / 1048576) : null,
                values[0].DurationCount > 0 ? (double?)(values[0].DurationSum / values[0].DurationCount) : null,
                values[1].DurationCount > 0 ? (double?)(values[1].DurationSum / values[1].DurationCount) : null);
        }).ToArray();
    }

    private void Record(string name, double value, ReadOnlySpan<KeyValuePair<string, object>> tags)
    {
        if (this.control?.IsCollectionEnabled == false) return;
        string operation = null;
        string featureTag = null;

        foreach (var tag in tags)
        {
            if (tag.Key == "operation")
            {
                operation = tag.Value?.ToString();
            }

            if (tag.Key == "feature")
            {
                featureTag = tag.Value?.ToString();
            }
        }

        var load = name.StartsWith("bdk_storage_load_", StringComparison.Ordinal);

        if (load && featureTag != this.feature)
        {
            return;
        }

        var direction = load || this.feature == "files" ? operation switch
        {
            "read" => 0,
            "write" => 1,
            _ => -1
        } : this.feature == "blobs" ? operation switch
        {
            "download" => 0,
            "upload" => 1,
            _ => -1
        } : operation switch
        {
            "get" or "get-many" or "find" => 0,
            "upsert" or "upsert-many" => 1,
            _ => -1
        };

        if (direction < 0 || !double.IsFinite(value) || value < 0)
        {
            return;
        }

        lock (this.gate)
        {
            this.observed = true;
            var bucket = this.timeProvider.GetUtcNow().ToUnixTimeSeconds() / BucketSeconds;
            this.Trim(bucket);

            if (!this.buckets.TryGetValue(bucket, out var values))
            {
                this.buckets[bucket] = values = [new TransferBucket(), new TransferBucket()];
            }

            var transfer = values[direction];

            if (name.EndsWith("bytes_per_second", StringComparison.Ordinal))
            {
                transfer.SpeedSum += value;
                transfer.SpeedCount++;
            }
            else if (name.EndsWith("duration", StringComparison.Ordinal))
            {
                transfer.DurationSum += value;
                transfer.DurationCount++;
            }
            else if (name.EndsWith("items", StringComparison.Ordinal))
            {
                transfer.Items += value;
            }
            else
            {
                transfer.Bytes += value;
            }
        }
    }

    private void Trim(long current)
    {
        while (this.buckets.Count > 0 && this.buckets.First().Key < current - BucketCount)
        {
            this.buckets.Remove(this.buckets.First().Key);
        }
    }

    private sealed class TransferBucket
    {
        internal double Bytes;
        internal double Items;
        internal double SpeedSum;
        internal long SpeedCount;
        internal double DurationSum;
        internal long DurationCount;
    }

    private sealed record TransferSample(DateTimeOffset At, double ReadMiBPerSecond, double WriteMiBPerSecond, double ReadItems, double WriteItems,
        double? ReadSpeedMiBPerSecond, double? WriteSpeedMiBPerSecond, double? ReadLatencyMs, double? WriteLatencyMs);

    public void Dispose()
    {
        this.listener.Dispose();
    }
}
