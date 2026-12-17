// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Globalization;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>Publishes independent run contributions without hydrating older runs into live accumulators.</summary>
/// <param name="provider">The selected bounded provider.</param>
/// <param name="options">The configured capture, lease, and persistence limits.</param>
/// <param name="registry">The existing local aggregation owners.</param>
/// <param name="queue">The bounded immutable observation queue.</param>
/// <param name="services">The root source factory scope.</param>
/// <param name="logger">The structured operational logger.</param>
/// <param name="diagnostics">The cached persistence health.</param>
/// <param name="timeProvider">The local scheduling and observation clock.</param>
/// <param name="control">The shared local admission control.</param>
/// <param name="identities">The feature-neutral process identity.</param>
/// <example><code>await coordinator.CaptureAsync(token); await coordinator.FlushAsync(token);</code></example>
public sealed class MetricsStorageCoordinator(IMetricsStorageProvider provider, MetricsStorageOptions options,
    MetricsStorageSourceRegistry registry, MetricsStorageQueue queue, IServiceProvider services,
    ILogger<MetricsStorageCoordinator> logger, MetricsStorageDiagnostics diagnostics, TimeProvider timeProvider = null,
    IMetricsControl control = null, INodeIdentityProvider identities = null)
{
    private readonly MetricsStorageOptions policies = options.Freeze();
    private readonly SemaphoreSlim commands = new(1, 1);
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly IMetricsControl control = control ?? services.GetService<IMetricsControl>() ?? new MetricsControl(new(), options, timeProvider);
    private readonly NodeRun node = (identities ?? services.GetService<INodeIdentityProvider>() ?? new NodeIdentityProvider()).GetCurrent();
    private readonly Guid writerToken = Guid.NewGuid();
    private readonly HashSet<string> factories = new(StringComparer.Ordinal);
    private readonly HashSet<string> unavailableSources = new(StringComparer.Ordinal);
    private readonly Dictionary<IMetricsStorageSource, long> sourceGenerations = [];
    private readonly MetricsHealthRegistry health = services.GetService<MetricsHealthRegistry>();
    private readonly Dictionary<Operation, string> unresolved = [];
    private MetricsStorageState state;
    private MetricsStorageClearRequest uncertainClear;
    private long sequence;
    private readonly MetricsHistoryAccumulator summaries = services.GetService<MetricsHistoryAccumulator>() ?? new();
    private long projectionLosses;
    private DateTimeOffset? lastFlush;
    private DateTimeOffset nextRenew;
    private DateTimeOffset leaseExpires;
    private DateTimeOffset nextRetry;
    private int retryExponent;
    private long failureCount;
    private DateTimeOffset? lastFailureAt;
    private string lastFailureReason;
    private long settledLosses;
    private long observedLosses;
    private DateTimeOffset? lastLossAt;
    private long evictedAtReset;
    private bool sweepRetired;
    private long resetRequested;
    private long resetGeneration;
    private WriterSnapshot snapshot = new(new(provider.GetType().Name, "pending", 0, 0, 0, 0, null, null), null);

    /// <summary>Gets the immutable producing node descriptor without I/O.</summary>
    /// <example><code>var current = coordinator.Node;</code></example>
    public NodeRun Node => this.node;

    /// <summary>Gets cached health without reading the provider.</summary>
    /// <example><code>var status = coordinator.GetStatus();</code></example>
    public MetricsStorageStatus GetStatus()
    {
        var current = Volatile.Read(ref this.snapshot);
        var now = this.clock.GetUtcNow();
        var status = current.Status;
        if (!this.control.IsStorageEnabled) status = status with { Restoration = "disabled" };
        if (current.UnavailableAfter is { } deadline && now >= deadline) status = status with { ProviderUnavailable = true };

        return status with { Health = MetricsHealthPolicy.EvaluateWriter(status, now, this.policies.FlushInterval) };
    }

    /// <summary>Opens or renews this run for background resource coordination.</summary>
    /// <example><code>var session = await coordinator.GetSessionAsync(token);</code></example>
    public async Task<Result<MetricsStorageState>> GetSessionAsync(CancellationToken cancellationToken = default)
    {
        using var admission = this.control.TryBeginOperation(MetricsActivity.Storage);
        if (admission is null) return Result<MetricsStorageState>.Failure("metrics-storage-paused");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); timeout.CancelAfter(this.policies.CommandTimeout);
        await this.commands.WaitAsync(timeout.Token).ConfigureAwait(false);
        try
        {
            this.ApplyRequestedReset();
            this.ResolveSources();
            return await this.InitializeAsync(timeout.Token, cancellationToken).ConfigureAwait(false) ? Result<MetricsStorageState>.Success(this.state) : Result<MetricsStorageState>.Failure("metrics-storage-unavailable");
        }
        finally { this.UpdateStatus(); this.commands.Release(); }
    }

    /// <summary>Captures completed local observations and renews only this run's admission.</summary>
    /// <param name="cancellationToken">The host cancellation.</param>
    /// <param name="force">Whether a bounded shutdown capture bypasses retry delay.</param>
    /// <example><code>await coordinator.CaptureAsync(token);</code></example>
    public async Task CaptureAsync(CancellationToken cancellationToken = default, bool force = false)
    {
        using var admission = this.control.TryBeginOperation(MetricsActivity.Storage);
        if (admission is null) return;
        await this.commands.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!this.control.IsStorageEnabled) return;
            this.ApplyRequestedReset();
            this.ResolveSources();
            if (force || this.clock.GetUtcNow() >= this.nextRetry)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); timeout.CancelAfter(this.policies.CommandTimeout);
                await this.InitializeAsync(timeout.Token, cancellationToken).ConfigureAwait(false);
            }

            using var collection = this.control.TryBeginOperation(MetricsActivity.Collection);
            if (collection is null || this.uncertainClear is not null) return;
            var complete = true;
            foreach (var source in registry.Snapshot())
            {
                if (!this.control.IsCollectionEnabled) return;
                this.AdmitSource(source);
                try { this.CaptureSource(source, this.state is null); }
                catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException && !cancellationToken.IsCancellationRequested)
                {
                    complete = false;
                    this.Failed(Operation.Capture, "capture-failed", exception);
                }
            }

            if (complete) this.Recovered(Operation.Capture);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { this.Failed(Operation.Capture, "capture-timeout"); }
        catch (Exception exception) when (exception is not OperationCanceledException) { this.Failed(Operation.Capture, "capture-failed", exception); }
        finally { this.UpdateStatus(); this.commands.Release(); }
    }

    /// <summary>Settles retry-stable bounded batches without waiting in business recording paths.</summary>
    /// <param name="cancellationToken">The host cancellation.</param>
    /// <param name="force">Whether the bounded shutdown drain bypasses retry delay.</param>
    /// <example><code>await coordinator.FlushAsync(token);</code></example>
    public async Task FlushAsync(CancellationToken cancellationToken = default, bool force = false)
    {
        if (!this.control.IsStorageEnabled || !force && this.clock.GetUtcNow() < this.nextRetry) return;
        var initialLosses = queue.GetStatus().Dropped;
        var written = 0L;
        while (!cancellationToken.IsCancellationRequested)
        {
            using var admission = this.control.TryBeginOperation(MetricsActivity.Storage);
            if (admission is null) return;
            await this.commands.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!this.control.IsStorageEnabled || this.uncertainClear is not null) return;
                this.ApplyRequestedReset();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); timeout.CancelAfter(this.policies.CommandTimeout);
                if (!await this.InitializeAsync(timeout.Token, cancellationToken).ConfigureAwait(false)) return;
                if (queue.RawDrained) this.CloseSummaries(timeout.Token);
                var records = queue.SelectBatch();
                if (records.Count == 0)
                {
                    var remaining = queue.GetStatus();
                    if (remaining.Count == 0 && remaining.Dropped == initialLosses) this.settledLosses = remaining.Dropped;
                    break;
                }

                this.UpdateStatus();
                var result = await provider.WriteBatchAsync(new(this.node.RunId, this.state.Generation, records, this.writerToken), timeout.Token).ConfigureAwait(false);
                if (!result.IsSuccess)
                {
                    this.Failed(Operation.Flush, "flush-failed");
                    this.UpdateStatus();
                    this.nextRenew = DateTimeOffset.MinValue;
                    await this.InitializeAsync(timeout.Token, cancellationToken, true).ConfigureAwait(false);
                    return;
                }

                queue.ReportExpired(result.Value.Expired); queue.ReportRejected(result.Value.Rejected); queue.CompleteBatch();
                written += result.Value.Accepted;
                this.lastFlush = this.clock.GetUtcNow();
                this.ProjectCommitted(records, result.Value, timeout.Token);
                this.Recovered(Operation.Flush);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { this.Failed(Operation.Flush, "flush-timeout"); return; }
            catch (Exception exception) when (exception is not OperationCanceledException) { this.Failed(Operation.Flush, "flush-failed", exception); return; }
            finally { this.UpdateStatus(); this.commands.Release(); }

            await Task.Yield();
        }

        if (written > 0)
        {
            try { logger.LogDebug("[{LogKey}] stored metrics observations (count={Count})", "MetricsStorage", written); }
            catch (Exception) { /* A logging failure must not stop the writer after a successful flush. */ }
        }
    }

    /// <summary>Clears the entire application provider, independent of dashboard selection.</summary>
    /// <example><code>var result = await coordinator.ClearAsync(Guid.NewGuid(), token);</code></example>
    public async Task<Result> ClearAsync(Guid clearId, CancellationToken cancellationToken = default)
    {
        if (clearId == Guid.Empty) return Result.Failure("invalid-clear-id");
        using var admission = this.control.TryBeginOperation(MetricsActivity.Storage);
        if (admission is null) return Result.Failure("metrics-storage-paused");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); timeout.CancelAfter(this.policies.CommandTimeout);
        await this.commands.WaitAsync(timeout.Token).ConfigureAwait(false);
        try
        {
            this.ApplyRequestedReset();
            this.ResolveSources();
            if (!await this.InitializeAsync(timeout.Token, cancellationToken, true).ConfigureAwait(false)) return Result.Failure("metrics-storage-unavailable");
            this.uncertainClear ??= new(this.node.RunId, this.state.Generation, clearId, this.clock.GetUtcNow().ToUnixTimeMilliseconds(), this.writerToken);
            var result = await provider.ClearAsync(this.uncertainClear, timeout.Token).ConfigureAwait(false);
            if (!result.IsSuccess) { this.Failed(Operation.Clear, "clear-uncertain"); return Result.Failure("metrics-storage-unavailable"); }

            this.ApplyState(result.Value); this.uncertainClear = null;
            return Result.Success();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { this.Failed(Operation.Clear, "clear-uncertain"); return Result.Failure("metrics-storage-unavailable"); }
        catch (Exception exception) when (exception is not OperationCanceledException) { this.Failed(Operation.Clear, "clear-uncertain", exception); return Result.Failure("metrics-storage-unavailable"); }
        finally { this.UpdateStatus(); this.commands.Release(); }
    }

    /// <summary>Sweeps expired data and metadata with indexed bounded maintenance commands.</summary>
    /// <example><code>var more = await coordinator.SweepAsync(token);</code></example>
    public async Task<bool> SweepAsync(CancellationToken cancellationToken = default)
    {
        var began = this.clock.GetTimestamp(); var more = false;
        for (var index = 0; index < this.policies.SweepMaxBatches && this.clock.GetElapsedTime(began) < this.policies.SweepWorkBudget; index++)
        {
            using var admission = this.control.TryBeginOperation(MetricsActivity.Storage);
            if (admission is null) return false;
            await this.commands.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!this.control.IsStorageEnabled || this.uncertainClear is not null) return false;
                this.ApplyRequestedReset();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); timeout.CancelAfter(this.policies.CommandTimeout);
                if (!await this.InitializeAsync(timeout.Token, cancellationToken).ConfigureAwait(false)) return false;
                var retired = this.sweepRetired; this.sweepRetired = !this.sweepRetired;
                var result = await provider.SweepAsync(new(this.state.Generation, this.clock.GetUtcNow().ToUnixTimeMilliseconds(), this.policies.SweepBatchSize, retired), timeout.Token).ConfigureAwait(false);
                if (!result.IsSuccess) { this.Failed(Operation.Sweep, "sweep-failed"); return false; }

                this.Recovered(Operation.Sweep);
                more |= result.Value.HasMore;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { this.Failed(Operation.Sweep, "sweep-timeout"); return false; }
            catch (Exception exception) when (exception is not OperationCanceledException) { this.Failed(Operation.Sweep, "sweep-failed", exception); return false; }
            finally { this.UpdateStatus(); this.commands.Release(); }
        }

        return more;
    }

    /// <summary>Resets local observations after a remote clear without touching the provider or pause state.</summary>
    /// <example><code>coordinator.ResetLocal();</code></example>
    public void ResetLocal() => this.RequestReset(-1);

    /// <summary>Schedules a local reset for a committed clear that this writer has not reconciled.</summary>
    /// <param name="generation">The positive generation from the remote clear notification.</param>
    /// <example><code>coordinator.ResetLocal(notification.Generation);</code></example>
    public void ResetLocal(long generation)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(generation);
        this.RequestReset(generation);
    }

    private void RequestReset(long generation)
    {
        long requested;
        do
        {
            requested = Volatile.Read(ref this.resetRequested);
            if (requested != 0 && requested >= generation) return;
            if (generation > 0 && generation <= Volatile.Read(ref this.snapshot).Status.Generation) return;
        }
        while (Interlocked.CompareExchange(ref this.resetRequested, generation, requested) != requested);

        this.control.AdvanceCollectionVersion();
    }

    private void ApplyRequestedReset()
    {
        var requested = Interlocked.Exchange(ref this.resetRequested, 0);
        if (requested == 0 || requested > 0 && requested <= (this.state?.Generation ?? this.resetGeneration)) return;
        if (requested > 0)
        {
            this.state = null;
            this.leaseExpires = default;
        }

        this.ResetSources(requested > 0 ? requested : this.state?.Generation ?? this.resetGeneration, advanceVersion: false);
        this.nextRenew = DateTimeOffset.MinValue;
        this.UpdateStatus();
    }

    private void ResetSources(long generation, bool advanceVersion = true)
    {
        foreach (var source in registry.Snapshot()) { source.Reset(); this.sourceGenerations[source] = generation; }

        this.resetGeneration = generation;
        if (advanceVersion) this.control.AdvanceCollectionVersion();
        queue.Clear();
        this.summaries.Reset();
        this.projectionLosses = 0;
        this.health?.Reset();
        this.unresolved.Clear();
        this.retryExponent = 0;
        this.nextRetry = default;
        this.failureCount = 0;
        this.lastFailureAt = null;
        this.lastFailureReason = null;
        this.lastFlush = null;
        this.lastLossAt = null;
        this.settledLosses = 0;
        this.observedLosses = 0;
        this.evictedAtReset = (provider as InMemoryMetricsStorageProvider)?.EvictedRecords ?? 0;
    }

    /// <summary>Reports accepted observations left after the bounded shutdown drain.</summary>
    /// <example><code>coordinator.ReportShutdownLoss();</code></example>
    public void ReportShutdownLoss()
    {
        var remaining = queue.GetStatus();
        if (remaining.Count > 0) logger.LogWarning("[{LogKey}] metrics storage shutdown left unflushed observations (records={Records}, bytes={Bytes})", "MetricsStorage", remaining.Count, remaining.Bytes);
    }

    private async Task<bool> InitializeAsync(CancellationToken token, CancellationToken cancellationToken, bool force = false)
    {
        if (!this.control.IsStorageEnabled) return false;
        if (!force && this.state is not null && this.uncertainClear is null && this.clock.GetUtcNow() < this.nextRenew) return true;
        Result<MetricsStorageState> opened;
        try
        {
            opened = await provider.OpenAsync(new(this.node.RunId, this.node, this.writerToken)
            {
                HealthReport = this.health?.RunReport(this.GetStatus())
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { this.Failed(Operation.Open, "open-timeout"); return false; }
        catch (Exception exception) when (exception is not OperationCanceledException) { this.Failed(Operation.Open, "open-failed", exception); return false; }

        if (!opened.IsSuccess) { this.Failed(Operation.Open, "open-failed"); return false; }

        this.ApplyState(opened.Value);
        this.Recovered(Operation.Open);
        this.nextRenew = this.clock.GetUtcNow().Add(this.policies.WriterRenewInterval);
        if (this.uncertainClear is not null)
        {
            Result<MetricsStorageState> confirmed;
            try
            {
                confirmed = await provider.ClearAsync(this.uncertainClear, token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                this.Failed(Operation.Clear, "clear-uncertain", exception);
                return false;
            }

            if (!confirmed.IsSuccess)
            {
                if (this.state.Generation <= this.uncertainClear.Generation) { this.Failed(Operation.Clear, "clear-uncertain"); return false; }

                // A different confirmed clear won the race. Old captures are already fenced and reset.
                this.uncertainClear = null;
            }
            else { this.ApplyState(confirmed.Value); this.uncertainClear = null; }

            this.Recovered(Operation.Clear);
        }

        queue.BindBootstrap(this.state.Generation, registry.Snapshot().Select(source => source.SourceKey).ToHashSet(StringComparer.Ordinal));
        return true;
    }

    private void ApplyState(MetricsStorageState next)
    {
        var reset = this.state is null ? next.Generation > 1 : next.Generation != this.state.Generation;
        if (reset && next.Generation != this.resetGeneration) this.ResetSources(next.Generation);
        this.state = next;
        // The provider and process clocks may differ. Only compare the lease duration on the local clock.
        this.leaseExpires = this.clock.GetUtcNow().AddMilliseconds(Math.Max(0, next.LeaseExpiresAt - next.LastSeenAt));
    }

    private void AdmitSource(IMetricsStorageSource source)
    {
        var generation = this.state?.Generation ?? this.resetGeneration;
        if (this.sourceGenerations.TryGetValue(source, out var previous) && previous == generation) return;
        if (generation > 1) source.Reset();
        this.sourceGenerations[source] = generation;
    }

    private void CaptureSource(IMetricsStorageSource source, bool bootstrap)
    {
        var observations = source.Capture(this.clock.GetUtcNow());
        if (bootstrap) observations = observations.Where(item => item.Kind == MetricsStorageRecordKind.History && item.Owner?.Kind is not MetricsOwnershipKind.SharedResource).ToArray();
        foreach (var observation in observations)
        {
            if (observation.CapturedGeneration is { } capturedGeneration && capturedGeneration != this.state?.Generation) { queue.ReportRejected(); continue; }

            var owner = observation.Owner ?? MetricsOwner.ForRun(this.node);
            var stream = MetricsStorageIdentity.OwnedStream(observation.StreamKey, owner);
            var generation = bootstrap ? 0 : this.state.Generation;
            var sequence = checked(++this.sequence);
            var id = observation.Kind == MetricsStorageRecordKind.Checkpoint ? MetricsStorageIdentity.CheckpointId(generation, stream)
                : MetricsStorageIdentity.Hash(generation.ToString(CultureInfo.InvariantCulture), this.node.RunId.ToString("N"), sequence.ToString(CultureInfo.InvariantCulture), stream);
            var record = new MetricsStorageRecord
            {
                Id = id, Generation = generation, WriterRunId = this.node.RunId, CaptureSequence = sequence,
                OwnershipKind = owner.Kind, OwnerKey = owner.Key, NodeId = owner.NodeId, RunId = owner.RunId, ResourceId = owner.ResourceId,
                NodeKey = owner.Kind == MetricsOwnershipKind.NodeRun ? MetricsStorageIdentity.Hash("node", owner.NodeId) : string.Empty,
                CollectedByNodeId = this.node.NodeId, CollectedByRunId = this.node.RunId,
                ResourceLeaseToken = observation.ResourceLeaseToken, ResourceLeaseFence = observation.ResourceLeaseFence,
                CollectionRequestId = observation.CollectionRequestId, CollectionVersion = observation.CapturedCollectionVersion ?? this.control.GetState().CollectionVersion,
                Kind = observation.Kind, SourceKey = source.SourceKey, StreamKey = stream, Feature = observation.Feature, MetricName = observation.MetricName,
                PhysicalSourceKey = observation.PhysicalSourceKey, ClientKey = observation.ClientKey, ScopeKind = observation.ScopeKind, ScopeKey = observation.ScopeKey,
                ObservedAt = observation.ObservedAtUtc.ToUnixTimeMilliseconds(), ExpiresAt = observation.ObservedAtUtc.Add(this.policies.Retention).ToUnixTimeMilliseconds(),
                PayloadJson = observation.PayloadJson, PayloadBytes = Encoding.UTF8.GetByteCount(observation.PayloadJson)
            };

            if (record.ExpiresAt > this.clock.GetUtcNow().ToUnixTimeMilliseconds()) queue.TryAdd(record, bootstrap);
            else queue.ReportExpired();
        }

        source.CompleteCapture(observations);
    }

    private void ProjectCommitted(IReadOnlyList<MetricsStorageRecord> records, MetricsStorageWriteResult result, CancellationToken token)
    {
        // The provider confirms a batch, not individual rows. Never reconstruct uncertain membership.
        var settled = result.Expired == 0 && result.Rejected == 0 && result.Accepted + result.Duplicates == records.Count;
        var projectors = registry.Snapshot().OfType<IMetricsHistoryProjector>().ToDictionary(p => ((IMetricsStorageSource)p).SourceKey);
        foreach (var row in records)
        {
            if (row.Kind != MetricsStorageRecordKind.History || row.SourceKey == MetricsHistorySummary.Source ||
                !projectors.TryGetValue(row.SourceKey, out var projector)) continue;
            try
            {
                if (settled && !token.IsCancellationRequested && projector.TryProject(row, out var fields))
                    this.summaries.Accumulate(row, fields);
                else this.projectionLosses++;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                this.projectionLosses++;
            }
        }
    }

    private void CloseSummaries(CancellationToken token)
    {
        if (token.IsCancellationRequested) return;
        // Allow one capture cycle for samples materialized at the end of their interval.
        var now = this.clock.GetUtcNow().ToUnixTimeMilliseconds();
        MetricsResourceCoordinator resources = null;
        bool OwnsResource(MetricsStorageRecord row)
        {
            resources ??= services.GetService<MetricsResourceCoordinator>();
            var grant = resources?.GetAuthority(row.ResourceId);
            return grant != null && grant.Generation == row.Generation &&
                grant.Token == row.ResourceLeaseToken && grant.Fence == row.ResourceLeaseFence;
        }

        foreach (var row in this.summaries.CloseBefore(now - 1000, OwnsResource))
        {
            if (row.Generation == this.state.Generation && row.ExpiresAt > now && !token.IsCancellationRequested)
                queue.TryAddSummary(row with { CaptureSequence = checked(++this.sequence) });
            else this.projectionLosses++;
        }
    }

    private void ResolveSources()
    {
        foreach (var registration in services.GetServices<MetricsStorageSourceRegistration>())
        {
            if (this.factories.Contains(registration.SourceKey)) continue;
            try
            {
                var source = registration.Factory(services);
                if (source is null) { this.unavailableSources.Add(registration.SourceKey); continue; }

                if (source.SourceKey != registration.SourceKey) throw new InvalidOperationException("Mismatched metrics source identity.");
                registry.Register(source); this.factories.Add(registration.SourceKey); this.unavailableSources.Remove(registration.SourceKey);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException) { this.unavailableSources.Add(registration.SourceKey); this.Failed(Operation.Registration, "source-registration-failed", exception); }
        }

        if (this.unavailableSources.Count == 0) this.Recovered(Operation.Registration);
    }

    private void Failed(Operation operation, string reason, Exception exception = null)
    {
        var now = this.clock.GetUtcNow();
        this.unresolved[operation] = reason;
        this.failureCount++;
        this.lastFailureAt = now;
        this.lastFailureReason = reason;
        if (operation is Operation.Open or Operation.Flush)
        {
            var ticks = this.policies.RetryInitialDelay.Ticks * Math.Pow(2, Math.Min(this.retryExponent++, 20));
            this.nextRetry = now.AddTicks((long)Math.Min(this.policies.RetryMaximumDelay.Ticks, ticks));
        }

        logger.LogWarning("[{LogKey}] metrics storage operation failed (reason={Reason}, exceptionType={ExceptionType})", "MetricsStorage", reason, exception?.GetType().Name);
    }

    private void Recovered(Operation operation)
    {
        if (!this.unresolved.Remove(operation)) return;
        if (this.unresolved.ContainsKey(Operation.Flush) || this.unresolved.ContainsKey(Operation.Open)) return;

        this.nextRetry = default;
        this.retryExponent = 0;
    }

    private void UpdateStatus()
    {
        var queued = queue.GetStatus(out var oldest);
        if (queued.Dropped > this.observedLosses) this.lastLossAt = this.clock.GetUtcNow();
        this.observedLosses = queued.Dropped;

        var failure = this.unresolved.ContainsValue(this.lastFailureReason) ? this.lastFailureReason : this.unresolved.Values.FirstOrDefault();
        var restoration = this.state is null ? "pending" : failure is not null ? "degraded" : this.unavailableSources.Count > 0 ? "partial" : "ready";
        var next = new MetricsStorageStatus(provider.GetType().Name, restoration, this.state?.Generation ?? this.resetGeneration,
            queued.Count, queued.Bytes, queued.Dropped, this.lastFlush, failure, queued.Expired, queued.Rejected,
            ((provider as InMemoryMetricsStorageProvider)?.EvictedRecords ?? 0) - this.evictedAtReset, queued.InFlight, queued.InFlightBytes)
        {
            OldestPendingAtUtc = oldest,
            FailureCount = this.failureCount,
            LastFailureAtUtc = this.lastFailureAt,
            LastFailureReason = this.lastFailureReason,
            LastLossAtUtc = this.lastLossAt,
            HasUnresolvedLoss = queued.Dropped > this.settledLosses
        };
        Volatile.Write(ref this.snapshot, new(next, this.unresolved.ContainsKey(Operation.Open) ? this.leaseExpires : null));
        diagnostics.UpdateSummaryLosses(queue.SummaryLosses + this.projectionLosses + this.summaries.Omitted);
        diagnostics.Update(next);
    }

    private enum Operation { Open, Flush, Capture, Registration, Sweep, Clear }

    private sealed record WriterSnapshot(MetricsStorageStatus Status, DateTimeOffset? UnavailableAfter);
}
