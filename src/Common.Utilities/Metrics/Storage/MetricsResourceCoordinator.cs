// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Collections.Concurrent;

/// <summary>Retains immutable resource authority and renews it from the existing capture worker.</summary>
/// <param name="storage">The admitted local writer.</param>
/// <param name="protocol">The configured provider's coordination protocol.</param>
/// <param name="provider">The configured state store.</param>
/// <param name="identity">The cached process descriptor.</param>
/// <param name="control">The local admission controls.</param>
/// <param name="options">Lease and bounded request policies.</param>
/// <param name="timeProvider">The monotonic lease clock.</param>
/// <param name="health">Optional process-local collector evidence.</param>
/// <example><code>var authority = await resources.AcquireAsync(resourceId, "documentstorage", token);</code></example>
public sealed class MetricsResourceCoordinator(MetricsStorageCoordinator storage, MetricsStorageProtocol protocol,
    IMetricsStorageProvider provider, INodeIdentityProvider identity, IMetricsControl control, MetricsStorageOptions options, TimeProvider timeProvider = null, MetricsHealthRegistry health = null)
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, Entry> resources = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Func<string, bool>> callbacks = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim commands = new(1, 1);

    /// <summary>Registers eligibility without I/O; the capture worker subsequently attempts acquisition.</summary>
    /// <example><code>resources.Register(resourceId, "inventory");</code></example>
    public void Register(string resourceId, string feature)
    {
        if (!MetricsStorageIdentity.IsKey(resourceId) || string.IsNullOrEmpty(feature) || feature.Length > 64) throw new ArgumentException("Invalid resource identity.");
        if (!this.resources.ContainsKey(resourceId) && this.resources.Count >= options.QueryCacheEntries) throw new InvalidOperationException("Resource registration limit reached.");
        var entry = this.resources.GetOrAdd(resourceId, _ => new(feature));
        if (entry.Feature != feature) throw new InvalidOperationException("Resource feature mismatch.");
    }

    /// <summary>Stops renewing a provisional resource when its physical identity becomes known.</summary>
    /// <example><code>resources.Unregister(provisionalId);</code></example>
    public void Unregister(string resourceId)
    {
        if (this.resources.TryRemove(resourceId, out _)) health?.Retire(resourceId, true);
    }

    /// <summary>Gets cached current authority without provider access, including from Meter callbacks.</summary>
    /// <example><code>if (resources.GetAuthority(resourceId) is { } authority) Export(authority);</code></example>
    public MetricsResourceAuthority GetAuthority(string resourceId) =>
        control.IsCollectionEnabled && control.IsStorageEnabled ? this.GetGrant(resourceId) : null;

    /// <summary>Returns current evidence even during a local pause, without authorizing any producer work.</summary>
    /// <example><code>var evidence = resources.GetHealthReport(resourceId);</code></example>
    public MetricsHealthReport GetHealthReport(string resourceId) => health?.ResourceReport(this.GetGrant(resourceId));

    private MetricsResourceAuthority GetGrant(string resourceId)
    {
        if (!this.resources.TryGetValue(resourceId, out var entry)) return null;
        var grant = Volatile.Read(ref entry.Grant);
        if (grant is null || grant.Authority.Generation != storage.GetStatus().Generation) return null;
        var elapsed = this.clock.GetElapsedTime(grant.Authority.GrantedAtTimestamp);
        if (elapsed >= grant.Authority.ValidFor) return null;
        return grant.Authority.CollectionRequestId.HasValue && elapsed >= grant.RequestLifetime
            ? grant.Authority with { CollectionRequestId = null } : grant.Authority;
    }

    /// <summary>Registers a bounded eligible resource and attempts to acquire or renew its lease.</summary>
    /// <example><code>var authority = await resources.AcquireAsync(resourceId, "blobstorage", token);</code></example>
    public async Task<MetricsResourceAuthority> AcquireAsync(string resourceId, string feature, CancellationToken cancellationToken = default)
    {
        if (!MetricsStorageIdentity.IsKey(resourceId) || string.IsNullOrEmpty(feature) || feature.Length > 64) throw new ArgumentException("Invalid resource identity.");
        if (!this.resources.ContainsKey(resourceId) && this.resources.Count >= options.QueryCacheEntries) return null;
        var entry = this.resources.GetOrAdd(resourceId, _ => new(feature));
        if (entry.Feature != feature) throw new InvalidOperationException("Resource feature mismatch.");
        await this.RenewAsync(cancellationToken).ConfigureAwait(false);
        return this.GetAuthority(resourceId);
    }

    /// <summary>Registers a nonblocking callback which queues existing background collection on a pending request.</summary>
    /// <example><code>resources.OnRequested("documentstorage", () => worker.RequestCollection());</code></example>
    public void OnRequested(string feature, Func<bool> requested)
    {
        ArgumentNullException.ThrowIfNull(requested);
        this.OnRequested(feature, _ => requested());
    }

    /// <summary>Dispatches a pending marker to the local owner of its exact resource during renewal.</summary>
    /// <param name="feature">The owning feature.</param>
    /// <param name="requested">Queues the supplied resource without blocking. Return false to retry before expiry.</param>
    /// <example><code>resources.OnRequested("database", resourceId => worker.TryQueue(resourceId));</code></example>
    public void OnRequested(string feature, Func<string, bool> requested)
    {
        ArgumentNullException.ThrowIfNull(requested);
        if (string.IsNullOrEmpty(feature) || feature.Length > 64) throw new ArgumentException("Invalid resource feature.");
        if (!this.callbacks.ContainsKey(feature) && this.callbacks.Count >= options.QueryCacheEntries) throw new InvalidOperationException("Resource callback limit reached.");
        this.callbacks[feature] = requested;
    }

    /// <summary>Checks one indexed metadata candidate without requiring a previous measurement or a local worker.</summary>
    /// <example><code>var available = await resources.CanRequestAsync("documentstorage", token);</code></example>
    public async Task<bool> CanRequestAsync(string feature, CancellationToken cancellationToken = default)
    {
        using var admission = control.TryBeginOperation(MetricsActivity.Storage);
        if (admission is null) return false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); timeout.CancelAfter(options.CommandTimeout);
        var page = await provider.ReadStatesAsync(new(MetricsStorageStateKind.ResourceLease, this.clock.GetUtcNow().ToUnixTimeMilliseconds(), 1, Feature: feature), timeout.Token).ConfigureAwait(false);
        return page.IsSuccess && page.Value.Rows.Count > 0;
    }

    /// <summary>Checks an exact resource against the current generation and provider clock without a local collector.</summary>
    /// <param name="feature">The required lease feature.</param>
    /// <param name="resourceId">The opaque resource key.</param>
    /// <param name="cancellationToken">Cancels the provider reads.</param>
    /// <returns>False for an inactive lease. A control pause, invalid selection or provider failure returns a failed result.</returns>
    /// <example><code>var eligible = await resources.CanRequestAsync("database", resourceId, token);</code></example>
    public async Task<Result<bool>> CanRequestAsync(string feature, string resourceId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(feature) || feature.Length > 64 || !MetricsStorageIdentity.IsKey(resourceId))
            return Result<bool>.Failure("invalid-collection-request");
        if (!control.IsCollectionEnabled) return Result<bool>.Failure("metrics-collection-disabled");
        using var admission = control.TryBeginOperation(MetricsActivity.Storage);
        if (admission is null) return Result<bool>.Failure("metrics-storage-paused");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.CommandTimeout);
        try
        {
            var lease = await provider.ReadStateAsync(MetricsStorageIdentity.ResourceStateId(resourceId), timeout.Token).ConfigureAwait(false);
            var global = await provider.ReadStateAsync(MetricsStorageIdentity.GlobalStateId, timeout.Token).ConfigureAwait(false);
            var time = await provider.GetUtcNowAsync(timeout.Token).ConfigureAwait(false);
            if (!lease.IsSuccess || !global.IsSuccess || global.Value?.SchemaVersion != 2 || !time.IsSuccess)
                return Result<bool>.Failure("metrics-storage-unavailable");
            return Result<bool>.Success(MetricsStorageProtocol.IsActive(lease.Value, resourceId, feature, global.Value.Generation, time.Value));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return Result<bool>.Failure("metrics-storage-unavailable"); }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException and not StackOverflowException)
        {
            return Result<bool>.Failure("metrics-storage-unavailable");
        }
    }

    /// <summary>Renews registered leases and dispatches coalesced requests without measuring feature tables.</summary>
    /// <example><code>await resources.RenewAsync(stoppingToken);</code></example>
    public async Task RenewAsync(CancellationToken cancellationToken = default)
    {
        if (!control.IsCollectionEnabled || !control.IsStorageEnabled || this.resources.IsEmpty || !await this.commands.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return;
        try
        {
            using var admission = control.TryBeginOperation(MetricsActivity.Storage);
            if (admission is null) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); timeout.CancelAfter(options.CommandTimeout);
            var session = await storage.GetSessionAsync(timeout.Token).ConfigureAwait(false);
            if (!session.IsSuccess) return;
            foreach (var pair in this.resources)
            {
                if (!control.IsCollectionEnabled || !control.IsStorageEnabled) break;
                var entry = pair.Value; var previous = this.GetAuthority(pair.Key);
                if (entry.Attempted && this.clock.GetElapsedTime(entry.RenewedAt) < options.ResourceRenewInterval)
                {
                    this.Dispatch(entry, previous);
                    continue;
                }

                var token = previous?.Generation == session.Value.Generation ? previous.Token : Guid.NewGuid();
                var started = this.clock.GetTimestamp();
                var result = await protocol.LeaseAsync(new(identity.GetCurrent(), session.Value.Generation, session.Value.Token, pair.Key, entry.Feature,
                    options.ResourceLeaseDuration, previous is null || previous.Generation != session.Value.Generation ? MetricsResourceLeaseAction.Acquire : MetricsResourceLeaseAction.Renew, token, previous?.Fence ?? 0)
                {
                    HealthReport = health?.ResourceReport(previous)
                }, timeout.Token).ConfigureAwait(false);
                entry.RenewedAt = started; entry.Attempted = true;
                if (!this.resources.TryGetValue(pair.Key, out var registered) || registered != entry) continue;
                if (!result.IsSuccess || !result.Value.Owned)
                {
                    health?.Retire(pair.Key);
                    Volatile.Write(ref entry.Grant, null);
                    continue;
                }

                var lease = result.Value.Lease;
                var authority = new MetricsResourceAuthority(pair.Key, lease.Generation, lease.Token, lease.Fence, started,
                    TimeSpan.FromMilliseconds(Math.Max(0, lease.LeaseExpiresAt - result.Value.ServerNow)), lease.PendingRequestId);
                if (previous?.Token != authority.Token) entry.DispatchedRequest = null;
                var lifetime = TimeSpan.FromMilliseconds(Math.Max(0, (lease.RequestExpiresAt ?? 0) - result.Value.ServerNow));
                health?.SetAuthority(authority);
                Volatile.Write(ref entry.Grant, new Grant(authority, lifetime));
                this.Dispatch(entry, this.GetAuthority(pair.Key));
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        finally { this.commands.Release(); }
    }

    /// <summary>Releases cached collector authority within the caller's shutdown budget; paused storage performs no provider operations.</summary>
    /// <example><code>await resources.ReleaseAsync(stoppingToken);</code></example>
    public async Task ReleaseAsync(CancellationToken cancellationToken = default)
    {
        await this.commands.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var leases = this.resources.Select(pair => (Resource: pair.Key, Entry: pair.Value, Authority: Volatile.Read(ref pair.Value.Grant)?.Authority)).ToArray();
            foreach (var lease in leases)
            {
                health?.Retire(lease.Resource);
                Volatile.Write(ref lease.Entry.Grant, null);
                lease.Entry.Attempted = false; lease.Entry.DispatchedRequest = null;
            }

            using var admission = control.TryBeginOperation(MetricsActivity.Storage);
            if (admission is null || leases.All(lease => lease.Authority is null)) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); timeout.CancelAfter(options.CommandTimeout);
            var session = await storage.GetSessionAsync(timeout.Token).ConfigureAwait(false);
            if (!session.IsSuccess) return;
            foreach (var lease in leases)
            {
                if (!control.IsStorageEnabled) break;
                if (lease.Authority is not { } authority || authority.Generation != session.Value.Generation) continue;
                await protocol.LeaseAsync(new(identity.GetCurrent(), authority.Generation, session.Value.Token, lease.Resource, lease.Entry.Feature,
                    options.ResourceLeaseDuration, MetricsResourceLeaseAction.Release, authority.Token, authority.Fence), timeout.Token).ConfigureAwait(false);
            }
        }
        finally { this.commands.Release(); }
    }

    /// <summary>Queues provider-backed pending markers for a bounded feature resource page; never samples synchronously.</summary>
    /// <example><code>var request = await resources.RequestCollectionAsync("filestorage", token);</code></example>
    public async Task<Result<MetricsResourceCollectionReceipt>> RequestCollectionAsync(string feature, CancellationToken cancellationToken = default)
    {
        using var admission = control.TryBeginOperation(MetricsActivity.Storage);
        if (admission is null) return Result<MetricsResourceCollectionReceipt>.Failure("metrics-storage-paused");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); timeout.CancelAfter(options.CommandTimeout);
        var requestId = Guid.NewGuid(); Guid? acceptedId = null; var count = 0; var rejected = 0; var readFailed = false; string cursor = null; var pages = 0;
        try
        {
            var session = await storage.GetSessionAsync(timeout.Token).ConfigureAwait(false);
            if (!session.IsSuccess) return Result<MetricsResourceCollectionReceipt>.Failure(session);
            do
            {
                if (!control.IsStorageEnabled) { readFailed = true; break; }

                var result = await provider.ReadStatesAsync(new(MetricsStorageStateKind.ResourceLease, this.clock.GetUtcNow().ToUnixTimeMilliseconds(), Math.Min(options.ReadPageSize, options.NodePageSize), Feature: feature, Cursor: cursor), timeout.Token).ConfigureAwait(false);
                if (!result.IsSuccess) { readFailed = true; break; }

                foreach (var row in result.Value.Rows)
                {
                    var accepted = await protocol.RequestCollectionAsync(new(row.ResourceId, session.Value.Generation, requestId, TimeSpan.FromSeconds(60)), timeout.Token).ConfigureAwait(false);
                    if (accepted.IsSuccess) { count++; acceptedId ??= accepted.Value; }
                    else rejected++;
                }

                cursor = result.Value.HasMore ? result.Value.Cursor : null;
            }
            while (cursor is not null && ++pages < options.QueryMaxPages);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { readFailed = true; }

        return count > 0 ? Result<MetricsResourceCollectionReceipt>.Success(new(acceptedId.Value, count, rejected, cursor is null && !readFailed && rejected == 0))
            : Result<MetricsResourceCollectionReceipt>.Failure(readFailed ? "metrics-storage-unavailable" : rejected > 0 ? "metrics-collection-publication-failed" : "no-eligible-resource");
    }

    /// <summary>Queues finite markers for a bounded set of exact, active resources in the current generation.</summary>
    /// <param name="feature">The required lease feature.</param>
    /// <param name="resourceIds">Distinct opaque keys, bounded by the query series limit.</param>
    /// <param name="cancellationToken">Cancels publication of outstanding markers.</param>
    /// <returns>The accepted and rejected targets, or failure if no marker was accepted.</returns>
    /// <example><code>var queued = await resources.RequestCollectionAsync("database", [resourceId], token);</code></example>
    public Task<Result<MetricsResourceCollectionReceipt>> RequestCollectionAsync(string feature, IReadOnlyList<string> resourceIds, CancellationToken cancellationToken = default) =>
        this.RequestTargetsAsync(feature, resourceIds, null, cancellationToken);

    /// <summary>Queues exact resource markers only if the selected generation is still current.</summary>
    /// <param name="feature">The required lease feature.</param>
    /// <param name="resourceIds">Opaque keys from the server-side selection.</param>
    /// <param name="generation">The catalog's clear boundary.</param>
    /// <param name="cancellationToken">Cancels publication of outstanding markers.</param>
    /// <returns>The accepted and rejected targets, or failure if no marker was accepted.</returns>
    /// <example><code>var queued = await resources.RequestCollectionAsync("database", [resourceId], page.Generation, token);</code></example>
    public Task<Result<MetricsResourceCollectionReceipt>> RequestCollectionAsync(string feature, IReadOnlyList<string> resourceIds, long generation, CancellationToken cancellationToken = default) =>
        this.RequestTargetsAsync(feature, resourceIds, generation, cancellationToken);

    private async Task<Result<MetricsResourceCollectionReceipt>> RequestTargetsAsync(string feature, IReadOnlyList<string> resourceIds, long? generation, CancellationToken cancellationToken)
    {
        var targets = resourceIds?.Distinct(StringComparer.Ordinal).ToArray();
        if (string.IsNullOrWhiteSpace(feature) || feature.Length > 64 || targets is not { Length: > 0 } || targets.Length > options.QueryMaxSeries
            || targets.Any(id => !MetricsStorageIdentity.IsKey(id)) || generation <= 0)
            return Result<MetricsResourceCollectionReceipt>.Failure("invalid-collection-request");

        using var collection = control.TryBeginOperation(MetricsActivity.Collection);
        if (collection is null) return Result<MetricsResourceCollectionReceipt>.Failure("metrics-collection-disabled");
        using var admission = control.TryBeginOperation(MetricsActivity.Storage);
        if (admission is null) return Result<MetricsResourceCollectionReceipt>.Failure("metrics-storage-paused");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.CommandTimeout);
        var accepted = new List<string>();
        var requestId = Guid.NewGuid();
        var acceptedId = Guid.Empty;
        var failed = false;
        try
        {
            if (generation is null)
            {
                var global = await provider.ReadStateAsync(MetricsStorageIdentity.GlobalStateId, timeout.Token).ConfigureAwait(false);
                if (!global.IsSuccess || global.Value?.SchemaVersion != 2) return Result<MetricsResourceCollectionReceipt>.Failure("metrics-storage-unavailable");
                generation = global.Value.Generation;
            }

            foreach (var resourceId in targets)
            {
                if (!control.IsCollectionEnabled || !control.IsStorageEnabled) break;
                try
                {
                    var result = await protocol.RequestCollectionAsync(new(resourceId, generation.Value, requestId, TimeSpan.FromSeconds(60), feature), timeout.Token).ConfigureAwait(false);
                    if (result.IsSuccess)
                    {
                        accepted.Add(resourceId);
                        if (acceptedId == Guid.Empty) acceptedId = result.Value;
                    }
                    else if (result.Messages.FirstOrDefault() is not ("resource-unavailable" or "stale-fence")) failed = true;
                }
                catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException and not StackOverflowException)
                {
                    failed = true;
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { failed = true; }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException and not StackOverflowException)
        {
            return Result<MetricsResourceCollectionReceipt>.Failure("metrics-storage-unavailable");
        }

        if (accepted.Count == 0) return Result<MetricsResourceCollectionReceipt>.Failure(failed ? "metrics-storage-unavailable" : "no-eligible-resource");
        var rejected = targets.Except(accepted, StringComparer.Ordinal).ToArray();
        return Result<MetricsResourceCollectionReceipt>.Success(new(acceptedId, accepted.Count, rejected.Length, rejected.Length == 0)
        {
            AcceptedResourceIds = accepted.ToArray(),
            RejectedResourceIds = rejected
        });
    }

    private void Dispatch(Entry entry, MetricsResourceAuthority authority)
    {
        if (authority?.CollectionRequestId is not { } request || request == entry.DispatchedRequest || !this.callbacks.TryGetValue(entry.Feature, out var callback)) return;
        if (callback(authority.ResourceId)) entry.DispatchedRequest = request;
    }

    private sealed record Grant(MetricsResourceAuthority Authority, TimeSpan RequestLifetime);

    private sealed class Entry(string feature)
    {
        public string Feature { get; } = feature;

        public Grant Grant;

        public long RenewedAt;

        public bool Attempted;

        public Guid? DispatchedRequest;
    }
}

/// <summary>Captures publication authority at measurement start; it must never be replaced on a delayed result.</summary>
/// <param name="ResourceId">The opaque shared resource.</param>
/// <param name="Generation">The clear boundary at admission.</param>
/// <param name="Token">The acquisition token.</param>
/// <param name="Fence">The increasing collector fence.</param>
/// <param name="GrantedAtTimestamp">The conservative local monotonic lease start.</param>
/// <param name="ValidFor">The provider-granted remaining lifetime.</param>
/// <param name="CollectionRequestId">The coalesced request acknowledged by a fenced publication.</param>
/// <example><code>var owner = MetricsOwner.ForResource(authority.ResourceId);</code></example>
public sealed record MetricsResourceAuthority(string ResourceId, long Generation, Guid Token, long Fence, long GrantedAtTimestamp, TimeSpan ValidFor, Guid? CollectionRequestId);

/// <summary>Reports bounded provider-marker publication independently of later background measurement completion.</summary>
/// <param name="RequestId">The first accepted or coalesced marker identifier.</param>
/// <param name="AcceptedResources">Resources with an accepted pending marker.</param>
/// <param name="RejectedResources">Resources whose marker could not be published.</param>
/// <param name="Complete">Whether all metadata pages and marker publications completed within the limits.</param>
/// <example><code>if (!receipt.Complete) ShowPartialPublication(receipt.AcceptedResources);</code></example>
public sealed record MetricsResourceCollectionReceipt(Guid RequestId, int AcceptedResources, int RejectedResources, bool Complete)
{
    /// <summary>Gets exact targets with a new or previously pending marker for a targeted request.</summary>
    /// <example><code>var queued = receipt.AcceptedResourceIds.Contains(resourceId);</code></example>
    public IReadOnlyList<string> AcceptedResourceIds { get; init; } = [];

    /// <summary>Gets exact targets that were inactive, unreachable or outside the deadline for a targeted request.</summary>
    /// <example><code>var rejected = receipt.RejectedResourceIds.Count;</code></example>
    public IReadOnlyList<string> RejectedResourceIds { get; init; } = [];
}
