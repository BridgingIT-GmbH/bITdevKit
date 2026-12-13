// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Text.Json;

/// <summary>Bounds provider reads and cached durable views by pages, bytes, entries, series, and time.</summary>
/// <param name="provider">The configured metrics provider.</param>
/// <param name="options">The validated query limits.</param>
/// <param name="control">The local storage admission gate.</param>
/// <param name="timeProvider">The observation and cache clock.</param>
/// <example><code>var result = await queries.ReadAsync(query, token);</code></example>
public sealed partial class MetricsStorageQueryService(IMetricsStorageProvider provider, MetricsStorageOptions options, IMetricsControl control, TimeProvider timeProvider = null) : IMetricsStorageQueryService, IMetricsHealthQueryService
{
    private readonly MetricsStorageOptions policies = options.Freeze();
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly object gate = new();
    private readonly Dictionary<string, CacheEntry> cache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<Result<MetricsStorageReadResult>>> pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CatalogEntry> catalogCache = new(StringComparer.Ordinal);
    private long cacheBytes;
    private long cacheEpoch;

    /// <inheritdoc />
    public async Task<Result<MetricsStorageReadResult>> ReadAsync(MetricsStorageReadQuery query, CancellationToken cancellationToken = default)
    {
        string key;
        try
        {
            if (query?.ResourceIds is { } ids)
            {
                query = query with { ResourceIds = ids.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() };
            }

            key = this.ValidateAndKey(query);
        }
        catch (ArgumentException) { return Result<MetricsStorageReadResult>.Failure("invalid-metrics-selection"); }

        Task<Result<MetricsStorageReadResult>> task;
        string pendingKey;
        lock (this.gate)
        {
            if (this.cache.TryGetValue(key, out var cached))
            {
                cached.LastAccess = this.clock.GetTimestamp();
                if (!control.IsStorageEnabled) return Result<MetricsStorageReadResult>.Success(AsStale(cached.Value, paused: true));
                if (this.clock.GetUtcNow() < cached.Until) return Result<MetricsStorageReadResult>.Success(cached.Value);
            }

            if (!control.IsStorageEnabled) return Result<MetricsStorageReadResult>.Failure("metrics-storage-paused");
            pendingKey = MetricsStorageIdentity.Hash(key, this.cacheEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (!this.pending.TryGetValue(pendingKey, out task))
            {
                if (this.pending.Count >= this.policies.QueryCacheEntries) return Result<MetricsStorageReadResult>.Failure("metrics-query-capacity");
                task = this.ReadCoreAsync(query, this.cacheEpoch);
                this.pending[pendingKey] = task;
                _ = task.ContinueWith(_ => { lock (this.gate) { if (this.pending.GetValueOrDefault(pendingKey) == task) this.pending.Remove(pendingKey); } }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }

        try
        {
            var result = await task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (result.IsSuccess) return result;
            lock (this.gate)
                return this.cache.TryGetValue(key, out var previous) ? Result<MetricsStorageReadResult>.Success(AsStale(previous.Value, !control.IsStorageEnabled)) : result;
        }
        finally
        {
            if (task.IsCompleted) lock (this.gate) { if (this.pending.GetValueOrDefault(pendingKey) == task) this.pending.Remove(pendingKey); }
        }
    }

    /// <inheritdoc />
    public async Task<Result<MetricsRunPage>> ReadRunsAsync(MetricsStateQuery query = null, CancellationToken cancellationToken = default)
    {
        query ??= new(MetricsStorageStateKind.RunWriter, this.clock.GetUtcNow().ToUnixTimeMilliseconds(), this.policies.NodePageSize);
        if (query.Kind != MetricsStorageStateKind.RunWriter || !MetricsStorageIdentity.IsValidQuery(query, this.policies)) return Result<MetricsRunPage>.Failure("invalid-run-selection");
        var key = MetricsStorageIdentity.Hash(MetricsStorageIdentity.StateBinding(query), query.Take.ToString(System.Globalization.CultureInfo.InvariantCulture), query.Cursor);
        long epoch;
        lock (this.gate)
        {
            epoch = this.cacheEpoch;
            if (this.catalogCache.TryGetValue(key, out var cached) && (!control.IsStorageEnabled || this.clock.GetUtcNow() < cached.Until))
                return Result<MetricsRunPage>.Success(cached.Runs with { Stale = !control.IsStorageEnabled });
        }

        using var admission = control.TryBeginOperation(MetricsActivity.Storage);
        if (admission is null) return Result<MetricsRunPage>.Failure("metrics-storage-paused");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); timeout.CancelAfter(this.policies.CommandTimeout);
        Result<MetricsStorageStatePage> page;
        try { page = await provider.ReadStatesAsync(query, timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return this.UnavailableRuns(key, "metrics-query-timeout"); }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException and not StackOverflowException)
        {
            return this.UnavailableRuns(key, "metrics-query-unavailable");
        }

        if (!page.IsSuccess) return this.UnavailableRuns(key, "metrics-query-unavailable");
        var runs = new List<MetricsStoredRun>();
        foreach (var row in page.Value.Rows)
        {
            try
            {
                var descriptor = JsonSerializer.Deserialize<NodeRun>(row.MetadataJson);
                if (descriptor is not null && descriptor.RunId == row.WriterRunId && descriptor.NodeId == row.NodeId)
                    runs.Add(new(descriptor, row.LastSeenAt, row.LeaseExpiresAt, row.ReferencedExpiresAt));
            }
            catch (JsonException) { }
        }

        var value = new MetricsRunPage(runs, page.Value.Cursor, page.Value.HasMore, false);
        var bytes = page.Value.Rows.Sum(row => MetricsStorageRecord.HeaderBytes + row.MetadataBytes * 2L);
        this.CacheCatalog(key, epoch, new(this.clock.GetUtcNow() + this.policies.QueryCacheDuration, bytes, Runs: value));

        return Result<MetricsRunPage>.Success(value);
    }

    /// <inheritdoc />
    public async Task<Result<MetricsResourcePage>> ReadResourcesAsync(string source, string feature, string cursor = null, CancellationToken cancellationToken = default)
    {
        if (!ValidSource(source) || string.IsNullOrWhiteSpace(feature) || feature.Length > 64 || cursor is { Length: <= 65 or > 1089 })
            return Result<MetricsResourcePage>.Failure("invalid-resource-selection");

        var key = MetricsStorageIdentity.Hash("resources", source, feature, cursor);
        long epoch;
        lock (this.gate)
        {
            epoch = this.cacheEpoch;
            if (this.catalogCache.TryGetValue(key, out var cached) && (!control.IsStorageEnabled || this.clock.GetUtcNow() < cached.Until))
                return Result<MetricsResourcePage>.Success(cached.Resources with { Stale = !control.IsStorageEnabled });
        }

        using var admission = control.TryBeginOperation(MetricsActivity.Storage);
        if (admission is null) return Result<MetricsResourcePage>.Failure("metrics-storage-paused");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(this.policies.CommandTimeout);
        try
        {
            var global = await provider.ReadStateAsync(MetricsStorageIdentity.GlobalStateId, timeout.Token).ConfigureAwait(false);
            if (!global.IsSuccess) return this.UnavailableResources(key);
            if (global.Value is null) return Result<MetricsResourcePage>.Failure("metrics-storage-pending");
            if (global.Value.SchemaVersion != 2) return Result<MetricsResourcePage>.Failure("unsupported-metrics-schema");
            var generation = global.Value.Generation;
            this.ObserveHealthGeneration(generation);
            var started = this.clock.GetUtcNow();
            var time = await provider.GetUtcNowAsync(timeout.Token).ConfigureAwait(false);
            if (!time.IsSuccess) return this.UnavailableResources(key);

            var selection = new MetricsCheckpointQuery(generation, source, time.Value, Math.Min(this.policies.ReadPageSize, this.policies.NodePageSize),
                cursor?[65..], MetricsOwnershipKind.SharedResource);
            if (cursor is not null)
            {
                if (cursor != ResourceCursor(feature, selection.Cursor)) return Result<MetricsResourcePage>.Failure("invalid-resource-selection");
                try { MetricsStorageIdentity.DecodeCursor(selection.Cursor, MetricsStorageIdentity.CheckpointBinding(selection)); }
                catch (ArgumentException) { return Result<MetricsResourcePage>.Failure("invalid-resource-selection"); }
            }

            var page = await provider.ReadCheckpointsAsync(selection, timeout.Token).ConfigureAwait(false);
            if (!page.IsSuccess) return this.UnavailableResources(key);
            var records = new Dictionary<string, MetricsStorageRecord>(StringComparer.Ordinal);
            var remaining = this.policies.QueryCacheBytes;
            var expiresAt = time.Value + (long)this.policies.QueryCacheDuration.TotalMilliseconds;
            var next = page.Value.HasMore ? page.Value.Cursor : null;
            var complete = !page.Value.HasMore || next is not null && page.Value.Examined > 0;
            MetricsStorageRecord last = null;
            foreach (var record in page.Value.Records)
            {
                if (record.AccountedBytes > remaining)
                {
                    complete = false;
                    next = last is null ? null : MetricsStorageIdentity.EncodeCursor(MetricsStorageIdentity.CheckpointBinding(selection), last);
                    break;
                }

                remaining -= record.AccountedBytes;
                last = record;
                if (record.Feature != feature || record.OwnershipKind != MetricsOwnershipKind.SharedResource) continue;
                records.TryAdd(record.ResourceId, record);
                expiresAt = Math.Min(expiresAt, record.ExpiresAt);
            }

            // Lease catalogs and checkpoint indexes use different ordering. A truncated join cannot prove absence.
            var activity = new Dictionary<string, bool>(StringComparer.Ordinal);
            var exhausted = false;
            string after = null;
            for (var pages = 1; pages < this.policies.QueryMaxPages && activity.Count < records.Count && remaining >= MetricsStorageRecord.HeaderBytes; pages++)
            {
                if (!control.IsStorageEnabled) return this.UnavailableResources(key);
                var leases = await provider.ReadStatesAsync(new(MetricsStorageStateKind.ResourceLease, time.Value, this.policies.NodePageSize,
                    Feature: feature, Cursor: after), timeout.Token).ConfigureAwait(false);
                if (!leases.IsSuccess) return this.UnavailableResources(key);
                remaining -= leases.Value.Rows.Sum(row => MetricsStorageRecord.HeaderBytes + row.MetadataBytes * 2L);
                if (remaining < 0) break;
                foreach (var lease in leases.Value.Rows)
                {
                    if (!records.ContainsKey(lease.ResourceId)) continue;
                    var active = MetricsStorageProtocol.IsActive(lease, lease.ResourceId, feature, generation, time.Value);
                    activity[lease.ResourceId] = active;
                    if (active) expiresAt = Math.Min(expiresAt, lease.LeaseExpiresAt);
                }

                exhausted = !leases.Value.HasMore;
                after = leases.Value.Cursor;
                if (exhausted || after is null || leases.Value.Examined == 0) break;
            }

            var confirmed = await provider.ReadStateAsync(MetricsStorageIdentity.GlobalStateId, timeout.Token).ConfigureAwait(false);
            if (!confirmed.IsSuccess) return this.UnavailableResources(key);
            if (confirmed.Value?.Generation != generation) return Result<MetricsResourcePage>.Failure("metrics-generation-changed");

            var resources = records.Values.Select(record => new MetricsStoredResource(record,
                activity.TryGetValue(record.ResourceId, out var active) ? active : exhausted ? false : null)).ToArray();
            var value = new MetricsResourcePage(resources, ResourceCursor(feature, next), next is not null,
                complete && (exhausted || activity.Count == records.Count), false, generation, provider.Capabilities);
            this.CacheCatalog(key, epoch, new(started.AddMilliseconds(expiresAt - time.Value), records.Values.Sum(record => record.AccountedBytes), Resources: value));
            return Result<MetricsResourcePage>.Success(value);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return this.UnavailableResources(key); }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException and not StackOverflowException)
        {
            return this.UnavailableResources(key);
        }
    }

    /// <inheritdoc />
    public void Invalidate()
    {
        lock (this.gate) { this.cacheEpoch++; this.cache.Clear(); this.catalogCache.Clear(); this.cacheBytes = 0; }
    }

    private Result<MetricsRunPage> UnavailableRuns(string key, string reason)
    {
        lock (this.gate)
            return this.catalogCache.TryGetValue(key, out var previous)
                ? Result<MetricsRunPage>.Success(previous.Runs with { Stale = true })
                : Result<MetricsRunPage>.Failure(reason);
    }

    private Result<MetricsResourcePage> UnavailableResources(string key)
    {
        lock (this.gate)
            return this.catalogCache.TryGetValue(key, out var previous)
                ? Result<MetricsResourcePage>.Success(previous.Resources with { Stale = true })
                : Result<MetricsResourcePage>.Failure(control.IsStorageEnabled ? "metrics-query-unavailable" : "metrics-storage-paused");
    }

    private static string ResourceCursor(string feature, string cursor) =>
        cursor is null ? null : MetricsStorageIdentity.Hash(feature, cursor) + "." + cursor;

    private static MetricsStorageReadResult AsStale(MetricsStorageReadResult previous, bool paused) => previous with
    {
        Stale = true,
        Status = paused ? "paused" : "stale",
        Coverage = previous.Coverage?.WithStatus(false, true, paused: paused)
    };

    private async Task<Result<MetricsStorageReadResult>> ReadCoreAsync(MetricsStorageReadQuery query, long epoch)
    {
        // Let the pending task be installed before an in-memory provider can finish synchronously.
        await Task.Yield();
        using var admission = control.TryBeginOperation(MetricsActivity.Storage);
        if (admission is null) return Result<MetricsStorageReadResult>.Failure("metrics-storage-paused");
        using var timeout = new CancellationTokenSource(this.policies.CommandTimeout);
        try
        {
            var global = await provider.ReadStateAsync(MetricsStorageIdentity.GlobalStateId, timeout.Token).ConfigureAwait(false);
            if (!global.IsSuccess) return Result<MetricsStorageReadResult>.Failure(global);
            if (global.Value is null) return Result<MetricsStorageReadResult>.Failure("metrics-storage-pending");
            if (global.Value.SchemaVersion != 2) return Result<MetricsStorageReadResult>.Failure("unsupported-metrics-schema");
            if (query.ResourceIds is null && query.Selection.RunId is { } run)
            {
                var descriptor = await provider.ReadStateAsync(MetricsStorageIdentity.RunStateId(run), timeout.Token).ConfigureAwait(false);
                if (!descriptor.IsSuccess) return Result<MetricsStorageReadResult>.Failure(descriptor);
                if (descriptor.Value?.NodeId != query.Selection.NodeId) return Result<MetricsStorageReadResult>.Failure("run-not-in-selected-node");
            }

            var now = this.clock.GetUtcNow(); var generation = global.Value.Generation;
            this.ObserveHealthGeneration(generation);
            var cutoff = now.ToUnixTimeMilliseconds();
            if (query.ResourceIds is { Count: > 0 })
            {
                var serverTime = await provider.GetUtcNowAsync(timeout.Token).ConfigureAwait(false);
                if (!serverTime.IsSuccess) return Result<MetricsStorageReadResult>.Failure(serverTime);
                cutoff = serverTime.Value;
            }

            var checkpoints = new List<MetricsStorageRecord>(); var history = new List<MetricsStorageRecord>();
            var continuations = new Dictionary<string, string>(StringComparer.Ordinal);
            var pages = 0; long bytes = 0; long examined = 0; var complete = true; var historyComplete = true;
            foreach (var source in query.Sources.Distinct(StringComparer.Ordinal))
            {
                foreach (var (ownership, resourceId) in SelectOwners(query.ResourceIds))
                {
                    var continuationKey = source + ":" + ownership + (resourceId is null ? string.Empty : ":" + resourceId);
                    if (query.CheckpointsAfter is not null && !query.CheckpointsAfter.ContainsKey(continuationKey)) continue;
                    if (pages >= this.policies.QueryMaxPages || bytes >= this.policies.QueryCacheBytes)
                    {
                        complete = false; continuations[continuationKey] = query.CheckpointsAfter?.GetValueOrDefault(continuationKey) ?? string.Empty; continue;
                    }

                    var cursor = query.CheckpointsAfter?.GetValueOrDefault(continuationKey);
                    if (cursor == string.Empty) cursor = null;
                    while (pages < this.policies.QueryMaxPages && bytes < this.policies.QueryCacheBytes)
                    {
                        if (!control.IsStorageEnabled) return Result<MetricsStorageReadResult>.Failure("metrics-storage-paused");
                        var selection = new MetricsCheckpointQuery(generation, source, cutoff, this.policies.ReadPageSize, cursor, ownership,
                            ownership == MetricsOwnershipKind.NodeRun && !query.Selection.AllNodes ? query.Selection.NodeId : null,
                            ownership == MetricsOwnershipKind.NodeRun ? query.Selection.RunId : null, resourceId)
                        {
                            RemainingBytes = this.policies.QueryCacheBytes - bytes
                        };
                        var page = await provider.ReadCheckpointsAsync(selection, timeout.Token).ConfigureAwait(false); pages++;
                        if (!page.IsSuccess) return Result<MetricsStorageReadResult>.Failure(page);
                        examined += page.Value.Examined;
                        if (bytes + page.Value.Records.Sum(record => record.AccountedBytes) > this.policies.QueryCacheBytes)
                        {
                            complete = false; continuations[continuationKey] = cursor ?? string.Empty; break;
                        }

                        checkpoints.AddRange(page.Value.Records); bytes += page.Value.Records.Sum(record => record.AccountedBytes);

                        if (page.Value.BudgetLimited)
                        {
                            complete = false;
                            continuations[continuationKey] = page.Value.Cursor ?? cursor ?? string.Empty;
                            cursor = null;
                            break;
                        }

                        cursor = page.Value.Cursor;
                        if (!page.Value.HasMore) { cursor = null; break; }

                        if (cursor is null || page.Value.Examined == 0) { complete = false; break; }
                    }

                    if (cursor is not null) { complete = false; continuations[continuationKey] = cursor; }
                }
            }

            var historySources = (query.HistorySources ?? []).ToHashSet(StringComparer.Ordinal);
            var streams = checkpoints.Where(record => historySources.Contains(record.SourceKey) && record.MetricName is not "runtime_snapshot" and not "usage_source").DistinctBy(record => record.StreamKey)
                .OrderByDescending(record => record.ObservedAt).ThenBy(record => record.StreamKey, StringComparer.Ordinal).ToArray();
            WindowRead interval = null;
            if (query.Window is { } window)
            {
                if (window.Selector is { } selector)
                {
                    var keys = selector.ResolveHistoryStreams(checkpoints);
                    streams = streams.Where(s => keys.Contains(s.StreamKey)).ToArray();
                }

                if (window.Streams != null) streams = streams.Where(s => window.Streams.Contains(s.StreamKey)).ToArray();
                interval = await this.ReadWindowAsync(window, streams, generation, cutoff, pages, bytes, examined, history, timeout.Token).ConfigureAwait(false);
                (pages, bytes, examined) = (interval.Pages, interval.Bytes, interval.Examined);
                historyComplete = interval.Coverage.Coverage != "partial";
            }
            else
            {
                if (streams.Length > this.policies.QueryMaxSeries) historyComplete = false;
                foreach (var stream in streams.Take(this.policies.QueryMaxSeries))
                {
                    var remaining = this.policies.HistoryPoints; string cursor = null;
                    while (remaining > 0 && pages < this.policies.QueryMaxPages && bytes < this.policies.QueryCacheBytes)
                    {
                        if (!control.IsStorageEnabled) return Result<MetricsStorageReadResult>.Failure("metrics-storage-paused");
                        var page = await provider.ReadHistoryAsync(new(generation, stream.StreamKey, cutoff, Math.Min(remaining, this.policies.ReadPageSize), cursor, query.From, query.To)
                        {
                            RemainingBytes = this.policies.QueryCacheBytes - bytes
                        }, timeout.Token).ConfigureAwait(false); pages++;
                        if (!page.IsSuccess) return Result<MetricsStorageReadResult>.Failure(page);
                        examined += page.Value.Examined;
                        if (bytes + page.Value.Records.Sum(record => record.AccountedBytes) > this.policies.QueryCacheBytes) { historyComplete = false; break; }

                        history.AddRange(page.Value.Records); bytes += page.Value.Records.Sum(record => record.AccountedBytes);

                        remaining -= page.Value.Records.Count; cursor = page.Value.Cursor;
                        if (page.Value.BudgetLimited) { historyComplete = false; break; }

                        if (!page.Value.HasMore) { remaining = 0; break; }

                        if (cursor is null || page.Value.Examined == 0) { historyComplete = false; break; }
                    }

                    if (remaining > 0) historyComplete = false;
                }
            }

            var confirmed = await provider.ReadStateAsync(MetricsStorageIdentity.GlobalStateId, timeout.Token).ConfigureAwait(false);
            if (!confirmed.IsSuccess || confirmed.Value?.Generation != generation) return Result<MetricsStorageReadResult>.Failure("metrics-generation-changed");
            var result = new MetricsStorageReadResult(generation, now, checkpoints, history, complete, historyComplete, false, complete && historyComplete ? "ready" : "partial", continuations) {
                Window = query.Window == null ? null : query.Window with { Selector = null }, Summaries = interval?.Summaries ?? [],
                Coverage = interval?.Coverage.WithStatus(!complete, false, "budget"),
                Capabilities = provider.Capabilities, Examined = examined, Pages = pages, Bytes = bytes, MissingSources = query.Sources.Where(source => !checkpoints.Any(record => record.SourceKey == source)).ToArray() };

            var lifetime = this.policies.QueryCacheDuration.TotalMilliseconds;
            if (query.ResourceIds is not null || interval != null)
            {
                foreach (var record in checkpoints.Concat(history).Concat(result.Summaries.Select(s => s.Record))) lifetime = Math.Min(lifetime, record.ExpiresAt - cutoff);
            }

            lock (this.gate)
            {
                if (epoch == this.cacheEpoch)
                {
                    var key = this.ValidateAndKey(query);
                    if (this.cache.Remove(key, out var previous)) this.cacheBytes -= previous.Bytes;
                    this.MakeSpace(bytes);
                    if (bytes <= this.policies.QueryCacheBytes) { this.cache[key] = new(result, bytes, this.clock.GetTimestamp(), now.AddMilliseconds(lifetime)); this.cacheBytes += bytes; }
                }
            }

            return Result<MetricsStorageReadResult>.Success(result);
        }
        catch (OperationCanceledException) { return Result<MetricsStorageReadResult>.Failure("metrics-query-timeout"); }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException) { return Result<MetricsStorageReadResult>.Failure("metrics-query-unavailable"); }
    }

    private string ValidateAndKey(MetricsStorageReadQuery query)
    {
        if (query is null || query.Sources is null || query.Sources.Count is < 1 or > 32 || query.HistorySources?.Count > 32 || query.CheckpointsAfter?.Count > 64
            || query.Sources.Any(source => !ValidSource(source))
            || query.ResourceIds?.Count > this.policies.QueryMaxSeries || query.ResourceIds?.Any(id => !MetricsStorageIdentity.IsKey(id)) == true
            || (query.HistorySources ?? []).Any(source => !query.Sources.Contains(source)) || query.From > query.To || query.CheckpointsAfter?.Sum(pair => pair.Key.Length + (pair.Value?.Length ?? 0)) > 65536)
            throw new ArgumentException("Invalid bounded metrics query.");
        query.Window?.Validate(this.policies.QueryMaxSeries);
        if (query.Window != null && (query.From != null || query.To != null || query.HistorySources is not { Count: > 0 }))
            throw new ArgumentException("Ambiguous metrics interval.");

        query.Selection?.Validate();
        if (query.Selection is null) throw new ArgumentException("A pinned metrics selection is required.");
        if (query.From is { } from) _ = DateTimeOffset.FromUnixTimeMilliseconds(from);
        if (query.To is { } to) _ = DateTimeOffset.FromUnixTimeMilliseconds(to);
        return MetricsStorageIdentity.Hash(provider.GetType().FullName, query.Selection.Key,
            query.Window == null ? null : FormattableString.Invariant($"v1:{query.Window.From}:{query.Window.To}:{query.Window.ResolutionSeconds}"),
            query.Window?.Selector?.Key,
            query.Window?.Streams == null ? null : string.Join(',', query.Window.Streams.Order(StringComparer.Ordinal)), string.Join(',', query.Sources.Order(StringComparer.Ordinal)),
            string.Join(',', (query.HistorySources ?? []).Order(StringComparer.Ordinal)), query.From?.ToString(System.Globalization.CultureInfo.InvariantCulture), query.To?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            query.CheckpointsAfter is null ? null : string.Join(',', query.CheckpointsAfter.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value)),
            query.ResourceIds is null ? null : string.Join(',', query.ResourceIds));
    }

    private static bool ValidSource(string source) => source is { Length: > 0 and <= 128 }
        && source.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '_');

    private static IEnumerable<(MetricsOwnershipKind Ownership, string ResourceId)> SelectOwners(IReadOnlyList<string> resourceIds)
    {
        if (resourceIds is null)
        {
            yield return (MetricsOwnershipKind.NodeRun, null);
            yield return (MetricsOwnershipKind.SharedResource, null);
            yield break;
        }

        foreach (var resourceId in resourceIds) yield return (MetricsOwnershipKind.SharedResource, resourceId);
    }

    private void CacheCatalog(string key, long epoch, CatalogEntry entry)
    {
        lock (this.gate)
        {
            if (epoch != this.cacheEpoch || entry.Bytes > this.policies.QueryCacheBytes ||
                entry.Health is not null && entry.Health.Generation != this.healthGeneration) return;
            if (this.catalogCache.Remove(key, out var previous)) this.cacheBytes -= previous.Bytes;
            this.MakeSpace(entry.Bytes);
            this.catalogCache[key] = entry;
            this.cacheBytes += entry.Bytes;
        }
    }

    private void MakeSpace(long bytes)
    {
        while (this.catalogCache.Count + this.cache.Count >= this.policies.QueryCacheEntries || this.cacheBytes + bytes > this.policies.QueryCacheBytes)
        {
            if (this.catalogCache.Count > 0)
            {
                var oldest = this.catalogCache.MinBy(pair => pair.Value.Until);
                this.catalogCache.Remove(oldest.Key);
                this.cacheBytes -= oldest.Value.Bytes;
            }
            else
            {
                var oldest = this.cache.MinBy(pair => pair.Value.LastAccess);
                this.cache.Remove(oldest.Key);
                this.cacheBytes -= oldest.Value.Bytes;
            }
        }
    }

    private sealed class CacheEntry(MetricsStorageReadResult value, long bytes, long lastAccess, DateTimeOffset until)
    {
        public MetricsStorageReadResult Value { get; } = value;

        /// <summary>Limits reuse to the query cache lifetime and the earliest expiry in an exact resource selection.</summary>
        /// <example><code>var fresh = clock.GetUtcNow() &lt; cached.Until;</code></example>
        public DateTimeOffset Until { get; } = until;

        public long Bytes { get; } = bytes;

        public long LastAccess { get; set; } = lastAccess;
    }

    private sealed record CatalogEntry(DateTimeOffset Until, long Bytes, MetricsRunPage Runs = null, MetricsResourcePage Resources = null, MetricsHealthView Health = null);
}
