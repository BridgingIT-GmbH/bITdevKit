// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Describes a verified collector or writer. Missing evidence is represented separately by query coverage.</summary>
/// <example><code>var expired = group.State == MetricsHealthState.Stale;</code></example>
public enum MetricsHealthState
{
    /// <summary>The current attempt succeeded within the expected interval.</summary>
    Healthy,

    /// <summary>Waiting for the first usable observation or a rate baseline.</summary>
    WarmingUp,

    /// <summary>A read failed, data was lost or delivery is delayed.</summary>
    Degraded,

    /// <summary>The last usable observation exceeded its deadline.</summary>
    Stale,

    /// <summary>Controls intentionally suspend the work.</summary>
    Paused,

    /// <summary>There is no active owner.</summary>
    Inactive,

    /// <summary>No supported measurement or usable provider is available.</summary>
    Unavailable
}

/// <summary>Identifies one schedule in a collector. The containing report identifies the producing run.</summary>
/// <example><code>var key = new MetricsGroupKey("database", "sizes", resourceId);</code></example>
public sealed record MetricsGroupKey(string Collector, string Group, string ResourceId = null);

/// <summary>Correlates completion with the exact attempt admitted by the registry.</summary>
/// <example><code>var attempt = registry.BeginAttempt(key);</code></example>
public sealed record MetricsHealthAttempt(MetricsGroupKey Key, long Sequence);

/// <summary>Describes a schedule and its latest outcome. Previous observations retain their original times during warmup.</summary>
/// <example><code>var observed = group.LastSuccessAtUtc;</code></example>
public sealed record MetricsGroupHealth(MetricsGroupKey Key, string Label, TimeSpan Interval, DateTimeOffset EligibleAtUtc,
    DateTimeOffset? LastAttemptAtUtc, DateTimeOffset? LastSuccessAtUtc, DateTimeOffset? NextDueAtUtc,
    MetricsHealthState State, string Reason);

/// <summary>Tracks a feature's recording activity independently of its business outcomes.</summary>
/// <example><code>var recovered = recording.Failure is null &amp;&amp; recording.FailureCount > 0;</code></example>
public sealed record MetricsRecordingHealth(string Feature, DateTimeOffset? LastSuccessAtUtc, long FailureCount,
    DateTimeOffset? LastFailureAtUtc, string LastFailureReason, string Failure);

/// <summary>Captures the writer status and the interval applicable at the time of the report.</summary>
/// <example><code>var pending = writer.Status.Pending;</code></example>
public sealed record MetricsWriterHealth(MetricsStorageStatus Status, TimeSpan FlushInterval);

/// <summary>Contains one detached run or shared-resource report. A report never contains the lease token.</summary>
/// <example><code>var groups = registry.Snapshot().Groups;</code></example>
public sealed record MetricsHealthReport(string NodeId, Guid RunId, long Generation, string ResourceId, long Fence,
    DateTimeOffset ReportedAtUtc, TimeSpan RenewalInterval, TimeSpan CaptureInterval, TimeSpan FlushInterval, int StaleIntervalMultiplier,
    bool CollectionEnabled, bool StorageEnabled, long CollectionVersion, long StorageVersion,
    IReadOnlyList<MetricsGroupHealth> Groups, IReadOnlyList<MetricsRecordingHealth> Recordings, MetricsWriterHealth Writer = null);
