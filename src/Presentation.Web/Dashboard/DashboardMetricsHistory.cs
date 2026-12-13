// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Dashboard;

using System.Diagnostics.Metrics;
using BridgingIT.DevKit.Common;

/// <summary>Collects a bounded, process-local history of aggregate counters and duration histograms.</summary>
/// <example><code>using var history = new DashboardMetricsHistory(chart.Series);</code></example>
public sealed partial class DashboardMetricsHistory : IDisposable, IMetricsStorageSource
{
    private const int RetainedSeconds = 900;
    private readonly IMetricsControl control;
    private readonly bool metricsAvailable;
    private readonly object gate = new();
    private readonly MeterListener listener = new();
    private readonly DashboardWorkloadSeries[] series;
    private readonly Dictionary<string, int> indices;
    private readonly SortedDictionary<long, Bucket> buckets = [];
    private readonly TimeProvider clock;
    private DateTimeOffset started;
    private bool observed;
    private bool disposed;

    /// <summary>Starts listening immediately, independently of dashboard requests.</summary>
    /// <param name="series">Exact aggregate instrument names to collect.</param>
    /// <param name="timeProvider">The optional clock used for bucket boundaries.</param>
    /// <param name="feature">The stable feature identity used to separate retained history streams.</param>
    /// <param name="control">Optional shared runtime collection controls.</param>
    /// <example><code>using var history = new DashboardMetricsHistory(series, feature: "jobs");</code></example>
    public DashboardMetricsHistory(IEnumerable<DashboardWorkloadSeries> series, TimeProvider timeProvider = null, string feature = "app", IMetricsControl control = null, bool metricsAvailable = true)
    {
        this.control = control;
        this.metricsAvailable = metricsAvailable;
        ArgumentNullException.ThrowIfNull(series);
        this.series = series.DistinctBy(item => item.InstrumentName).ToArray();
        this.indices = this.series.Select((item, index) => (item.InstrumentName, index))
            .ToDictionary(item => item.InstrumentName, item => item.index, StringComparer.Ordinal);
        this.clock = timeProvider ?? TimeProvider.System;
        this.started = this.clock.GetUtcNow();
        this.persistenceFeature = feature;
        this.listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Meter.Name == Metrics.MeterName && this.indices.ContainsKey(instrument.Name))
            {
                owner.EnableMeasurementEvents(instrument);
            }
        };

        this.listener.SetMeasurementEventCallback<long>((instrument, value, _, _) => this.Record(instrument.Name, value));
        this.listener.SetMeasurementEventCallback<double>((instrument, value, _, _) => this.Record(instrument.Name, value));
        this.listener.Start();
    }

    /// <summary>Returns completed one-second intervals; a partial startup interval uses its actual duration.</summary>
    /// <param name="enabled">Whether the host has enabled the metrics service. Unavailable values remain null.</param>
    /// <returns>A JSON-ready bounded snapshot with missing duration observations represented by null.</returns>
    /// <example><code>var snapshot = history.Snapshot();</code></example>
    public object Snapshot(bool enabled = true)
    {
        lock (this.gate)
        {
            var current = this.clock.GetUtcNow().ToUnixTimeSeconds();
            this.Trim(current);
            var samples = this.CreateSamples(enabled, current);
            return new { enabled, sourceStatus = this.control?.IsCollectionEnabled == false ? "Collection paused" : null, observed = this.observed, startedAt = this.started, bucketSeconds = 1, samples = this.storageHistory.Merge(samples) };
        }
    }

    private Sample[] CreateSamples(bool enabled, long current, DateTimeOffset? after = null)
    {
        var first = Math.Max(this.started.ToUnixTimeSeconds(), current - RetainedSeconds);
        var offsets = Enumerable.Range(0, (int)Math.Max(0, current - first)).Where(offset => this.control?.WasCollectionPaused(DateTimeOffset.FromUnixTimeSeconds(first + offset), DateTimeOffset.FromUnixTimeSeconds(first + offset + 1)) != true);
        if (after.HasValue)
        {
            var completed = offsets.ToArray();
            var latest = completed.Length > 0 ? completed[^1] : -1;
            // The latest unpaused interval still supplies a checkpoint when its history was acknowledged independently.
            offsets = completed.Where(offset => offset == latest || DateTimeOffset.FromUnixTimeSeconds(first + offset + 1) > after.Value);
        }

        return offsets.Select(offset =>
        {
            var second = first + offset;
            this.buckets.TryGetValue(second, out var bucket);
            var seconds = Math.Min(1, ((second + 1) * 1000 - this.started.ToUnixTimeMilliseconds()) / 1000d);
            var values = new Dictionary<string, double?>(StringComparer.Ordinal);
            for (var i = 0; i < this.series.Length; i++)
            {
                var sum = bucket?.Sums[i] ?? 0;
                var count = bucket?.Counts[i] ?? 0;
                values[this.series[i].InstrumentName] = !enabled ? null : this.series[i].IsDuration
                    ? count > 0 ? sum / count : null
                    : sum / seconds;
            }

            return new Sample(DateTimeOffset.FromUnixTimeSeconds(second + 1), values);
        }).ToArray();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (this.gate)
        {
            this.disposed = true;
        }

        this.listener.Dispose();
    }

    private void Record(string name, double value)
    {
        if (this.control?.IsCollectionEnabled == false || !double.IsFinite(value) || value < 0)
        {
            return;
        }

        lock (this.gate)
        {
            if (this.disposed)
            {
                return;
            }

            var second = this.clock.GetUtcNow().ToUnixTimeSeconds();
            this.Trim(second);
            if (!this.buckets.TryGetValue(second, out var bucket))
            {
                this.buckets[second] = bucket = new Bucket(this.series.Length);
            }

            var index = this.indices[name];
            bucket.Sums[index] += value;
            bucket.Counts[index]++;
            this.observed = true;
        }
    }

    private void Trim(long current)
    {
        while (this.buckets.Count > 0 && this.buckets.First().Key < current - RetainedSeconds)
        {
            this.buckets.Remove(this.buckets.First().Key);
        }
    }

    private sealed class Bucket(int size)
    {
        public double[] Sums { get; } = new double[size];

        public int[] Counts { get; } = new int[size];
    }

    private sealed record Sample(DateTimeOffset At, Dictionary<string, double?> Values);
}
