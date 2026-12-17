// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Dashboard;

using Microsoft.Extensions.Logging;
using BridgingIT.DevKit.Common;
using DevKitMetrics = BridgingIT.DevKit.Common.Metrics;

/// <summary>Samples existing runtime and HTTP snapshots into bounded process-local chart history.</summary>
/// <example><code>using var history = new DashboardSystemHistory(runtimeSnapshots, requestSnapshots);</code></example>
public sealed partial class DashboardSystemHistory : IDisposable, IMetricsStorageSource
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);
    private static readonly MetricsGroupKey Runtime = new("system", "runtime");
    private static readonly MetricsGroupKey Http = new("system", "http");
    private readonly MetricsHealthRegistry health;
    private readonly IMetricsControl control;
    private long collectionVersion;
    private readonly object gate = new();
    private readonly Queue<Sample> samples = new();
    private readonly Queue<double> cpuSamples = new();
    private readonly IDotNetMetricsSnapshotService runtime;
    private readonly IAspNetMetricsSnapshotService requests;
    private readonly TimeProvider clock;
    private readonly ILogger<DashboardSystemHistory> logger;
    private readonly ITimer timer;
    private DateTimeOffset started;
    private AspNetMetricsSnapshotModel previous;
    private DateTimeOffset previousAt;
    private DotNetMetricsSnapshotModel latestRuntime;
    private bool runtimeAvailable;
    private bool requestsAvailable;
    private bool disposed;

    /// <summary>Gets the runtime charts shared by System diagnostics and the Metrics .NET tab.</summary>
    /// <example><code>var charts = DashboardSystemHistory.RuntimeCharts;</code></example>
    public static IReadOnlyList<DashboardWorkloadChart> RuntimeCharts { get; } =
    [
        new("CPU usage", "%", [new("cpu", "Process"), new("cpuMean", "5-sample mean")])
            { Description = "Process CPU usage compared with its rolling mean over the last five samples. The mean smooths short spikes." },
        new("Memory", "MB", [new("workingSet", "Working set"), new("privateMemory", "Private"), new("managedMemory", "Managed"), new("heap", "GC heap")])
            { Description = "Working set, private memory, managed allocations and the GC heap overlap. Adding these values would count some memory twice." }
    ];

    /// <summary>Gets the HTTP charts shared by System diagnostics and the Metrics ASP.NET tab.</summary>
    /// <example><code>var charts = DashboardSystemHistory.RequestCharts;</code></example>
    public static IReadOnlyList<DashboardWorkloadChart> RequestCharts { get; } =
    [
        new("Request rate", "requests/s", [new("started", "Started"), new("completed", "Completed"), new("failed", "Failed (5xx)")])
            { Description = "Requests started and completed per second. The failure line counts responses with HTTP status 500–599." },
        new("Request latency", "ms", [new("latency", "Interval mean", true), new("lifetimeLatency", "Recorded mean", true)])
            { Description = "Mean request duration in the latest interval compared with the mean across all recorded requests." }
    ];

    /// <summary>Defines the combined runtime and HTTP charts.</summary>
    /// <example><code>var charts = DashboardSystemHistory.Charts;</code></example>
    public static readonly IReadOnlyList<DashboardWorkloadChart> Charts = [.. RuntimeCharts, .. RequestCharts];

    /// <summary>Starts sampling once per second, independently of browser requests.</summary>
    /// <param name="runtime">Optional existing runtime snapshot service.</param>
    /// <param name="requests">Optional existing request snapshot service.</param>
    /// <param name="timeProvider">Optional clock and timer provider.</param>
    /// <param name="logger">Optional logger for source failures.</param>
    /// <param name="control">Optional shared runtime collection controls.</param>
    /// <param name="health">Receives runtime and HTTP outcomes from the existing sampler.</param>
    /// <example><code>using var history = new DashboardSystemHistory(runtime, requests, control: control);</code></example>
    public DashboardSystemHistory(IDotNetMetricsSnapshotService runtime = null, IAspNetMetricsSnapshotService requests = null,
        TimeProvider timeProvider = null, ILogger<DashboardSystemHistory> logger = null, IMetricsControl control = null,
        MetricsHealthRegistry health = null)
    {
        this.control = control;
        this.runtime = runtime;
        this.requests = requests;
        this.clock = timeProvider ?? TimeProvider.System;
        this.logger = logger;
        this.health = health;
        this.started = this.clock.GetUtcNow();
        health?.RegisterGroup(Runtime, Interval, unavailableReason: runtime is null ? "unsupported" : null);
        health?.RegisterGroup(Http, Interval, unavailableReason: requests is null ? "unsupported" : null);
        this.timer = this.clock.CreateTimer(_ => this.Capture(), null, TimeSpan.Zero, Interval);
    }

    /// <summary>Returns at most fifteen minutes of samples; polling never adds observations.</summary>
    /// <returns>A JSON-ready chart snapshot with combined runtime and request source availability.</returns>
    /// <example><code>var samples = history.Snapshot();</code></example>
    public object Snapshot() => this.Snapshot(null);

    /// <summary>Returns bounded history with availability for the selected runtime or request view.</summary>
    /// <param name="view">The optional source view, dotnet or aspnet. Other values report combined source availability.</param>
    /// <returns>A JSON-ready chart snapshot with missing measurements represented by null.</returns>
    /// <example><code>var samples = history.Snapshot("dotnet");</code></example>
    public object Snapshot(string view)
    {
        lock (this.gate)
        {
            this.Trim(this.clock.GetUtcNow());
            var includeRuntime = view != "aspnet";
            var includeRequests = view != "dotnet";
            var sourceStatus = this.control?.IsCollectionEnabled == false ? "Collection paused" : (includeRuntime && !this.runtimeAvailable, includeRequests && !this.requestsAvailable) switch
            {
                (true, true) => "Runtime and HTTP metrics unavailable",
                (true, false) => "Runtime metrics unavailable",
                (false, true) => "HTTP metrics unavailable",
                _ => null
            };

            return new
            {
                enabled = includeRuntime && this.runtime is not null || includeRequests && this.requests is not null,
                observed = this.samples.Count > 0 && (includeRuntime && this.runtimeAvailable || includeRequests && this.requestsAvailable),
                sourceStatus,
                startedAt = this.started,
                bucketSeconds = 1,
                samples = MetricsStorageHistory.WithGaps(this.samples)
            };
        }
    }

    /// <summary>Clears runtime and HTTP history and starts a fresh sampling baseline.</summary>
    /// <example><code>history.Clear();</code></example>
    public void Clear()
    {
        lock (this.gate)
        {
            this.samples.Clear();
            this.cpuSamples.Clear();
            this.previous = null;
            this.previousAt = default;
            this.started = this.clock.GetUtcNow();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (this.gate)
        {
            this.disposed = true;
        }

        this.timer.Dispose();
    }

    private void Capture()
    {
        using var admission = this.control?.TryBeginOperation(MetricsActivity.Collection);
        if (this.control is not null && admission is null) return;
        lock (this.gate)
        {
            if (this.disposed) return;
            var version = this.control?.GetState().CollectionVersion ?? 0;
            if (version != this.collectionVersion) { this.previous = null; this.previousAt = default; this.cpuSamples.Clear(); this.collectionVersion = version; }

            var at = this.clock.GetUtcNow();
            var runtimeAttempt = this.runtime is null ? null : this.health?.BeginAttempt(Runtime);
            var httpAttempt = this.requests is null ? null : this.health?.BeginAttempt(Http);
            var dotNet = this.Read(() => this.runtime?.GetSnapshot());
            var http = this.Read(() => this.requests?.GetSnapshot());
            if (this.disposed || this.control is not null && (!this.control.IsCollectionEnabled || this.control.GetState().CollectionVersion != version)) return;
            this.latestRuntime = dotNet;
            this.runtimeAvailable = dotNet is not null;
            this.requestsAvailable = http is not null;
            var values = Charts.SelectMany(chart => chart.Series).ToDictionary(series => series.InstrumentName, _ => (double?)null);
            if (dotNet is not null)
            {
                this.cpuSamples.Enqueue(dotNet.CpuUsagePercent);
                while (this.cpuSamples.Count > 5) this.cpuSamples.Dequeue();
                values["cpu"] = dotNet.CpuUsagePercent;
                values["cpuMean"] = this.cpuSamples.Average();
                values["workingSet"] = dotNet.WorkingSetMb;
                values["privateMemory"] = dotNet.PrivateMemoryMb;
                values["managedMemory"] = dotNet.ManagedMemoryMb;
                values["heap"] = dotNet.HeapSizeMb;
            }
            else this.cpuSamples.Clear();

            if (http is not null)
            {
                var completed = Completed(http);
                values["lifetimeLatency"] = completed > 0 ? http.TotalLatencyMs / (double)completed : null;
                var elapsed = (at - this.previousAt).TotalSeconds;
                if (this.previous is not null && elapsed > 0 && http.TotalRequests >= this.previous.TotalRequests &&
                    completed >= Completed(this.previous) && http.FailedRequests >= this.previous.FailedRequests &&
                    http.TotalLatencyMs >= this.previous.TotalLatencyMs && http.ProcessStartedAtUtc == this.previous.ProcessStartedAtUtc && http.AccumulationVersion == this.previous.AccumulationVersion)
                {
                    var count = completed - Completed(this.previous);
                    values["started"] = (http.TotalRequests - this.previous.TotalRequests) / elapsed;
                    values["completed"] = count / elapsed;
                    values["failed"] = (http.FailedRequests - this.previous.FailedRequests) / elapsed;
                    values["latency"] = count > 0 ? (http.TotalLatencyMs - this.previous.TotalLatencyMs) / (double)count : null;
                }
            }

            this.previous = http;
            this.previousAt = at;
            if (runtimeAttempt is not null) this.health.CompleteAttempt(runtimeAttempt, dotNet is null ? null : at, dotNet is null ? "read-failed" : null);
            if (httpAttempt is not null)
            {
                var baseline = http is not null && !values["completed"].HasValue;
                this.health.CompleteAttempt(httpAttempt, http is null || baseline ? null : at, http is null ? "read-failed" : null, baseline);
            }

            this.samples.Enqueue(new Sample(at, values, version));
            this.Trim(at);
        }
    }

    private T Read<T>(Func<T> read) where T : class
    {
        try { return read(); }
        catch (Exception exception)
        {
            this.logger?.LogDebug(exception, "[{LogKey}] System diagnostic metric source failed ({Source})", DevKitMetrics.LogKey, typeof(T).Name);
            return null;
        }
    }

    private static long Completed(AspNetMetricsSnapshotModel snapshot) =>
        snapshot.Status1xx + snapshot.Status2xx + snapshot.Status3xx + snapshot.Status4xx + snapshot.Status5xx;

    private void Trim(DateTimeOffset at)
    {
        while (this.samples.Count > 900) this.samples.Dequeue();
    }

    private sealed record Sample(DateTimeOffset At, Dictionary<string, double?> Values, long CollectionVersion = 0);
}
