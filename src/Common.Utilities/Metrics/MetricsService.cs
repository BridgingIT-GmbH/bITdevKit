// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;

/// <summary>
/// Provides an easy-to-use abstraction for applications that want to emit custom devkit metrics.
/// </summary>
/// <example>
/// <code>
/// public sealed class InventoryService(IMetricsService metrics)
/// {
///     public async Task RefreshAsync()
///     {
///         using var operation = metrics.Track("inventory_refresh", "warehouse_a");
///         await Task.Delay(10);
///     }

/// }

/// </code>
/// </example>
public interface IMetricsService : IMetricsControl
{
    /// <summary>
    /// Builds a metric series name from a family and optional dynamic parts.
    /// </summary>
    /// <param name="family">The metric family.</param>
    /// <param name="parts">Optional dynamic suffix parts.</param>
    /// <returns>The normalized metric series name.</returns>
    string Series(string family, params string[] parts);

    /// <summary>
    /// Captures a start timestamp for later duration recording.
    /// </summary>
    /// <returns>A guarded timestamp, or an invalid token when collection is disabled.</returns>
    /// <example><code>var started = metrics.StartTimestamp();</code></example>
    MetricsTimestamp StartTimestamp();

    /// <summary>Checks that a duration start still belongs to the active collection epoch.</summary>
    /// <example><code>if (metrics.IsTimestampValid(started)) metrics.RecordHistogram("bdk_orders_rate", value);</code></example>
    bool IsTimestampValid(MetricsTimestamp started);

    /// <summary>
    /// Increments a cumulative counter series by one.
    /// </summary>
    /// <param name="family">The metric family.</param>
    /// <param name="parts">Optional dynamic suffix parts.</param>
    void Increment(string family, params string[] parts);

    /// <summary>
    /// Increments a failure counter series by one.
    /// </summary>
    /// <param name="family">The base metric family.</param>
    /// <param name="parts">Optional dynamic suffix parts.</param>
    void IncrementFailure(string family, params string[] parts);

    /// <summary>
    /// Adjusts a current live-view series, including during collection pauses to preserve paired updates.
    /// </summary>
    /// <param name="family">The base metric family.</param>
    /// <param name="value">The delta to apply.</param>
    /// <param name="parts">Optional dynamic suffix parts.</param>
    /// <example><code>metrics.ChangeCurrent("bdk_jobs_execute", 1);</code></example>
    void ChangeCurrent(string family, int value, params string[] parts);

    /// <summary>
    /// Records a duration histogram value in milliseconds.
    /// </summary>
    /// <param name="family">The base metric family.</param>
    /// <param name="startedTimestamp">The timestamp captured earlier.</param>
    /// <param name="parts">Optional dynamic suffix parts.</param>
    void RecordDuration(string family, MetricsTimestamp startedTimestamp, params string[] parts);

    /// <summary>
    /// Adds a value to a cumulative counter.
    /// </summary>
    /// <param name="name">The complete instrument name.</param>
    /// <param name="value">The value to add.</param>
    /// <param name="tags">Optional measurement tags.</param>
    void AddCounter(
        string name,
        long value = 1,
        ReadOnlySpan<MetricTag> tags = default);

    /// <summary>
    /// Adds a delta to a live up/down counter, including during collection pauses to preserve paired updates.
    /// </summary>
    /// <param name="name">The complete instrument name.</param>
    /// <param name="value">The positive or negative delta.</param>
    /// <param name="tags">Optional measurement tags.</param>
    /// <example><code>metrics.AddUpDownCounter("bdk_jobs_active", -1);</code></example>
    void AddUpDownCounter(
        string name,
        long value,
        ReadOnlySpan<MetricTag> tags = default);

    /// <summary>
    /// Records a long histogram sample.
    /// </summary>
    /// <param name="name">The complete instrument name.</param>
    /// <param name="value">The sample value.</param>
    /// <param name="unit">The optional measurement unit.</param>
    /// <param name="tags">Optional measurement tags.</param>
    void RecordHistogram(
        string name,
        long value,
        string unit = null,
        ReadOnlySpan<MetricTag> tags = default);

    /// <summary>
    /// Records a double histogram sample.
    /// </summary>
    /// <param name="name">The complete instrument name.</param>
    /// <param name="value">The sample value.</param>
    /// <param name="unit">The optional measurement unit.</param>
    /// <param name="tags">Optional measurement tags.</param>
    void RecordHistogram(
        string name,
        double value,
        string unit = null,
        ReadOnlySpan<MetricTag> tags = default);

    /// <summary>
    /// Records elapsed milliseconds since a captured timestamp.
    /// </summary>
    /// <param name="name">The complete histogram name.</param>
    /// <param name="startedTimestamp">The timestamp returned by <see cref="StartTimestamp"/>.</param>
    /// <param name="tags">Optional measurement tags.</param>
    void RecordHistogramDuration(
        string name,
        MetricsTimestamp startedTimestamp,
        ReadOnlySpan<MetricTag> tags = default);

    /// <summary>
    /// Sets the current value exposed by an observable gauge.
    /// </summary>
    /// <param name="name">The complete instrument name.</param>
    /// <param name="value">The current gauge value.</param>
    void SetGauge(string name, long value);

    /// <summary>
    /// Starts a tracked metrics scope that increments totals and current values and records duration on dispose.
    /// </summary>
    /// <param name="family">The base metric family.</param>
    /// <param name="parts">Optional dynamic suffix parts.</param>
    /// <returns>A disposable scope that completes the tracked operation.</returns>
    IDisposable Track(string family, params string[] parts);

    /// <summary>Registers a fixed-name gauge callback; disposing the registration disables its observer.</summary>
    /// <example><code>using var gauge = metrics.RegisterObservableGauge("bdk_queue_depth", () => [new(42)], "{item}");</code></example>
    IDisposable RegisterObservableGauge(string name, Func<IEnumerable<MetricGaugeMeasurement>> observe, string unit = null);

}

/// <summary>
/// Default implementation of <see cref="IMetricsService"/> backed by the shared devkit meter.
/// </summary>
/// <example><code>using var service = new MetricsService();</code></example>
public sealed partial class MetricsService : IMetricsService, IDisposable
{
    private static readonly IDisposable EmptyScope = new EmptyMetricsScope();
    private readonly ConcurrentDictionary<string, InstrumentDefinition> definitions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Counter<long>>> counters = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<UpDownCounter<long>>> upDownCounters = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Name, string Unit), Lazy<Histogram<long>>> longHistograms = new();
    private readonly ConcurrentDictionary<(string Name, string Unit), Lazy<Histogram<double>>> doubleHistograms = new();
    private readonly ConcurrentDictionary<string, long> gaugeValues = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<ObservableGauge<long>>> gauges = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<GaugeObserver>> observers = new(StringComparer.Ordinal);
    private readonly Meter meter;
    private readonly bool ownsMeter;
    private readonly IMetricsControl control;
    private readonly MetricsHealthRegistry health;
    private readonly KeyValuePair<string, object>[] ownerTags;
    private int disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="MetricsService"/> class.
    /// </summary>
    /// <param name="meterFactory">The optional factory used exclusively by this service to create the shared devkit meter.</param>
    /// <param name="control">Optional shared runtime controls; standalone services create their own control.</param>
    /// <param name="identities">The cached producing node and run; standalone services use the process descriptor.</param>
    /// <param name="health">Optional recorder for the producing run's feature-level activity and failures.</param>
    /// <example>
    /// <code>
    /// services.AddMetrics(options => options.Enabled());
    /// </code>
    /// </example>
    public MetricsService(IMeterFactory meterFactory = null, IMetricsControl control = null, INodeIdentityProvider identities = null, MetricsHealthRegistry health = null)
    {
        this.health = health;
        this.control = control ?? new MetricsControl(new(), new());
        var node = (identities ?? new NodeIdentityProvider()).GetCurrent();
        this.ownerTags = [new("node_id", node.NodeId), new("run_id", node.RunId.ToString("N"))];
        if (meterFactory is null)
        {
            this.meter = new Meter(Metrics.MeterName);
            this.ownsMeter = true;
            return;
        }

        try
        {
            this.meter = meterFactory.Create(Metrics.MeterName);
        }
        catch (Exception exception) when (!IsFatal(exception))
        {
            this.meter = null;
        }
    }

    /// <inheritdoc />
    public string Series(string family, params string[] parts)
    {
        return Metrics.Series(family, parts);
    }

    /// <inheritdoc />
    public MetricsTimestamp StartTimestamp()
    {
        var state = this.control.GetState();
        return this.IsUnusable || !state.CollectionEnabled ? default : new(Stopwatch.GetTimestamp(), state.CollectionVersion);
    }

    /// <inheritdoc />
    public bool IsTimestampValid(MetricsTimestamp started) => started.Value != 0 && !this.IsUnavailable && started.CollectionVersion == this.control.GetState().CollectionVersion;

    /// <inheritdoc />
    public void Increment(string family, params string[] parts)
    {
        if (this.IsUnavailable) return;
        this.AddCounter(this.Series(family, parts));
    }

    /// <inheritdoc />
    public void IncrementFailure(string family, params string[] parts)
    {
        if (this.IsUnavailable) return;
        var series = this.Series(family, parts);
        this.AddCounter(Metrics.FailureSeries(series));
    }

    /// <inheritdoc />
    public void ChangeCurrent(string family, int value, params string[] parts)
    {
        if (this.IsUnusable) return;
        var series = this.Series(family, parts);
        this.AddUpDownCounter(Metrics.CurrentSeries(series), value);
    }

    /// <inheritdoc />
    public void RecordDuration(string family, MetricsTimestamp startedTimestamp, params string[] parts)
    {
        if (this.IsUnavailable) return;
        var series = this.Series(family, parts);
        this.RecordHistogramDuration(Metrics.DurationSeries(series), startedTimestamp);
    }

    /// <inheritdoc />
    /// <example><code>metrics.AddCounter("bdk_jobs_execute");</code></example>
    public void AddCounter(
        string name,
        long value = 1,
        ReadOnlySpan<MetricTag> tags = default)
    {
        if (this.IsUnavailable ||
            string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        name = Metrics.NormalizeName(name);
        if (!this.TryRegisterDefinition(name, InstrumentKind.Counter, null, out var recording)) return;

        try
        {
            var counter = this.counters.GetOrAdd(
                name,
                key => new Lazy<Counter<long>>(
                    () => this.meter.CreateCounter<long>(key),
                    LazyThreadSafetyMode.ExecutionAndPublication)).Value;
            var tagList = this.CreateTagList(tags);
            counter.Add(value, in tagList);
            recording.Succeeded();
        }
        catch (Exception exception) when (!IsFatal(exception))
        {
            recording.Failed("recording-failed");
        }
    }

    /// <inheritdoc />
    /// <example><code>metrics.AddUpDownCounter("bdk_jobs_execute_current", 1);</code></example>
    public void AddUpDownCounter(
        string name,
        long value,
        ReadOnlySpan<MetricTag> tags = default)
    {
        this.AddUpDownCounter(name, value, tags, null);
    }

    private void AddUpDownCounter(string name, long value, ReadOnlySpan<MetricTag> tags, long? startVersion)
    {
        // Current work must stay balanced when paired updates straddle a collection pause.
        if (this.IsUnusable ||
            string.IsNullOrWhiteSpace(name) ||
            value == 0)
        {
            return;
        }

        name = Metrics.NormalizeName(name);
        if (!this.TryRegisterDefinition(name, InstrumentKind.UpDownCounter, null, out var recording, startVersion)) return;

        try
        {
            var counter = this.upDownCounters.GetOrAdd(
                name,
                key => new Lazy<UpDownCounter<long>>(
                    () => this.meter.CreateUpDownCounter<long>(key),
                    LazyThreadSafetyMode.ExecutionAndPublication)).Value;
            var tagList = this.CreateTagList(tags);
            counter.Add(value, in tagList);
            recording.Succeeded();
        }
        catch (Exception exception) when (!IsFatal(exception))
        {
            recording.Failed("recording-failed");
        }
    }

    /// <inheritdoc />
    /// <example><code>metrics.RecordHistogram("bdk_blobstorage_size", 4096L, "By");</code></example>
    public void RecordHistogram(
        string name,
        long value,
        string unit = null,
        ReadOnlySpan<MetricTag> tags = default)
    {
        if (this.IsUnavailable ||
            string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        name = Metrics.NormalizeName(name);
        if (!this.TryRegisterDefinition(name, InstrumentKind.LongHistogram, unit, out var recording)) return;

        try
        {
            var histogram = this.longHistograms.GetOrAdd(
                (name, unit),
                key => new Lazy<Histogram<long>>(
                    () => this.meter.CreateHistogram<long>(key.Name, key.Unit),
                    LazyThreadSafetyMode.ExecutionAndPublication)).Value;
            var tagList = this.CreateTagList(tags);
            histogram.Record(value, in tagList);
            recording.Succeeded();
        }
        catch (Exception exception) when (!IsFatal(exception))
        {
            recording.Failed("recording-failed");
        }
    }

    /// <inheritdoc />
    /// <example><code>metrics.RecordHistogram("bdk_jobs_execute_duration", 0.25, "ms");</code></example>
    public void RecordHistogram(
        string name,
        double value,
        string unit = null,
        ReadOnlySpan<MetricTag> tags = default)
    {
        if (this.IsUnavailable ||
            string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        name = Metrics.NormalizeName(name);
        if (!this.TryRegisterDefinition(name, InstrumentKind.DoubleHistogram, unit, out var recording)) return;

        try
        {
            var histogram = this.doubleHistograms.GetOrAdd(
                (name, unit),
                key => new Lazy<Histogram<double>>(
                    () => this.meter.CreateHistogram<double>(key.Name, key.Unit, advice: CreateAdvice(key.Unit)),
                    LazyThreadSafetyMode.ExecutionAndPublication)).Value;
            var tagList = this.CreateTagList(tags);
            histogram.Record(value, in tagList);
            recording.Succeeded();
        }
        catch (Exception exception) when (!IsFatal(exception))
        {
            recording.Failed("recording-failed");
        }
    }

    // The default OpenTelemetry boundaries stop at 10000, which puts every throughput sample in the last bucket.
    private static InstrumentAdvice<double> CreateAdvice(string unit) =>
        unit == "By/s"
            ? new InstrumentAdvice<double>
            {
                HistogramBucketBoundaries =
                [
                    1_000, 10_000, 100_000, 500_000, 1_000_000, 5_000_000, 10_000_000, 25_000_000, 50_000_000,
                    100_000_000, 250_000_000, 500_000_000, 1_000_000_000
                ]
            }

            : null;

    /// <inheritdoc />
    public void RecordHistogramDuration(
        string name,
        MetricsTimestamp startedTimestamp,
        ReadOnlySpan<MetricTag> tags = default)
    {
        if (!this.IsTimestampValid(startedTimestamp)) return;
        this.RecordHistogram(
            name,
            startedTimestamp.Elapsed.TotalMilliseconds,
            "ms",
            tags);
    }

    /// <inheritdoc />
    /// <example><code>metrics.SetGauge("bdk_queueing_depth", 7);</code></example>
    public void SetGauge(string name, long value)
    {
        if (this.IsUnusable ||
            string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        name = Metrics.NormalizeName(name);
        if (!this.TryRegisterDefinition(name, InstrumentKind.ObservableGauge, null, out var recording)) return;

        try
        {
            this.gaugeValues[name] = value;
            _ = this.gauges.GetOrAdd(
                name,
                key => new Lazy<ObservableGauge<long>>(
                    () => this.meter.CreateObservableGauge(
                        key,
                        () => this.ObserveGauge(key)),
                    LazyThreadSafetyMode.ExecutionAndPublication)).Value;
            recording.Succeeded();
        }
        catch (Exception exception) when (!IsFatal(exception))
        {
            recording.Failed("recording-failed");
        }
    }

    /// <inheritdoc />
    /// <example><code>using var gauge = metrics.RegisterObservableGauge("bdk_queueing_depth", () => [new(7)]);</code></example>
    public IDisposable RegisterObservableGauge(string name, Func<IEnumerable<MetricGaugeMeasurement>> observe, string unit = null)
    {
        if (this.IsUnusable || string.IsNullOrWhiteSpace(name) || observe is null) return EmptyScope;
        name = Metrics.NormalizeName(name);
        if (!this.TryRegisterDefinition(name, InstrumentKind.DoubleObservableGauge, unit, out _)) return EmptyScope;
        try
        {
            var observer = this.observers.GetOrAdd(name, key => new Lazy<GaugeObserver>(() =>
            {
                var result = new GaugeObserver(this.control, this.ownerTags);
                _ = this.meter.CreateObservableGauge<double>(key, result.Observe, unit);
                return result;
            }, LazyThreadSafetyMode.ExecutionAndPublication)).Value;
            return observer.Register(observe);
        }
        catch (Exception exception) when (!IsFatal(exception)) { return EmptyScope; }
    }

    /// <inheritdoc />
    public IDisposable Track(string family, params string[] parts)
    {
        if (this.IsUnavailable) return EmptyScope;
        using var admission = this.control.TryBeginOperation(MetricsActivity.Collection);
        if (admission is null) return EmptyScope;
        var version = this.control.GetState().CollectionVersion;
        var series = this.Series(family, parts);
        var startedTimestamp = this.StartTimestamp();

        this.AddCounter(series);
        this.AddUpDownCounter(Metrics.CurrentSeries(series), 1);

        return new Scope(this, series, startedTimestamp, version);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) == 0)
        {
            foreach (var observer in this.observers.Values.Where(value => value.IsValueCreated)) observer.Value.Clear();
            if (this.ownsMeter) this.meter?.Dispose();
        }
    }

    private bool IsUnusable => this.meter is null || Volatile.Read(ref this.disposed) != 0;

    private bool IsUnavailable => this.IsUnusable || !this.control.IsCollectionEnabled;

    private IEnumerable<Measurement<long>> ObserveGauge(string name)
    {
        if (!this.IsUnavailable) yield return new(this.gaugeValues.GetValueOrDefault(name), this.ownerTags);
    }

    private bool TryRegisterDefinition(string name, InstrumentKind kind, string unit, out Recording recording, long? startVersion = null)
    {
        var registered = this.definitions.GetOrAdd(name,
            static (key, request) => new InstrumentDefinition(request.kind, request.unit, MetricsFeatureNames.Resolve(key) ?? "custom"),
            (kind, unit));

        recording = default;
        if (this.health is not null && registered.Feature != "metrics" && kind != InstrumentKind.DoubleObservableGauge)
        {
            var state = this.control.GetState();
            if (state.CollectionEnabled && (!startVersion.HasValue || state.CollectionVersion == startVersion))
            {
                recording = new(this.health, registered.Feature, state.CollectionVersion);
            }
        }

        if (registered.Kind == kind && registered.Unit == unit) return true;
        recording.Failed("definition-conflict");
        return false;
    }

    private TagList CreateTagList(ReadOnlySpan<MetricTag> tags)
    {
        var result = new TagList(this.ownerTags);
        foreach (var tag in tags)
        {
            if (!string.IsNullOrWhiteSpace(tag.Name))
            {
                result.Add(tag.Name, tag.Value);
            }
        }

        return result;
    }

    private static bool IsFatal(Exception exception)
    {
        return exception is OutOfMemoryException or StackOverflowException or AccessViolationException;
    }

    private sealed class Scope(MetricsService metricsService, string series, MetricsTimestamp startedTimestamp, long version) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref this.disposed, 1) != 0)
            {
                return;
            }

            metricsService.AddUpDownCounter(Metrics.CurrentSeries(series), -1, default, version);
            if (version == metricsService.control.GetState().CollectionVersion) metricsService.RecordHistogramDuration(Metrics.DurationSeries(series), startedTimestamp);
        }
    }

    private sealed class EmptyMetricsScope : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class GaugeObserver(IMetricsControl control, KeyValuePair<string, object>[] ownerTags)
    {
        private Func<IEnumerable<MetricGaugeMeasurement>> callback;

        public IDisposable Register(Func<IEnumerable<MetricGaugeMeasurement>> observe) => Interlocked.CompareExchange(ref this.callback, observe, null) is null ? new GaugeRegistration(this, observe) : new GaugeRegistration(null, null);

        public void Remove(Func<IEnumerable<MetricGaugeMeasurement>> observe) => Interlocked.CompareExchange(ref this.callback, null, observe);

        public void Clear() => Interlocked.Exchange(ref this.callback, null);

        public IEnumerable<Measurement<double>> Observe()
        {
            if (!control.IsCollectionEnabled) return [];
            try
            {
                return (Volatile.Read(ref this.callback)?.Invoke() ?? []).Where(value => double.IsFinite(value.Value))
                    .Select(value => new Measurement<double>(value.Value, value.Tags.Select(tag => new KeyValuePair<string, object>(tag.Name, tag.Value)).Concat(value.Tags.Any(tag => tag.Name == "resource_id") ? [] : ownerTags).ToArray())).ToArray();
            }
            catch (Exception exception) when (!IsFatal(exception)) { return []; }
        }
    }

    private sealed class GaugeRegistration(GaugeObserver observer, Func<IEnumerable<MetricGaugeMeasurement>> callback) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref this.disposed, 1) == 0) observer?.Remove(callback);
        }
    }

    private readonly record struct InstrumentDefinition(InstrumentKind Kind, string Unit, string Feature);

    private readonly record struct Recording(MetricsHealthRegistry Registry, string Feature, long CollectionVersion)
    {
        /// <summary>Reports one admitted recording in the captured control version.</summary>
        /// <example><code>recording.Succeeded();</code></example>
        public void Succeeded() => this.Registry?.RecordSuccess(this.Feature, this.CollectionVersion);

        /// <summary>Reports a recording error using a bounded public reason.</summary>
        /// <example><code>recording.Failed("definition-conflict");</code></example>
        public void Failed(string reason) => this.Registry?.RecordFailure(this.Feature, reason, this.CollectionVersion);
    }

    private enum InstrumentKind
    {
        Counter,
        UpDownCounter,
        LongHistogram,
        DoubleHistogram,
        ObservableGauge,
        DoubleObservableGauge,
    }
}
