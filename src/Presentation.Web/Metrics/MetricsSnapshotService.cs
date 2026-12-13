// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Presentation.Web;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using BridgingIT.DevKit.Common;

/// <summary>
/// Provides live snapshots of the shared devkit meter grouped by feature area.
/// </summary>
/// <example>
/// <code>
/// var snapshot = snapshotService.GetSnapshot();
/// var available = snapshot.AvailableMetrics;
/// </code>
/// </example>
public interface IMetricsSnapshotService
{
    /// <summary>
    /// Captures the current devkit metrics snapshot.
    /// </summary>
    /// <returns>The grouped metrics snapshot.</returns>
    MetricsSnapshotModel GetSnapshot();
}

/// <summary>
/// Listens to the shared devkit meter and exposes grouped snapshots for system metrics endpoints.
/// </summary>
/// <example>
/// <code>
/// var snapshot = snapshotService.GetSnapshot();
/// var messaging = snapshot.Features["messaging"];
/// </code>
/// </example>
public partial class MetricsSnapshotService : IMetricsSnapshotService, IMetricsStorageSource, IClearableMetricsSnapshotService, IDisposable
{
    private static readonly HashSet<string> BaseSuccessSeries =
    [
        "bdk_messaging_publish",
        "bdk_messaging_handle",
        "bdk_domainevents_create",
        "bdk_requester_send",
        "bdk_requester_handle",
        "bdk_notifier_publish",
        "bdk_notifier_handle",
        "bdk_queueing_enqueue",
        "bdk_queueing_handle",
        "bdk_repositories_read",
        "bdk_repositories_write",
        "bdk_repositories_delete",
        "bdk_activeentity_read",
        "bdk_activeentity_write",
        "bdk_activeentity_delete",
        "bdk_jobscheduling_execute",
        "bdk_jobs_executions_completed",
        "bdk_jobs_occurrences_materialized",
        "bdk_jobs_events_accepted",
        "bdk_orchestrations_activity_execute",
        "bdk_orchestrations_finish",
        "bdk_composition_interception_operations",
        "bdk_blobstorage_operations",
        "bdk_filestorage_operations",
        "bdk_documentstorage_operations",
        "bdk_storagepermalinks_operations",
        "bdk_storagepermalinks_downloads",
        "bdk_storagepermalinks_sync_events"
    ];

    private static readonly HashSet<string> BaseFailureSeries =
    [
        "bdk_messaging_publish_failure",
        "bdk_messaging_handle_failure",
        "bdk_requester_send_failure",
        "bdk_requester_handle_failure",
        "bdk_notifier_publish_failure",
        "bdk_notifier_handle_failure",
        "bdk_queueing_enqueue_failure",
        "bdk_queueing_handle_failure",
        "bdk_repositories_read_failure",
        "bdk_repositories_write_failure",
        "bdk_repositories_delete_failure",
        "bdk_activeentity_read_failure",
        "bdk_activeentity_write_failure",
        "bdk_activeentity_delete_failure",
        "bdk_jobscheduling_execute_failure",
        "bdk_jobs_executions_failed",
        "bdk_jobs_executions_retried",
        "bdk_jobs_executions_timedout",
        "bdk_jobs_executions_cancelled",
        "bdk_jobs_executions_interrupted",
        "bdk_orchestrations_activity_execute_failure",
        "bdk_orchestrations_finish_failure",
        "bdk_composition_interception_operation_failures",
        "bdk_blobstorage_operation_failures",
        "bdk_filestorage_operation_failures",
        "bdk_documentstorage_operation_failures"
    ];

    private static readonly HashSet<string> BaseCurrentSeries =
    [
        "bdk_messaging_publish_current",
        "bdk_messaging_handle_current",
        "bdk_requester_send_current",
        "bdk_requester_handle_current",
        "bdk_notifier_publish_current",
        "bdk_notifier_handle_current",
        "bdk_queueing_enqueue_current",
        "bdk_queueing_handle_current",
        "bdk_repositories_read_current",
        "bdk_repositories_write_current",
        "bdk_repositories_delete_current",
        "bdk_jobscheduling_execute_current",
        "bdk_jobs_executions_active",
        "bdk_orchestrations_activity_execute_current",
        "bdk_composition_interception_operations_current",
        "bdk_blobstorage_uploads_active",
        "bdk_blobstorage_uploads_queued",
        "bdk_storagepermalinks_sync_queue_depth"
    ];

    private readonly IMetricsControl control;
    private readonly MetricsResourceCoordinator resources;
    private readonly MeterListener listener = new();
    private MetricAccumulators accumulators = new();
    private long accumulationVersion;
    private readonly ConcurrentDictionary<string, double> currentCounters = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, double> gauges = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> units = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, MetricInstrumentKind> instruments = new(StringComparer.Ordinal);
    private readonly DateTimeOffset processStartedAtUtc = new(Process.GetCurrentProcess().StartTime.ToUniversalTime());

    /// <summary>
    /// Starts an application-metrics listener with local collection controls and cached shared-resource authority.
    /// </summary>
    /// <param name="control">Optional shared runtime collection controls.</param>
    /// <param name="resources">The cached collector authority used to fence shared gauge observations.</param>
    /// <example><code>using var snapshots = new MetricsSnapshotService(control);</code></example>
    public MetricsSnapshotService(IMetricsControl control = null, MetricsResourceCoordinator resources = null)
    {
        this.control = control;
        this.resources = resources;
        this.listener.InstrumentPublished = (instrument, listener) =>
        {
            if (!string.Equals(instrument.Meter.Name, BridgingIT.DevKit.Common.Metrics.MeterName, StringComparison.Ordinal)
                || DatabaseMetricCatalog.IsInstrument(instrument.Name))
            {
                return;
            }

            this.instruments[instrument.Name] = GetInstrumentKind(instrument);
            this.units[instrument.Name] = instrument.Unit ?? string.Empty;
            // Typed usage snapshots have their own durable source. Do not invoke gauge callbacks whose values we discard.
            if (IsStorageUsageSeries(instrument.Name)) return;
            listener.EnableMeasurementEvents(instrument);
        };

        this.listener.SetMeasurementEventCallback<byte>((instrument, measurement, tags, state) => this.RecordMeasurement(instrument, measurement, tags));
        this.listener.SetMeasurementEventCallback<short>((instrument, measurement, tags, state) => this.RecordMeasurement(instrument, measurement, tags));
        this.listener.SetMeasurementEventCallback<int>((instrument, measurement, tags, state) => this.RecordMeasurement(instrument, measurement, tags));
        this.listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, state) => this.RecordMeasurement(instrument, measurement, tags));
        this.listener.SetMeasurementEventCallback<float>((instrument, measurement, tags, state) => this.RecordMeasurement(instrument, measurement, tags));
        this.listener.SetMeasurementEventCallback<double>((instrument, measurement, tags, state) => this.RecordMeasurement(instrument, measurement, tags));
        this.listener.SetMeasurementEventCallback<decimal>((instrument, measurement, tags, state) => this.RecordMeasurement(instrument, (double)measurement, tags));
        this.listener.Start();
    }

    /// <inheritdoc />
    public MetricsSnapshotModel GetSnapshot()
    {
        this.CollectObservableInstruments();
        var current = Volatile.Read(ref this.accumulators);

        var capturedAtUtc = DateTimeOffset.UtcNow;
        var snapshot = new MetricsSnapshotModel
        {
            CapturedAtUtc = capturedAtUtc,
            Meter = BridgingIT.DevKit.Common.Metrics.MeterName,
            AccumulationVersion = Interlocked.Read(ref this.accumulationVersion),
            ProcessStartedAtUtc = this.processStartedAtUtc,
            UptimeSeconds = Math.Max(0, (capturedAtUtc - this.processStartedAtUtc).TotalSeconds)
        };

        foreach (var pair in current.Counters.Concat(this.currentCounters).OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var featureName = GetFeatureName(pair.Key);
            if (featureName is null)
            {
                continue;
            }

            var feature = GetOrAddFeature(snapshot.Features, featureName);
            if (IsCurrentSeries(pair.Key) || this.instruments.GetValueOrDefault(pair.Key) == MetricInstrumentKind.UpDownCounter)
            {
                feature.Current[pair.Key] = pair.Value;
            }
            else
            {
                feature.Counters[pair.Key] = pair.Value;
            }
        }

        foreach (var pair in this.gauges.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var featureName = GetFeatureName(pair.Key);
            if (featureName is null)
            {
                continue;
            }

            var feature = GetOrAddFeature(snapshot.Features, featureName);
            feature.Current[pair.Key] = pair.Value;
        }

        foreach (var pair in current.Histograms.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var featureName = GetFeatureName(pair.Key);
            if (featureName is null)
            {
                continue;
            }

            var feature = GetOrAddFeature(snapshot.Features, featureName);
            var value = pair.Value.GetSnapshot();
            var unit = this.units.GetValueOrDefault(pair.Key, string.Empty);
            var multiplier = unit switch { "s" => 1000d, "ms" => 1d, "us" or "µs" => .001d, "ns" => .000001d, _ => 0d };

            var target = multiplier > 0 ? feature.Durations : feature.Histograms;
            target[pair.Key] = new BdkHistogramSnapshotModel
            {
                Count = value.Count,
                Unit = multiplier > 0 ? "ms" : unit,
                Sum = value.Sum * (multiplier > 0 ? multiplier : 1),
                Average = value.Count == 0 ? 0 : value.Sum / value.Count * (multiplier > 0 ? multiplier : 1),
                Max = value.Max * (multiplier > 0 ? multiplier : 1)
            };
        }

        return CompleteSnapshot(snapshot);
    }

    private static MetricsSnapshotModel CompleteSnapshot(MetricsSnapshotModel snapshot, bool preserveCurrentTotals = false)
    {
        foreach (var feature in snapshot.Features.Values)
        {
            feature.SuccessTotal = feature.Counters
                .Where(pair => BaseSuccessSeries.Contains(pair.Key))
                .Sum(pair => pair.Value);
            feature.FailureTotal = feature.Counters
                .Where(pair => BaseFailureSeries.Contains(pair.Key))
                .Sum(pair => pair.Value);
            if (!preserveCurrentTotals) feature.CurrentTotal = feature.Current
                .Where(pair => BaseCurrentSeries.Contains(pair.Key))
                .Sum(pair => pair.Value);
            feature.TopThroughput = feature.Counters
                .Where(pair => !IsFailureSeries(pair.Key))
                .OrderByDescending(pair => pair.Value)
                .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                .Take(5)
                .Select(pair => new MetricValueModel { Name = pair.Key, Value = pair.Value })
                .ToList();
            feature.TopCurrent = feature.Current
                .OrderByDescending(pair => pair.Value)
                .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                .Take(5)
                .Select(pair => new MetricValueModel { Name = pair.Key, Value = pair.Value })
                .ToList();
            feature.TopFailures = feature.Counters
                .Where(pair => IsFailureSeries(pair.Key))
                .OrderByDescending(pair => pair.Value)
                .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                .Take(5)
                .Select(pair => new MetricValueModel { Name = pair.Key, Value = pair.Value })
                .ToList();
            feature.LatencyHighlights = feature.Durations
                .OrderByDescending(pair => pair.Value.Average)
                .ThenByDescending(pair => pair.Value.Max)
                .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                .Take(5)
                .Select(pair => new MetricLatencyModel
                {
                    Name = pair.Key,
                    Count = pair.Value.Count,
                    Sum = pair.Value.Sum,
                    Average = pair.Value.Average,
                    Max = pair.Value.Max
                })
                .ToList();
        }

        snapshot.TopFailures = snapshot.Features.Values
            .SelectMany(feature => feature.TopFailures)
            .OrderByDescending(model => model.Value)
            .ThenBy(model => model.Name, StringComparer.Ordinal)
            .Take(10)
            .ToList();
        snapshot.TopThroughput = snapshot.Features.Values
            .SelectMany(feature => feature.TopThroughput)
            .OrderByDescending(model => model.Value)
            .ThenBy(model => model.Name, StringComparer.Ordinal)
            .Take(10)
            .ToList();
        snapshot.TopCurrent = snapshot.Features.Values
            .SelectMany(feature => feature.TopCurrent)
            .OrderByDescending(model => model.Value)
            .ThenBy(model => model.Name, StringComparer.Ordinal)
            .Take(10)
            .ToList();
        snapshot.LatencyHighlights = snapshot.Features.Values
            .SelectMany(feature => feature.LatencyHighlights)
            .OrderByDescending(model => model.Average)
            .ThenByDescending(model => model.Max)
            .ThenBy(model => model.Name, StringComparer.Ordinal)
            .Take(10)
            .ToList();
        snapshot.AvailableMetrics = BuildAvailableMetrics(snapshot.Features);

        return snapshot;
    }

    /// <summary>Discards accumulated counters and histograms while preserving live gauges and active-work counters.</summary>
    /// <example><code>snapshotService.Clear();</code></example>
    public void Clear()
    {
        Interlocked.Exchange(ref this.accumulators, new MetricAccumulators());
        this.gauges.Clear(); this.ownedGauges.Clear();
        Interlocked.Increment(ref this.accumulationVersion);
    }

    /// <summary>
    /// Releases the underlying meter listener.
    /// </summary>
    public void Dispose()
    {
        this.listener.Dispose();
    }

    private static BdkFeatureSnapshotModel GetOrAddFeature(Dictionary<string, BdkFeatureSnapshotModel> features, string featureName)
    {
        if (!features.TryGetValue(featureName, out var feature))
        {
            feature = new BdkFeatureSnapshotModel { Name = featureName };

            features[featureName] = feature;
        }

        return feature;
    }

    private static string GetFeatureName(string series) => MetricsFeatureNames.Resolve(series);

    private static MetricInstrumentKind GetInstrumentKind(Instrument instrument)
    {
        if (!instrument.GetType().IsGenericType)
        {
            return MetricInstrumentKind.Counter;
        }

        var definition = instrument.GetType().GetGenericTypeDefinition();
        if (definition == typeof(Histogram<>))
        {
            return MetricInstrumentKind.Histogram;
        }

        if (definition == typeof(ObservableGauge<>))
        {
            return MetricInstrumentKind.ObservableGauge;
        }

        return definition == typeof(UpDownCounter<>)
            ? MetricInstrumentKind.UpDownCounter
            : MetricInstrumentKind.Counter;
    }

    private static bool IsCurrentSeries(string series) =>
        series.EndsWith("_current", StringComparison.Ordinal) ||
        series.EndsWith("_active", StringComparison.Ordinal);

    private static bool IsFailureSeries(string series) =>
        series.EndsWith("_failure", StringComparison.Ordinal) ||
        series.EndsWith("_failures", StringComparison.Ordinal) ||
        series.EndsWith("_failed", StringComparison.Ordinal) ||
        series.EndsWith("_retried", StringComparison.Ordinal) ||
        series.EndsWith("_timedout", StringComparison.Ordinal) ||
        series.EndsWith("_cancelled", StringComparison.Ordinal) ||
        series.EndsWith("_interrupted", StringComparison.Ordinal);

    private static List<BdkMetricDescriptorModel> BuildAvailableMetrics(Dictionary<string, BdkFeatureSnapshotModel> features)
    {
        return features
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .SelectMany(pair =>
                pair.Value.Counters.Keys.Select(name => new BdkMetricDescriptorModel { Name = name, Feature = pair.Key, Kind = IsFailureSeries(name) ? "failure" : "total" })
                    .Concat(pair.Value.Current.Keys.Select(name => new BdkMetricDescriptorModel { Name = name, Feature = pair.Key, Kind = "current" }))
                    .Concat(pair.Value.Durations.Keys.Select(name => new BdkMetricDescriptorModel { Name = name, Feature = pair.Key, Kind = "duration", Unit = "ms" }))
                    .Concat(pair.Value.Histograms.Select(metric => new BdkMetricDescriptorModel { Name = metric.Key, Feature = pair.Key, Kind = "histogram", Unit = metric.Value.Unit })))
            .DistinctBy(model => model.Name)
            .OrderBy(model => model.Feature, StringComparer.Ordinal)
            .ThenBy(model => model.Kind, StringComparer.Ordinal)
            .ThenBy(model => model.Name, StringComparer.Ordinal)
            .ToList();
    }

    private static bool IsStorageUsageSeries(string name) =>
        name.StartsWith("bdk_filestorage_usage_", StringComparison.Ordinal) ||
        name.StartsWith("bdk_blobstorage_usage_", StringComparison.Ordinal) ||
        name.StartsWith("bdk_documentstorage_usage_", StringComparison.Ordinal);

    private void RecordMeasurement<T>(Instrument instrument, T measurement, ReadOnlySpan<KeyValuePair<string, object>> tags)
        where T : struct, IConvertible
    {
        if (DatabaseMetricCatalog.IsInstrument(instrument.Name)) return;
        if (IsStorageUsageSeries(instrument.Name))
        {
            var feature = false;
            foreach (var tag in tags)
            {
                if (tag.Key == "scope_kind" && tag.Value is "feature") feature = true;
            }

            if (!feature) return;
        }

        if (!this.instruments.TryGetValue(instrument.Name, out var kind))
        {
            return;
        }

        if (this.control?.IsCollectionEnabled == false && kind != MetricInstrumentKind.UpDownCounter) return;
        var numericValue = Convert.ToDouble(measurement);
        if (!double.IsFinite(numericValue)) return;
        if (kind == MetricInstrumentKind.ObservableGauge)
        {
            string resource = null, token = null; long fence = 0, generation = 0;
            foreach (var tag in tags)
            {
                if (tag.Key == "resource_id") resource = tag.Value as string;
                else if (tag.Key == "resource_lease_token") token = tag.Value as string;
                else if (tag.Key == "resource_lease_fence" && tag.Value is long f) fence = f;
                else if (tag.Key == "metrics_generation" && tag.Value is long g) generation = g;
            }

            if (resource is not null)
            {
                // Typed usage captures preserve the real measurement time, rather than the Meter poll time.
                if (instrument.Name.Contains("storage_usage_", StringComparison.Ordinal)) return;
                if (MetricsStorageIdentity.IsKey(resource) && Guid.TryParseExact(token, "N", out var parsed) && fence > 0 && generation > 0)
                    this.ownedGauges[(resource, instrument.Name)] = new(resource, parsed, fence, generation, DateTimeOffset.UtcNow, new(instrument.Name, (int)kind, instrument.Unit ?? "", 0, numericValue, 0));
                return;
            }

            this.gauges[instrument.Name] = numericValue;
            return;
        }

        if (kind == MetricInstrumentKind.UpDownCounter)
        {
            this.currentCounters.AddOrUpdate(instrument.Name, numericValue, (_, current) => current + numericValue);
            return;
        }

        var retained = Volatile.Read(ref this.accumulators);
        if (kind == MetricInstrumentKind.Histogram)
        {
            retained.Histograms.GetOrAdd(instrument.Name, _ => new HistogramAccumulator()).Add(numericValue);
            return;
        }

        retained.Counters.AddOrUpdate(instrument.Name, numericValue, (_, current) => current + numericValue);
    }

    private void CollectObservableInstruments()
    {
        if (this.control?.IsCollectionEnabled == false) return;
        try
        {
            this.listener.RecordObservableInstruments();
        }
        catch (Exception exception) when (
            exception is not OutOfMemoryException and
            not StackOverflowException and
            not AccessViolationException)
        {
            // Snapshot collection is best-effort and must remain available when an observer fails.
        }
    }

    private enum MetricInstrumentKind
    {
        Counter,
        UpDownCounter,
        Histogram,
        ObservableGauge
    }

    private sealed class MetricAccumulators
    {
        public readonly ConcurrentDictionary<string, double> Counters = new(StringComparer.Ordinal);
        public readonly ConcurrentDictionary<string, HistogramAccumulator> Histograms = new(StringComparer.Ordinal);
    }

    private sealed class HistogramAccumulator
    {
        private readonly Lock syncLock = new();
        private long count;
        private double sum;
        private double max;

        public void Add(double value)
        {
            lock (this.syncLock)
            {
                this.count++;
                this.sum += value;
                if (this.count == 1 || value > this.max)
                {
                    this.max = value;
                }
            }
        }

        /// <summary>Merges a prior aggregate without replaying individual observations.</summary>
        /// <example><code>histogram.Restore(2, 45, 30);</code></example>
        public void Restore(long count, double sum, double max)
        {
            lock (this.syncLock)
            {
                this.max = this.count == 0 ? max : Math.Max(this.max, max);
                this.count += count;
                this.sum += sum;
            }
        }

        public (long Count, double Sum, double Max) GetSnapshot()
        {
            lock (this.syncLock)
            {
                return (this.count, this.sum, this.max);
            }
        }
    }
}
