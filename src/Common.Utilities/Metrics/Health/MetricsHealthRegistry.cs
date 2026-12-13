// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Holds the latest local evidence for fixed collector groups and feature slots without performing provider I/O.</summary>
/// <example><code>var report = services.GetRequiredService&lt;MetricsHealthRegistry&gt;().Snapshot();</code></example>
public sealed class MetricsHealthRegistry
{
    private readonly object gate = new();
    private readonly Dictionary<MetricsGroupKey, Group> groups = [];
    private readonly Dictionary<string, List<Group>> byOwner = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MetricsResourceAuthority> authorities = new(StringComparer.Ordinal);
    private readonly IMetricsControl control;
    private readonly MetricsStorageOptions storage;
    private readonly TimeProvider clock;
    private readonly NodeRun node;
    private readonly int multiplier;
    private Dictionary<string, Recording> recordings = Slots();
    private long sequence;

    /// <summary>Uses the shared process controls, identity, clock and resource registration budget.</summary>
    /// <example><code>var registry = new MetricsHealthRegistry(control, options, storage, clock);</code></example>
    public MetricsHealthRegistry(IMetricsControl control, MetricsOptions options, MetricsStorageOptions storage,
        TimeProvider timeProvider = null, INodeIdentityProvider identities = null, IEnumerable<IDatabaseMetricsCapabilities> capabilities = null)
    {
        this.control = control;
        this.storage = storage;
        this.multiplier = options.StaleIntervalMultiplier;
        this.clock = timeProvider ?? TimeProvider.System;
        this.node = (identities ?? new NodeIdentityProvider()).GetCurrent();
        foreach (var missing in (capabilities ?? []).SelectMany(x => x.Unavailable).Distinct())
        {
            this.RegisterGroup(new(missing.Scope, missing.Provider), TimeSpan.Zero, missing.Provider, unavailableReason: missing.Reason);
        }
    }

    /// <summary>Registers a bounded schedule before the first attempt. Repeated registration preserves the existing deadline.</summary>
    /// <example><code>registry.RegisterGroup(new("system", "runtime"), TimeSpan.FromSeconds(1));</code></example>
    public void RegisterGroup(MetricsGroupKey key, TimeSpan interval, string label = null, DateTimeOffset? eligibleAtUtc = null, string unavailableReason = null)
    {
        if (unavailableReason is null) ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        if (!ValidName(key.Collector) || !ValidName(key.Group) || key.ResourceId is not null && !MetricsStorageIdentity.IsKey(key.ResourceId)) return;
        lock (this.gate)
        {
            if (this.groups.ContainsKey(key)) return;
            var owner = key.ResourceId ?? string.Empty;
            if (!this.byOwner.TryGetValue(owner, out var schedules))
            {
                if (key.ResourceId is not null && this.byOwner.Count - (this.byOwner.ContainsKey(string.Empty) ? 1 : 0) >= this.storage.QueryCacheEntries) return;
                this.byOwner.Add(owner, schedules = []);
            }

            if (schedules.Count >= (key.ResourceId is null ? 32 : 2)) return;
            var start = eligibleAtUtc ?? this.clock.GetUtcNow();
            var group = new Group(key, SafeLabel(label), interval, start, SafeReason(unavailableReason));
            this.groups.Add(key, group);
            schedules.Add(group);
            this.Restart(group, start, this.control.GetState());
        }
    }

    /// <summary>Removes a registration when a provisional store name resolves to a physical owner.</summary>
    /// <example><code>registry.UnregisterGroup(oldKey);</code></example>
    public void UnregisterGroup(MetricsGroupKey key)
    {
        lock (this.gate)
        {
            if (!this.groups.Remove(key, out var group)) return;
            var owner = key.ResourceId ?? string.Empty;
            var schedules = this.byOwner[owner];
            schedules.Remove(group);
            if (schedules.Count == 0) this.byOwner.Remove(owner);
        }
    }

    /// <summary>Returns the bounded local grant keys without copying or reevaluating every schedule.</summary>
    /// <example><code>var ids = registry.GetResourceIds();</code></example>
    public IReadOnlyList<string> GetResourceIds()
    {
        lock (this.gate) return this.authorities.Keys.ToArray();
    }

    /// <summary>Installs a grant. Only a change of authority restarts warmup.</summary>
    /// <example><code>registry.SetAuthority(grant);</code></example>
    public void SetAuthority(MetricsResourceAuthority authority)
    {
        lock (this.gate)
        {
            var previous = this.authorities.GetValueOrDefault(authority.ResourceId);
            if (previous is null && this.authorities.Count >= this.storage.QueryCacheEntries) return;
            if (previous is not null && (previous.Generation > authority.Generation ||
                previous.Generation == authority.Generation && previous.Fence > authority.Fence)) return;
            this.authorities[authority.ResourceId] = authority;
            if (SameOwner(previous, authority)) return;
            this.RestartResource(authority.ResourceId);
        }
    }

    /// <summary>Invalidates receipts immediately on release. Alias retirement also removes its schedules.</summary>
    /// <example><code>registry.Retire(resourceId);</code></example>
    public void Retire(string resourceId, bool unregister = false)
    {
        lock (this.gate)
        {
            if (this.authorities.Remove(resourceId)) this.RestartResource(resourceId);
            if (unregister && this.byOwner.Remove(resourceId, out var schedules))
            {
                foreach (var group in schedules) this.groups.Remove(group.Key);
            }
        }
    }

    /// <summary>Admits a scheduled or manual attempt only for the current period and authority.</summary>
    /// <example><code>var attempt = registry.BeginAttempt(key, grant);</code></example>
    public MetricsHealthAttempt BeginAttempt(MetricsGroupKey key, MetricsResourceAuthority authority = null, DateTimeOffset? nextDueAtUtc = null)
    {
        lock (this.gate)
        {
            if (!this.groups.TryGetValue(key, out var group)) return null;
            var state = this.control.GetState();
            this.Reconcile(group, state);
            if (Paused(key, state) || group.Capability is not null) return null;
            if (key.ResourceId is { } id)
            {
                if (authority?.ResourceId != id || !this.Valid(authority)) return null;
                if (!SameOwner(this.authorities.GetValueOrDefault(id), authority)) return null;
            }

            var now = this.clock.GetUtcNow();
            group.Attempt = now;
            group.NextDue = nextDueAtUtc ?? AddInterval(now, group.Interval);
            return group.Pending = new(key, ++this.sequence);
        }
    }

    /// <summary>Updates the next expected time for a worker whose manual requests keep the original schedule.</summary>
    /// <example><code>registry.SetNextDue(key, scheduledAt);</code></example>
    public void SetNextDue(MetricsGroupKey key, DateTimeOffset nextDueAtUtc)
    {
        lock (this.gate)
        {
            if (!this.groups.TryGetValue(key, out var group)) return;
            group.NextDue = nextDueAtUtc;
            if (group.Attempt is null && group.Start < nextDueAtUtc) group.Ready = group.Start = nextDueAtUtc;
        }
    }

    /// <summary>Accepts a single current outcome. A failed or baseline-only attempt never advances the success time.</summary>
    /// <example><code>registry.CompleteAttempt(attempt, observation.ObservedAtUtc);</code></example>
    public void CompleteAttempt(MetricsHealthAttempt receipt, DateTimeOffset? observedAtUtc, string failure = null,
        bool baseline = false, string unavailableReason = null)
    {
        if (receipt is null) return;
        lock (this.gate)
        {
            if (!this.groups.TryGetValue(receipt.Key, out var group)) return;
            var state = this.control.GetState();
            this.Reconcile(group, state);
            if (!ReferenceEquals(receipt, group.Pending) || Paused(receipt.Key, state) || !this.Active(receipt.Key)) return;

            group.Pending = null;
            if (observedAtUtc.HasValue)
            {
                group.Success = observedAtUtc;
                group.CurrentSuccess = observedAtUtc;
            }

            group.Unavailable = SafeReason(unavailableReason);
            group.Baseline = baseline;
            if (!baseline || failure is not null || observedAtUtc.HasValue) group.Failure = SafeReason(failure);
        }
    }

    /// <summary>Marks an admitted recording successful, regardless of the recorded business result.</summary>
    /// <example><code>registry.RecordSuccess("messaging");</code></example>
    public void RecordSuccess(string feature, long? collectionVersion = null) => this.Record(feature, null, collectionVersion);

    /// <summary>Retains the time and bounded reason code of an instrumentation failure.</summary>
    /// <example><code>registry.RecordFailure("http", "recording-failed");</code></example>
    public void RecordFailure(string feature, string reason, long? collectionVersion = null) =>
        this.Record(feature, reason == "definition-conflict" ? reason : "recording-failed", collectionVersion);

    /// <summary>Returns a detached local view of every registered group and active feature slot.</summary>
    /// <example><code>var groups = registry.Snapshot().Groups;</code></example>
    public MetricsHealthReport Snapshot() => this.Capture(null, null, true);

    /// <summary>Captures node-local groups and recording activity for the next writer renewal.</summary>
    /// <example><code>var report = registry.RunReport(coordinator.GetStatus());</code></example>
    public MetricsHealthReport RunReport(MetricsStorageStatus status) => this.Capture(status, null, false);

    /// <summary>Captures only the groups protected by an exact unexpired resource lease.</summary>
    /// <example><code>var report = registry.ResourceReport(grant);</code></example>
    public MetricsHealthReport ResourceReport(MetricsResourceAuthority authority) =>
        authority is null ? null : this.Capture(null, authority, false);

    /// <summary>Clears local history and outstanding receipts while retaining registration and pause state.</summary>
    /// <example><code>registry.Reset();</code></example>
    public void Reset()
    {
        lock (this.gate)
        {
            Volatile.Write(ref this.recordings, Slots());
            this.authorities.Clear();
            foreach (var group in this.groups.Values)
            {
                group.Success = null;
                group.Attempt = null;
                this.Restart(group, this.clock.GetUtcNow(), this.control.GetState());
            }
        }
    }

    private MetricsHealthReport Capture(MetricsStorageStatus writer, MetricsResourceAuthority authority, bool all)
    {
        lock (this.gate)
        {
            if (authority is not null && (!SameOwner(this.authorities.GetValueOrDefault(authority.ResourceId), authority) ||
                !this.Valid(authority))) return null;

            var now = this.clock.GetUtcNow();
            var state = this.control.GetState();
            var groups = new List<MetricsGroupHealth>();
            IEnumerable<Group> schedules = all ? this.groups.Values : this.byOwner.GetValueOrDefault(authority?.ResourceId ?? string.Empty) ?? [];
            foreach (var group in schedules)
            {
                this.Reconcile(group, state);
                var result = MetricsHealthPolicy.EvaluateGroup(group.Interval, this.multiplier, group.Start,
                    group.CurrentSuccess, now, Paused(group.Key, state), this.Active(group.Key),
                    group.Unavailable is not null, group.Failure is not null, group.Baseline);
                groups.Add(new(group.Key, group.Label, group.Interval, group.Start, group.Attempt, group.Success,
                    result is MetricsHealthState.Paused or MetricsHealthState.Inactive or MetricsHealthState.Unavailable ? null : group.NextDue,
                    result, group.Unavailable ?? group.Failure ?? (group.Baseline ? "baseline" : null)));
            }

            var activity = new List<MetricsRecordingHealth>();
            if (authority is null)
            {
                foreach (var (feature, slot) in this.recordings)
                {
                    lock (slot)
                    {
                        if (slot.Success is null && slot.Count == 0) continue;
                        activity.Add(new(feature, slot.Success, slot.Count, slot.LastFailure, slot.Reason, slot.Current));
                    }
                }
            }

            return new(this.node.NodeId, this.node.RunId, authority?.Generation ?? writer?.Generation ?? 0,
                authority?.ResourceId, authority?.Fence ?? 0, now, authority is null ? this.storage.WriterRenewInterval : this.storage.ResourceRenewInterval,
                this.storage.CaptureInterval, this.storage.FlushInterval, this.multiplier, state.CollectionEnabled, state.StorageEnabled,
                state.CollectionVersion, state.StorageVersion,
                groups.OrderBy(g => g.Key.Collector, StringComparer.Ordinal).ThenBy(g => g.Key.Group, StringComparer.Ordinal).ToArray(),
                activity.ToArray(), writer is null ? null : new(writer, this.storage.FlushInterval));
        }
    }

    private void Record(string feature, string failure, long? version)
    {
        if (feature is null || !Volatile.Read(ref this.recordings).TryGetValue(feature, out var slot)) return;
        lock (slot)
        {
            var state = this.control.GetState();
            if (!state.CollectionEnabled || version.HasValue && version != state.CollectionVersion) return;
            if (failure is null)
            {
                slot.Success = this.clock.GetUtcNow();
                slot.Current = null;
            }
            else
            {
                slot.Count++;
                slot.LastFailure = this.clock.GetUtcNow();
                slot.Reason = slot.Current = failure;
            }
        }
    }

    private static Dictionary<string, Recording> Slots() =>
        MetricsFeatureNames.RecordingFeatures.ToDictionary(name => name, _ => new Recording(), StringComparer.Ordinal);

    private bool Valid(MetricsResourceAuthority authority) =>
        authority is not null && this.clock.GetElapsedTime(authority.GrantedAtTimestamp) < authority.ValidFor;

    private bool Active(MetricsGroupKey key) => key.ResourceId is null || this.Valid(this.authorities.GetValueOrDefault(key.ResourceId));

    private static bool SameOwner(MetricsResourceAuthority left, MetricsResourceAuthority right) =>
        left is not null && right is not null && (left.Generation, left.Fence, left.Token) == (right.Generation, right.Fence, right.Token);

    private static bool Paused(MetricsGroupKey key, MetricsControlState state) =>
        !state.CollectionEnabled || key.ResourceId is not null && !state.StorageEnabled;

    private void RestartResource(string resourceId)
    {
        if (!this.byOwner.TryGetValue(resourceId, out var schedules)) return;
        foreach (var group in schedules)
        {
            if (this.authorities.ContainsKey(resourceId))
            {
                group.Attempt = null;
                group.Success = null;
            }

            this.Restart(group, this.clock.GetUtcNow(), this.control.GetState());
        }
    }

    private void Reconcile(Group group, MetricsControlState state)
    {
        var changed = group.CollectionVersion != state.CollectionVersion;
        var storageChanged = group.Key.ResourceId is not null && group.StorageVersion != state.StorageVersion;
        if (!changed && !storageChanged) return;
        var at = changed ? state.CollectionChangedAtUtc : state.StorageChangedAtUtc;
        if (storageChanged && state.StorageChangedAtUtc > at) at = state.StorageChangedAtUtc;
        this.Restart(group, at, state);
    }

    private void Restart(Group group, DateTimeOffset at, MetricsControlState state)
    {
        group.Pending = null;
        group.CollectionVersion = state.CollectionVersion;
        group.StorageVersion = state.StorageVersion;
        group.CurrentSuccess = null;
        group.Failure = null;
        group.Unavailable = group.Capability;
        group.Baseline = false;
        group.Start = group.Ready > at ? group.Ready : at;
        group.NextDue = group.Start;
    }

    private static DateTimeOffset AddInterval(DateTimeOffset now, TimeSpan interval) =>
        DateTimeOffset.MaxValue - now < interval ? DateTimeOffset.MaxValue : now + interval;

    private static bool ValidName(string name) => name is { Length: > 0 and <= 64 } && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private static string SafeLabel(string name) => DatabaseMetricsDescriptor.IsLabel(name) ? name : null;

    private static string SafeReason(string code) => code switch
    {
        null or "unsupported" or "statistics-disabled" or "permission-denied" or "identity-unresolved" or "busy" or "timeout"
            or "description-unavailable" or "provider-unsupported" => code,
        _ => "read-failed"
    };

    private sealed class Recording
    {
        public DateTimeOffset? Success;
        public long Count;
        public DateTimeOffset? LastFailure;
        public string Reason;
        public string Current;
    }

    private sealed class Group(MetricsGroupKey key, string label, TimeSpan interval, DateTimeOffset ready, string capability)
    {
        public readonly MetricsGroupKey Key = key;
        public readonly string Label = label;
        public readonly TimeSpan Interval = interval;
        public DateTimeOffset Ready = ready;
        public readonly string Capability = capability;
        public long CollectionVersion;
        public long StorageVersion;
        public DateTimeOffset Start;
        public DateTimeOffset? Attempt;
        public DateTimeOffset? Success;
        public DateTimeOffset? CurrentSuccess;
        public DateTimeOffset? NextDue;
        public MetricsHealthAttempt Pending;
        public string Failure;
        public string Unavailable;
        public bool Baseline;
    }
}
