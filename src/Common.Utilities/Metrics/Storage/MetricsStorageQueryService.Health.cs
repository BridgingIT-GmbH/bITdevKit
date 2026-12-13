// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Shares the metrics admission, query limits and cache epoch for state-only health reads.</summary>
/// <example><code>var result = await queries.ReadHealthAsync(new(AllNodes: true));</code></example>
public sealed partial class MetricsStorageQueryService
{
    private long healthGeneration;
    private readonly Dictionary<string, Task<Result<MetricsHealthView>>> pendingHealth = new(StringComparer.Ordinal);

    Task<Result<MetricsHealthView>> IMetricsHealthQueryService.ReadAsync(MetricsViewSelection selection, CancellationToken cancellationToken) =>
        this.ReadHealthAsync(selection, cancellationToken);

    /// <summary>Coalesces concurrent readers for a selection. Returns dated evidence during a pause or outage.</summary>
    /// <example><code>var reports = await queries.ReadHealthAsync(new("ledger"), token);</code></example>
    public async Task<Result<MetricsHealthView>> ReadHealthAsync(MetricsViewSelection selection, CancellationToken cancellationToken = default)
    {
        if (selection is null) return Result<MetricsHealthView>.Failure("invalid-metrics-selection");
        try { selection.Validate(); }
        catch (ArgumentException) { return Result<MetricsHealthView>.Failure("invalid-metrics-selection"); }

        cancellationToken.ThrowIfCancellationRequested();
        var key = MetricsStorageIdentity.Hash("health", selection.Key);
        Task<Result<MetricsHealthView>> task;
        long epoch;
        lock (this.gate)
        {
            epoch = this.cacheEpoch;
            if (!control.IsStorageEnabled) return this.HealthFallback(key);
            if (this.catalogCache.TryGetValue(key, out var cached) && cached.Health.Generation == this.healthGeneration && this.clock.GetUtcNow() < cached.Until)
                return Result<MetricsHealthView>.Success(cached.Health);

            var pendingKey = key + epoch.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!this.pendingHealth.TryGetValue(pendingKey, out task))
            {
                if (this.pendingHealth.Count >= this.policies.QueryCacheEntries) return this.HealthFallback(key);
                task = this.ReadHealthCoreAsync(selection, key, epoch);
                this.pendingHealth[pendingKey] = task;
                _ = task.ContinueWith(_ =>
                {
                    lock (this.gate) this.pendingHealth.Remove(pendingKey);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }

        var result = await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (this.gate)
        {
            if (this.cacheEpoch != epoch || result.IsSuccess && result.Value.Generation != this.healthGeneration)
                return Result<MetricsHealthView>.Failure("metrics-generation-changed");
            return result.IsSuccess && control.IsStorageEnabled ? result : this.HealthFallback(key);
        }
    }

    private void ObserveHealthGeneration(long generation)
    {
        lock (this.gate) this.healthGeneration = Math.Max(generation, this.healthGeneration);
    }

    private Result<MetricsHealthView> HealthFallback(string key) =>
        this.catalogCache.TryGetValue(key, out var cached) && cached.Health.Generation == this.healthGeneration
            ? Result<MetricsHealthView>.Success(cached.Health with { Stale = true })
            : Result<MetricsHealthView>.Failure(control.IsStorageEnabled ? "metrics-query-unavailable" : "metrics-storage-paused");

    private async Task<Result<MetricsHealthView>> ReadHealthCoreAsync(MetricsViewSelection selection, string key, long epoch)
    {
        await Task.Yield();
        using var admission = control.TryBeginOperation(MetricsActivity.Storage);
        if (admission is null) return Result<MetricsHealthView>.Failure("metrics-storage-paused");
        using var timeout = new CancellationTokenSource(this.policies.CommandTimeout);
        try
        {
            var token = timeout.Token;
            var global = await provider.ReadStateAsync(MetricsStorageIdentity.GlobalStateId, token).ConfigureAwait(false);
            if (!global.IsSuccess) return Result<MetricsHealthView>.Failure(global);
            if (global.Value is null) return Result<MetricsHealthView>.Success(new(0, [], true, false, provider.Capabilities));
            if (global.Value.SchemaVersion != 2) return Result<MetricsHealthView>.Failure("unsupported-metrics-schema");
            var generation = global.Value.Generation;
            this.ObserveHealthGeneration(generation);
            var started = this.clock.GetUtcNow();
            var time = await provider.GetUtcNowAsync(token).ConfigureAwait(false);
            if (!time.IsSuccess) return Result<MetricsHealthView>.Failure(time);

            var until = started + this.policies.QueryCacheDuration;
            var owners = new List<MetricsHealthEntry>();
            var runs = true;
            var resources = true;
            var readRuns = true;
            string runCursor = null, resourceCursor = null;
            var limit = false;
            long bytes = 0;
            for (var page = 0; page < this.policies.QueryMaxPages && (runs || resources) && !limit; page++)
            {
                IReadOnlyList<MetricsStorageState> rows;
                if (readRuns && selection.RunId is { } runId)
                {
                    var exact = await provider.ReadStateAsync(MetricsStorageIdentity.RunStateId(runId), token).ConfigureAwait(false);
                    if (!exact.IsSuccess) return Result<MetricsHealthView>.Failure(exact);
                    if (exact.Value is { } row && (row.NodeId != selection.NodeId || row.WriterRunId != runId))
                        return Result<MetricsHealthView>.Failure("invalid-metrics-selection");
                    rows = exact.Value is null ? [] : [exact.Value];
                    runs = false;
                }
                else
                {
                    var query = new MetricsStateQuery(readRuns ? MetricsStorageStateKind.RunWriter : MetricsStorageStateKind.ResourceLease,
                        time.Value, this.policies.NodePageSize, readRuns ? selection.NodeId : null, Cursor: readRuns ? runCursor : resourceCursor);
                    var read = await provider.ReadStatesAsync(query, token).ConfigureAwait(false);
                    if (!read.IsSuccess) return Result<MetricsHealthView>.Failure(read);
                    rows = read.Value.Rows;
                    if (readRuns) (runs, runCursor) = (read.Value.HasMore, read.Value.Cursor);
                    else (resources, resourceCursor) = (read.Value.HasMore, read.Value.Cursor);
                }

                foreach (var row in rows)
                {
                    var size = MetricsStorageRecord.HeaderBytes + 2L * row.MetadataBytes;
                    if (bytes + size > this.policies.ReadPageBytes) { limit = true; break; }

                    bytes += size;
                    if (row.Generation != generation || row.MetadataExpiresAt <= time.Value) continue;
                    if (readRuns && (row.Kind != MetricsStorageStateKind.RunWriter || !selection.AllNodes && row.NodeId != selection.NodeId) ||
                        !readRuns && row.Kind != MetricsStorageStateKind.ResourceLease) continue;
                    var active = row.LeaseExpiresAt > time.Value;
                    if (active && row.LeaseExpiresAt - time.Value < (until - started).TotalMilliseconds)
                        until = started.AddMilliseconds(row.LeaseExpiresAt - time.Value);
                    MetricsHealthMetadata.TryRead(row, out var report);
                    owners.Add(new(row.NodeId, row.WriterRunId, readRuns ? null : row.ResourceId, row.Feature, row.Fence, active, report));
                }

                readRuns = runs && (!readRuns || !resources);
            }

            var end = await provider.ReadStateAsync(MetricsStorageIdentity.GlobalStateId, token).ConfigureAwait(false);
            if (!end.IsSuccess) return Result<MetricsHealthView>.Failure(end);
            if (end.Value?.Generation != generation)
            {
                this.Invalidate();
                return Result<MetricsHealthView>.Failure("metrics-generation-changed");
            }

            var view = new MetricsHealthView(generation, owners.ToArray(), !runs && !resources && !limit, false, provider.Capabilities);
            this.CacheCatalog(key, epoch, new(until, Math.Max(bytes, MetricsStorageRecord.HeaderBytes), Health: view));
            return Result<MetricsHealthView>.Success(view);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            return Result<MetricsHealthView>.Failure("metrics-query-unavailable");
        }
    }
}
