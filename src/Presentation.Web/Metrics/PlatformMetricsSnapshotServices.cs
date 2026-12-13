// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Presentation.Web;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using BridgingIT.DevKit.Common;

/// <summary>
/// Provides live snapshots of curated .NET runtime metrics.
/// </summary>
public interface IDotNetMetricsSnapshotService
{
    /// <summary>
    /// Gets snapshot.
    /// </summary>
    /// <returns>The result of the operation.</returns>
    DotNetMetricsSnapshotModel GetSnapshot();
}

/// <summary>
/// Provides live snapshots of curated ASP.NET request metrics.
/// </summary>
public interface IAspNetMetricsSnapshotService
{
    /// <summary>
    /// Gets snapshot.
    /// </summary>
    /// <returns>The result of the operation.</returns>
    AspNetMetricsSnapshotModel GetSnapshot();

    /// <summary>
    /// Gets route snapshot.
    /// </summary>
    /// <returns>The result of the operation.</returns>
    AspNetRouteMetricsSnapshotModel GetRouteSnapshot();
}

/// <summary>
/// Captures curated .NET runtime metrics from the current process and CLR.
/// </summary>
/// <example><code>var snapshots = new DotNetMetricsSnapshotService(control);</code></example>
public class DotNetMetricsSnapshotService(IMetricsControl control = null) : IDotNetMetricsSnapshotService
{
    private DotNetMetricsSnapshotModel lastSnapshot;
    private long collectionVersion;
    private readonly Lock syncLock = new();
    private readonly DateTimeOffset processStartedAtUtc = new(Process.GetCurrentProcess().StartTime.ToUniversalTime());
    private DateTimeOffset? lastCpuSampleAtUtc;
    private TimeSpan? lastTotalProcessorTime;
    private double lastCpuUsagePercent;

    /// <summary>
    /// Gets snapshot.
    /// </summary>
    /// <returns>The result of the operation.</returns>
    /// <example><code>var snapshot = snapshots.GetSnapshot();</code></example>
    public DotNetMetricsSnapshotModel GetSnapshot()
    {
        using var admission = control?.TryBeginOperation(MetricsActivity.Collection);
        if (control is not null && admission is null) return Volatile.Read(ref this.lastSnapshot) ?? new() { CapturedAtUtc = DateTimeOffset.UtcNow, ProcessStartedAtUtc = this.processStartedAtUtc };

        var version = control?.GetState().CollectionVersion ?? 0;
        lock (this.syncLock)
        {
            if (version != this.collectionVersion) { this.lastCpuSampleAtUtc = null; this.lastTotalProcessorTime = null; this.collectionVersion = version; }
        }

        var capturedAtUtc = DateTimeOffset.UtcNow;
        using var process = Process.GetCurrentProcess();
        process.Refresh();

        var gcInfo = GC.GetGCMemoryInfo();
        ThreadPool.GetAvailableThreads(out var workerAvailable, out var ioAvailable);
        ThreadPool.GetMaxThreads(out var workerMax, out var ioMax);

        var snapshot = new DotNetMetricsSnapshotModel
        {
            CapturedAtUtc = capturedAtUtc,
            ProcessStartedAtUtc = this.processStartedAtUtc,
            UptimeSeconds = Math.Max(0, (capturedAtUtc - this.processStartedAtUtc).TotalSeconds),
            CpuUsagePercent = this.SampleCpuUsage(capturedAtUtc, process.TotalProcessorTime),
            WorkingSetMb = ToMegabytes(process.WorkingSet64),
            PrivateMemoryMb = ToMegabytes(process.PrivateMemorySize64),
            ManagedMemoryMb = ToMegabytes(GC.GetTotalMemory(false)),
            HeapSizeMb = ToMegabytes(gcInfo.HeapSizeBytes),
            FragmentedMemoryMb = ToMegabytes(gcInfo.FragmentedBytes),
            TotalAllocatedMb = ToMegabytes(GC.GetTotalAllocatedBytes()),
            Gen0Collections = GC.CollectionCount(0),
            Gen1Collections = GC.CollectionCount(1),
            Gen2Collections = GC.CollectionCount(2),
            ThreadCount = process.Threads.Count,
            WorkerThreadsUsed = workerMax - workerAvailable,
            WorkerThreadsAvailable = workerAvailable,
            IoThreadsUsed = ioMax - ioAvailable,
            IoThreadsAvailable = ioAvailable,
            PendingWorkItems = SafePendingWorkItems()
        };

        Volatile.Write(ref this.lastSnapshot, snapshot);
        return snapshot;
    }

    private static double ToMegabytes(long bytes)
    {
        return ByteSize.ToMegabytes(bytes);
    }

    private static long SafePendingWorkItems()
    {
        try
        {
            return ThreadPool.PendingWorkItemCount;
        }
        catch
        {
            return -1;
        }
    }

    private double SampleCpuUsage(DateTimeOffset capturedAtUtc, TimeSpan totalProcessorTime)
    {
        lock (this.syncLock)
        {
            if (!this.lastCpuSampleAtUtc.HasValue || !this.lastTotalProcessorTime.HasValue)
            {
                this.lastCpuSampleAtUtc = capturedAtUtc;
                this.lastTotalProcessorTime = totalProcessorTime;
                this.lastCpuUsagePercent = 0;

                return this.lastCpuUsagePercent;
            }

            var elapsedSeconds = Math.Max(0, (capturedAtUtc - this.lastCpuSampleAtUtc.Value).TotalSeconds);
            var cpuSeconds = Math.Max(0, (totalProcessorTime - this.lastTotalProcessorTime.Value).TotalSeconds);

            if (elapsedSeconds > 0)
            {
                var sample = (cpuSeconds / (elapsedSeconds * Environment.ProcessorCount)) * 100d;
                this.lastCpuUsagePercent = Math.Clamp(sample, 0, 100);
            }

            this.lastCpuSampleAtUtc = capturedAtUtc;
            this.lastTotalProcessorTime = totalProcessorTime;

            return this.lastCpuUsagePercent;
        }
    }
}

/// <summary>
/// Collects lightweight ASP.NET request statistics for the metrics endpoint.
/// </summary>
/// <example><code>using var tracker = new AspNetMetricsTracker(); tracker.BeginRequest();</code></example>
public sealed partial class AspNetMetricsTracker(IMetricsControl control = null, MetricsHealthRegistry health = null) : IDisposable
{
    private TimeSpan collectionOrigin = control?.CollectionElapsed ?? TimeSpan.Zero;
    private readonly ReaderWriterLockSlim resetLock = new();
    private DateTimeOffset? metricsStartedAtUtc;
    private long accumulationVersion;
    private int disposed;
    private long totalRequests;
    private long activeRequests;
    private long maxObservedConcurrentRequests;
    private long failedRequests;
    private long totalLatencyMs;
    private long status1Xx;
    private long status2Xx;
    private long status3Xx;
    private long status4Xx;
    private long status5Xx;
    private long lastRequestUtcTicks;
    private readonly ConcurrentDictionary<string, AspNetRouteMetricsAccumulator> routes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Counts a started request and updates current concurrency.
    /// </summary>
    /// <example><code>var admission = tracker.BeginRequest();</code></example>
    public AspNetRequestAdmission BeginRequest()
    {
        this.TryBeginRequest(out var admission);
        return admission;
    }

    /// <summary>Starts tracking only while collection is enabled and returns the paired completion receipt.</summary>
    /// <example><code>if (tracker.TryBeginRequest(out var admission)) { /* complete with this receipt */ }</code></example>
    public bool TryBeginRequest(out AspNetRequestAdmission admission)
    {
        var state = control?.GetState();
        admission = state?.CollectionEnabled == false ? AspNetRequestAdmission.Rejected : new(this, true, state?.CollectionVersion ?? 0);
        if (!admission.Accepted) return false;
        this.resetLock.EnterReadLock();
        try
        {
            Interlocked.Increment(ref this.totalRequests);

            var active = Interlocked.Increment(ref this.activeRequests);
            var currentMax = Interlocked.Read(ref this.maxObservedConcurrentRequests);
            while (active > currentMax)
            {
                var original = Interlocked.CompareExchange(ref this.maxObservedConcurrentRequests, active, currentMax);
                if (original == currentMax)
                {
                    break;
                }

                currentMax = original;
            }
        }
        finally
        {
            this.resetLock.ExitReadLock();
        }

        return true;
    }

    /// <summary>
    /// Records a completed request and releases its active-work count.
    /// </summary>
    /// <param name="method">The method used by the operation.</param>
    /// <param name="route">The route used by the operation.</param>
    /// <param name="statusCode">The status code used by the operation.</param>
    /// <param name="elapsedMilliseconds">The elapsed milliseconds used by the operation.</param>
    /// <param name="finishedAtUtc">The finished at utc used by the operation.</param>
    /// <param name="admission">The matching receipt returned when this request began.</param>
    /// <example><code>tracker.CompleteRequest("GET", "/orders", 200, 15, DateTimeOffset.UtcNow, admission);</code></example>
    public void CompleteRequest(string method, string route, int statusCode, long elapsedMilliseconds, DateTimeOffset finishedAtUtc, AspNetRequestAdmission admission)
        => this.CompleteRequest(method, route, statusCode, elapsedMilliseconds, finishedAtUtc, admission, true);

    internal void CompleteRequest(string method, string route, int statusCode, long elapsedMilliseconds, DateTimeOffset finishedAtUtc,
        AspNetRequestAdmission admission, bool includeRecording)
    {
        if (admission?.TryComplete(this) != true) return;
        this.resetLock.EnterReadLock();
        try
        {
            var active = Interlocked.Read(ref this.activeRequests);
            while (active > 0)
            {
                var previous = Interlocked.CompareExchange(ref this.activeRequests, active - 1, active);
                if (previous == active) break;
                active = previous;
            }

            var state = control?.GetState();
            if (state?.CollectionEnabled == false || admission.CollectionVersion != (state?.CollectionVersion ?? 0)) return;
            Interlocked.Add(ref this.totalLatencyMs, elapsedMilliseconds);
            Interlocked.Exchange(ref this.lastRequestUtcTicks, finishedAtUtc.UtcTicks);

            if (statusCode >= 500)
            {
                Interlocked.Increment(ref this.failedRequests);
            }

            switch (statusCode / 100)
            {
                case 1:
                    Interlocked.Increment(ref this.status1Xx);
                    break;
                case 2:
                    Interlocked.Increment(ref this.status2Xx);
                    break;
                case 3:
                    Interlocked.Increment(ref this.status3Xx);
                    break;
                case 4:
                    Interlocked.Increment(ref this.status4Xx);
                    break;
                default:
                    Interlocked.Increment(ref this.status5Xx);
                    break;
            }

            if (!string.IsNullOrWhiteSpace(route))
            {
                var key = $"{method} {route}";
                var accumulator = this.routes.GetOrAdd(key, _ => new AspNetRouteMetricsAccumulator(method, route));
                accumulator.Record(statusCode, elapsedMilliseconds, finishedAtUtc);
            }

            if (includeRecording) health?.RecordSuccess("http", admission.CollectionVersion);
        }
        catch (Exception exception) when (includeRecording && exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            health?.RecordFailure("http", "recording-failed", admission.CollectionVersion);
            throw;
        }
        finally
        {
            this.resetLock.ExitReadLock();
        }
    }

    /// <summary>
    /// Captures current request values and aggregates for the current measurement period.
    /// </summary>
    /// <param name="processStartedAtUtc">The process started at utc used by the operation.</param>
    /// <returns>The result of the operation.</returns>
    /// <example><code>var snapshot = tracker.CreateSnapshot(processStartedAtUtc);</code></example>
    public AspNetMetricsSnapshotModel CreateSnapshot(DateTimeOffset processStartedAtUtc)
    {
        this.resetLock.EnterReadLock();
        try
        {
            var capturedAtUtc = DateTimeOffset.UtcNow;
            var total = Interlocked.Read(ref this.totalRequests);
            var failed = Interlocked.Read(ref this.failedRequests);
            var active = Interlocked.Read(ref this.activeRequests);
            var totalLatency = Interlocked.Read(ref this.totalLatencyMs);
            var uptimeSeconds = Math.Max(0, (capturedAtUtc - processStartedAtUtc).TotalSeconds);
            var measurementSeconds = this.restoredMeasurementSeconds + (control is null
                ? Math.Max(0, (capturedAtUtc - (this.metricsStartedAtUtc ?? processStartedAtUtc)).TotalSeconds)
                : Math.Max(0, (control.CollectionElapsed - this.collectionOrigin).TotalSeconds));
            var completed = Interlocked.Read(ref this.status1Xx) + Interlocked.Read(ref this.status2Xx) + Interlocked.Read(ref this.status3Xx) + Interlocked.Read(ref this.status4Xx) + Interlocked.Read(ref this.status5Xx);
            var lastRequestTicks = Interlocked.Read(ref this.lastRequestUtcTicks);

            return new AspNetMetricsSnapshotModel
            {
                CapturedAtUtc = capturedAtUtc,
                ProcessStartedAtUtc = processStartedAtUtc,
                UptimeSeconds = uptimeSeconds,
                MeasurementSeconds = measurementSeconds,
                TotalRequests = total,
                AccumulationVersion = this.accumulationVersion,
                TrackedRouteCount = this.routes.Count,
                ActiveRequests = active,
                MaxObservedConcurrentRequests = Interlocked.Read(ref this.maxObservedConcurrentRequests),
                FailedRequests = failed,
                FailureRatePercent = total == 0 ? 0 : (failed / (double)total) * 100d,
                AverageLatencyMs = completed == 0 ? 0 : totalLatency / (double)completed,
                TotalLatencyMs = totalLatency,
                RequestsPerMinute = measurementSeconds <= 0 ? 0 : (total / measurementSeconds) * 60d,
                Status1xx = Interlocked.Read(ref this.status1Xx),
                Status2xx = Interlocked.Read(ref this.status2Xx),
                Status3xx = Interlocked.Read(ref this.status3Xx),
                Status4xx = Interlocked.Read(ref this.status4Xx),
                Status5xx = Interlocked.Read(ref this.status5Xx),
                LastRequestAtUtc = lastRequestTicks <= 0 ? null : new DateTimeOffset(lastRequestTicks, TimeSpan.Zero)
            };
        }
        finally
        {
            this.resetLock.ExitReadLock();
        }
    }

    /// <summary>Clears completed request totals and routes while retaining requests currently in progress.</summary>
    /// <example><code>tracker.Clear();</code></example>
    public void Clear()
    {
        this.resetLock.EnterWriteLock();
        try
        {
            var active = Interlocked.Read(ref this.activeRequests);
            Interlocked.Exchange(ref this.totalRequests, active);
            Interlocked.Exchange(ref this.maxObservedConcurrentRequests, active);
            Interlocked.Exchange(ref this.failedRequests, 0);
            Interlocked.Exchange(ref this.totalLatencyMs, 0);
            Interlocked.Exchange(ref this.status1Xx, 0);
            Interlocked.Exchange(ref this.status2Xx, 0);
            Interlocked.Exchange(ref this.status3Xx, 0);
            Interlocked.Exchange(ref this.status4Xx, 0);
            Interlocked.Exchange(ref this.status5Xx, 0);
            Interlocked.Exchange(ref this.lastRequestUtcTicks, 0);
            this.routes.Clear();
            this.metricsStartedAtUtc = DateTimeOffset.UtcNow;
            this.restoredMeasurementSeconds = 0;
            this.collectionOrigin = control?.CollectionElapsed ?? TimeSpan.Zero;
            this.accumulationVersion++;
        }
        finally
        {
            this.resetLock.ExitWriteLock();
        }
    }

    /// <summary>Releases request metrics synchronization resources.</summary>
    /// <example><code>tracker.Dispose();</code></example>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) == 0) this.resetLock.Dispose();
    }

    /// <summary>
    /// Captures the retained route aggregates for the current measurement period.
    /// </summary>
    /// <param name="processStartedAtUtc">The process started at utc used by the operation.</param>
    /// <returns>The result of the operation.</returns>
    /// <example><code>var routes = tracker.CreateRouteSnapshot(processStartedAtUtc);</code></example>
    public AspNetRouteMetricsSnapshotModel CreateRouteSnapshot(DateTimeOffset processStartedAtUtc)
    {
        this.resetLock.EnterReadLock();
        try
        {
            var capturedAtUtc = DateTimeOffset.UtcNow;

            return new AspNetRouteMetricsSnapshotModel
            {
                CapturedAtUtc = capturedAtUtc,
                ProcessStartedAtUtc = processStartedAtUtc,
                UptimeSeconds = Math.Max(0, (capturedAtUtc - processStartedAtUtc).TotalSeconds),
                TrackedRouteCount = this.routes.Count,
                Routes = this.routes.Values
                    .Select(route => route.ToModel())
                    .OrderByDescending(route => route.RequestCount)
                    .ThenBy(route => route.Route, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(route => route.Method, StringComparer.OrdinalIgnoreCase)
                    .ToList()
            };
        }
        finally
        {
            this.resetLock.ExitReadLock();
        }
    }
}

/// <summary>
/// Provides a snapshot projection over the ASP.NET request tracker.
/// </summary>
/// <example><code>var snapshots = new AspNetMetricsSnapshotService(tracker); snapshots.Clear();</code></example>
public sealed partial class AspNetMetricsSnapshotService(AspNetMetricsTracker tracker) : IAspNetMetricsSnapshotService, IMetricsStorageSource, IClearableMetricsSnapshotService
{
    private readonly DateTimeOffset processStartedAtUtc = new(Process.GetCurrentProcess().StartTime.ToUniversalTime());

    /// <summary>Starts fresh HTTP totals and route aggregates while preserving active requests.</summary>
    /// <example><code>snapshots.Clear();</code></example>
    public void Clear() => tracker.Clear();

    /// <summary>
    /// Gets snapshot.
    /// </summary>
    /// <returns>The result of the operation.</returns>
    public AspNetMetricsSnapshotModel GetSnapshot()
    {
        return tracker.CreateSnapshot(this.processStartedAtUtc);
    }

    /// <summary>
    /// Gets route snapshot.
    /// </summary>
    /// <returns>The result of the operation.</returns>
    public AspNetRouteMetricsSnapshotModel GetRouteSnapshot()
    {
        return tracker.CreateRouteSnapshot(this.processStartedAtUtc);
    }
}

/// <summary>Accumulates completed request counts and weighted latency for one method and route.</summary>
/// <param name="method">The HTTP method.</param>
/// <param name="route">The normalized route template.</param>
/// <example><code>var accumulator = new AspNetRouteMetricsAccumulator("GET", "/invoices/{id}");</code></example>
public sealed partial class AspNetRouteMetricsAccumulator(string method, string route)
{
    private long requestCount;
    private long status1Xx;
    private long status2Xx;
    private long status3Xx;
    private long status4Xx;
    private long status5Xx;
    private long failureCount;
    private long totalLatencyMs;
    private long lastRequestUtcTicks;

    /// <summary>Records a completed request into the route totals.</summary>
    /// <example><code>accumulator.Record(200, 15, DateTimeOffset.UtcNow);</code></example>
    public void Record(int statusCode, long elapsedMilliseconds, DateTimeOffset finishedAtUtc)
    {
        Interlocked.Increment(ref this.requestCount);
        Interlocked.Add(ref this.totalLatencyMs, elapsedMilliseconds);
        Interlocked.Exchange(ref this.lastRequestUtcTicks, finishedAtUtc.UtcTicks);

        if (statusCode >= 500)
        {
            Interlocked.Increment(ref this.failureCount);
        }

        switch (statusCode / 100)
        {
            case 1:
                Interlocked.Increment(ref this.status1Xx);
                break;
            case 2:
                Interlocked.Increment(ref this.status2Xx);
                break;
            case 3:
                Interlocked.Increment(ref this.status3Xx);
                break;
            case 4:
                Interlocked.Increment(ref this.status4Xx);
                break;
            default:
                Interlocked.Increment(ref this.status5Xx);
                break;
        }
    }

    /// <summary>Returns a detached route aggregate with its weighted latency mean.</summary>
    /// <example><code>var route = accumulator.ToModel();</code></example>
    public AspNetRouteMetricsModel ToModel()
    {
        var count = Interlocked.Read(ref this.requestCount);
        var failures = Interlocked.Read(ref this.failureCount);
        var totalLatency = Interlocked.Read(ref this.totalLatencyMs);
        var lastRequestTicks = Interlocked.Read(ref this.lastRequestUtcTicks);

        return new AspNetRouteMetricsModel
        {
            Method = method,
            Route = route,
            RequestCount = count,
            Status1xx = Interlocked.Read(ref this.status1Xx),
            Status2xx = Interlocked.Read(ref this.status2Xx),
            Status3xx = Interlocked.Read(ref this.status3Xx),
            Status4xx = Interlocked.Read(ref this.status4Xx),
            Status5xx = Interlocked.Read(ref this.status5Xx),
            FailureCount = failures,
            FailureRatePercent = count == 0 ? 0 : (failures / (double)count) * 100d,
            TotalLatencyMs = totalLatency,
            AverageLatencyMs = count == 0 ? 0 : totalLatency / (double)count,
            LastRequestAtUtc = lastRequestTicks <= 0 ? null : new DateTimeOffset(lastRequestTicks, TimeSpan.Zero)
        };
    }
}
