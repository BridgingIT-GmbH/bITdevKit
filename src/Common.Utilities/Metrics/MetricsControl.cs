// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Identifies independently controllable metrics activities.</summary>
/// <example><code>metrics.Disable(MetricsActivity.Storage);</code></example>
[Flags]
public enum MetricsActivity
{
    /// <summary>No activities.</summary>
    None = 0,

    /// <summary>Recording, sampling, and usage measurement.</summary>
    Collection = 1,

    /// <summary>Background persistence, restoration, and retention.</summary>
    Storage = 2,

    /// <summary>Collection and storage together.</summary>
    All = Collection | Storage
}

/// <summary>Describes effective process-wide controls, including temporary code scopes.</summary>
/// <param name="CollectionEnabled">Whether collection is currently admitted.</param>
/// <param name="StorageEnabled">Whether persistence work is currently admitted.</param>
/// <param name="CollectionSuspensions">Active code scopes pausing collection.</param>
/// <param name="StorageSuspensions">Active code scopes pausing persistence.</param>
/// <param name="CollectionVersion">Changes whenever effective collection state changes.</param>
/// <example><code>var enabled = control.GetState().CollectionEnabled;</code></example>
public sealed record MetricsControlState(bool CollectionEnabled, bool StorageEnabled, int CollectionSuspensions, int StorageSuspensions, long CollectionVersion)
{
    /// <summary>Gets the time of the last effective collection change or reset.</summary>
    /// <example><code>var start = state.CollectionChangedAtUtc;</code></example>
    public DateTimeOffset CollectionChangedAtUtc { get; init; }

    /// <summary>Gets the time of the last effective storage change.</summary>
    /// <example><code>var start = state.StorageChangedAtUtc;</code></example>
    public DateTimeOffset StorageChangedAtUtc { get; init; }

    /// <summary>Changes on storage transitions so shared-resource rates never span a storage suspension.</summary>
    /// <example><code>var version = control.GetState().StorageVersion;</code></example>
    public long StorageVersion { get; init; }

    /// <summary>Gets the last ad hoc collection override delivered to this process.</summary>
    /// <example><code>var paused = state.GlobalCollection is false;</code></example>
    public bool? GlobalCollection { get; init; }

    /// <summary>Gets the last ad hoc storage override delivered to this process.</summary>
    /// <example><code>var paused = state.GlobalStorage is false;</code></example>
    public bool? GlobalStorage { get; init; }

    /// <summary>Gets whether local code prevents collection.</summary>
    /// <example><code>var codePaused = state.LocalCollectionDisabled;</code></example>
    public bool LocalCollectionDisabled { get; init; }

    /// <summary>Gets whether local code prevents persistence.</summary>
    /// <example><code>var codePaused = state.LocalStorageDisabled;</code></example>
    public bool LocalStorageDisabled { get; init; }
}

/// <summary>Controls process-wide collection and persistence without clearing retained measurements.</summary>
/// <example><code>using var pause = await metrics.SuspendAsync();</code></example>
public interface IMetricsControl
{
    /// <summary>Gets whether new measurements are accepted.</summary>
    /// <example><code>if (control.IsCollectionEnabled) { /* collect */ }</code></example>
    bool IsCollectionEnabled { get; }

    /// <summary>Gets whether background persistence is accepted.</summary>
    /// <example><code>var enabled = control.IsStorageEnabled;</code></example>
    bool IsStorageEnabled { get; }

    /// <summary>Gets active collection time since this process control was created, excluding pauses.</summary>
    /// <example><code>var duration = control.CollectionElapsed;</code></example>
    TimeSpan CollectionElapsed { get; }

    /// <summary>Returns the current effective state without provider work.</summary>
    /// <example><code>var state = control.GetState();</code></example>
    MetricsControlState GetState();

    /// <summary>Enables selected activities; active temporary pauses remain effective.</summary>
    /// <example><code>control.Enable(MetricsActivity.Collection);</code></example>
    void Enable(MetricsActivity activities = MetricsActivity.All);

    /// <summary>Disables selected activities for the current process.</summary>
    /// <example><code>control.Disable();</code></example>
    void Disable(MetricsActivity activities = MetricsActivity.All);

    /// <summary>Pauses selected activities until disposal; already admitted work may finish.</summary>
    /// <example><code>using (control.Suspend()) { PerformCriticalWork(); }</code></example>
    IDisposable Suspend(MetricsActivity activities = MetricsActivity.All);

    /// <summary>Pauses activities and waits for their admitted background work before returning.</summary>
    /// <example><code>using var pause = await control.SuspendAsync(cancellationToken: token);</code></example>
    ValueTask<IDisposable> SuspendAsync(MetricsActivity activities = MetricsActivity.All, CancellationToken cancellationToken = default);

    /// <summary>Admits one background operation, or returns null while that activity is paused.</summary>
    /// <example><code>using var operation = control.TryBeginOperation(MetricsActivity.Storage);</code></example>
    IDisposable TryBeginOperation(MetricsActivity activity);

    /// <summary>Invalidates in-flight duration starts after a confirmed measurement reset.</summary>
    /// <example><code>control.AdvanceCollectionVersion();</code></example>
    void AdvanceCollectionVersion();

    /// <summary>Tests whether a chart interval overlaps a collection pause.</summary>
    /// <example><code>var paused = control.WasCollectionPaused(start, end);</code></example>
    bool WasCollectionPaused(DateTimeOffset from, DateTimeOffset to);
}

/// <summary>Shares atomic runtime flags and nested pause scopes across all metrics participants.</summary>
/// <example><code>services.AddMetrics(o => o.Enabled());</code></example>
public sealed class MetricsControl : IMetricsControl
{
    private readonly object gate = new();
    private readonly TimeProvider clock;
    private readonly List<(DateTimeOffset From, DateTimeOffset To)> pauses = [];
    private readonly long startedTimestamp;
    private long pausedTimestamp;
    private TimeSpan pausedDuration;
    private DateTimeOffset? pausedSince;
    private readonly bool startupCollection;
    private readonly bool startupStorage;
    private bool? localCollection;
    private bool? localStorage;
    private bool? globalCollection;
    private bool? globalStorage;
    private int collectionSuspensions;
    private int storageSuspensions;
    private int collectionOperations;
    private int storageOperations;
    private TaskCompletionSource collectionIdle = Completed();
    private TaskCompletionSource storageIdle = Completed();
    private MetricsControlState state;

    /// <summary>Initializes runtime flags from startup settings; subsequent changes are process-local.</summary>
    /// <example><code>var control = new MetricsControl(new(), new());</code></example>
    public MetricsControl(MetricsOptions metrics, MetricsStorageOptions storage, TimeProvider timeProvider = null)
    {
        this.clock = timeProvider ?? TimeProvider.System;
        this.startedTimestamp = this.clock.GetTimestamp();
        this.pausedTimestamp = this.startedTimestamp;
        this.startupCollection = metrics.Enabled;
        this.startupStorage = storage.Enabled;
        this.state = new(metrics.Enabled, storage.Enabled, 0, 0, 0)
        {
            CollectionChangedAtUtc = this.clock.GetUtcNow(),
            StorageChangedAtUtc = this.clock.GetUtcNow()
        };
        if (!metrics.Enabled) this.pausedSince = this.clock.GetUtcNow();
    }

    /// <inheritdoc />
    public bool IsCollectionEnabled => this.GetState().CollectionEnabled;

    /// <inheritdoc />
    public bool IsStorageEnabled => this.GetState().StorageEnabled;

    /// <inheritdoc />
    public TimeSpan CollectionElapsed
    {
        get
        {
            lock (this.gate)
            {
                var until = this.state.CollectionEnabled ? this.clock.GetTimestamp() : this.pausedTimestamp;
                var elapsed = this.clock.GetElapsedTime(this.startedTimestamp, until) - this.pausedDuration;
                return elapsed > TimeSpan.Zero ? elapsed : TimeSpan.Zero;
            }
        }
    }

    /// <inheritdoc />
    public MetricsControlState GetState() => Volatile.Read(ref this.state);

    /// <inheritdoc />
    public void Enable(MetricsActivity activities = MetricsActivity.All) => this.Set(activities, true);

    /// <inheritdoc />
    public void Disable(MetricsActivity activities = MetricsActivity.All) => this.Set(activities, false);

    /// <inheritdoc />
    public IDisposable Suspend(MetricsActivity activities = MetricsActivity.All)
    {
        Validate(activities);
        lock (this.gate)
        {
            if ((activities & MetricsActivity.Collection) != 0) this.collectionSuspensions++;
            if ((activities & MetricsActivity.Storage) != 0) this.storageSuspensions++;
            this.Publish();
        }

        return new Lease(() =>
        {
            lock (this.gate)
            {
                if ((activities & MetricsActivity.Collection) != 0) this.collectionSuspensions--;
                if ((activities & MetricsActivity.Storage) != 0) this.storageSuspensions--;
                this.Publish();
            }
        });
    }

    /// <inheritdoc />
    public async ValueTask<IDisposable> SuspendAsync(MetricsActivity activities = MetricsActivity.All, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var lease = this.Suspend(activities);
        try
        {
            Task[] pending;
            lock (this.gate)
            {
                pending = [.. ((activities & MetricsActivity.Collection) != 0 ? new[] { this.collectionIdle.Task } : []),
                    .. ((activities & MetricsActivity.Storage) != 0 ? new[] { this.storageIdle.Task } : [])];
            }

            await Task.WhenAll(pending).WaitAsync(cancellationToken).ConfigureAwait(false);
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    /// <inheritdoc />
    public IDisposable TryBeginOperation(MetricsActivity activity)
    {
        if (activity is not (MetricsActivity.Collection or MetricsActivity.Storage)) throw new ArgumentOutOfRangeException(nameof(activity));
        lock (this.gate)
        {
            if (activity == MetricsActivity.Collection)
            {
                if (!this.state.CollectionEnabled) return null;
                if (this.collectionOperations++ == 0) this.collectionIdle = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            else
            {
                if (!this.state.StorageEnabled) return null;
                if (this.storageOperations++ == 0) this.storageIdle = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        return new Lease(() =>
        {
            lock (this.gate)
            {
                if (activity == MetricsActivity.Collection) { if (--this.collectionOperations == 0) this.collectionIdle.TrySetResult(); }
                else if (--this.storageOperations == 0) this.storageIdle.TrySetResult();
            }
        });
    }

    /// <inheritdoc />
    public void AdvanceCollectionVersion()
    {
        lock (this.gate) Volatile.Write(ref this.state, this.state with { CollectionVersion = checked(this.state.CollectionVersion + 1), CollectionChangedAtUtc = this.clock.GetUtcNow() });
    }

    /// <inheritdoc />
    public bool WasCollectionPaused(DateTimeOffset from, DateTimeOffset to)
    {
        lock (this.gate)
        {
            return this.pausedSince is { } start && start < to
                || this.pauses.Any(pause => pause.From < to && pause.To > from);
        }
    }

    /// <summary>Applies an ad hoc Broadcast override without changing local code overrides or scopes.</summary>
    /// <example><code>control.ApplyGlobal(MetricsActivity.Collection, true);</code></example>
    public void ApplyGlobal(MetricsActivity activities, bool enabled)
    {
        Validate(activities);
        lock (this.gate)
        {
            if ((activities & MetricsActivity.Collection) != 0) this.globalCollection = enabled;
            if ((activities & MetricsActivity.Storage) != 0) this.globalStorage = enabled;
            this.Publish();
        }
    }

    private void Set(MetricsActivity activities, bool enabled)
    {
        Validate(activities);
        lock (this.gate)
        {
            if ((activities & MetricsActivity.Collection) != 0) this.localCollection = enabled;
            if ((activities & MetricsActivity.Storage) != 0) this.localStorage = enabled;
            this.Publish();
        }
    }

    private void Publish()
    {
        var collection = this.collectionSuspensions == 0 && this.localCollection is not false && this.globalCollection is not false && (this.globalCollection ?? this.localCollection ?? this.startupCollection);
        var storage = this.storageSuspensions == 0 && this.localStorage is not false && this.globalStorage is not false && (this.globalStorage ?? this.localStorage ?? this.startupStorage);
        var changed = collection != this.state.CollectionEnabled;
        var now = this.clock.GetUtcNow();
        if (changed && !collection) { this.pausedSince = now; this.pausedTimestamp = this.clock.GetTimestamp(); }

        if (changed && collection && this.pausedSince is { } start)
        {
            this.pausedDuration += this.clock.GetElapsedTime(this.pausedTimestamp);
            this.pauses.Add((start, now));
            this.pausedSince = null;
            this.pauses.RemoveAll(pause => pause.To < now.AddMinutes(-30));
            if (this.pauses.Count > 1024)
            {
                this.pauses[1] = (this.pauses[0].From, this.pauses[1].To);
                this.pauses.RemoveAt(0);
            }
        }

        Volatile.Write(ref this.state, new(collection, storage, this.collectionSuspensions, this.storageSuspensions, this.state.CollectionVersion + (changed ? 1 : 0))
        {
            CollectionChangedAtUtc = changed ? now : this.state.CollectionChangedAtUtc,
            StorageChangedAtUtc = storage != this.state.StorageEnabled ? now : this.state.StorageChangedAtUtc,
            StorageVersion = this.state.StorageVersion + (storage != this.state.StorageEnabled ? 1 : 0),
            GlobalCollection = this.globalCollection,
            GlobalStorage = this.globalStorage,
            LocalCollectionDisabled = this.localCollection is false,
            LocalStorageDisabled = this.localStorage is false
        });
    }

    private static void Validate(MetricsActivity activities)
    {
        if ((activities & ~MetricsActivity.All) != 0) throw new ArgumentOutOfRangeException(nameof(activities));
    }

    private static TaskCompletionSource Completed()
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        result.SetResult();
        return result;
    }

    private sealed class Lease(Action release) : IDisposable
    {
        private Action release = release;

        public void Dispose() => Interlocked.Exchange(ref this.release, null)?.Invoke();
    }
}
