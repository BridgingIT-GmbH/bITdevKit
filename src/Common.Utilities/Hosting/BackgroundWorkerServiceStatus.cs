// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Diagnostics.HealthChecks;

/// <summary>Describes the hosted worker lifecycle independently of any work result.</summary>
/// <example><code>var finished = worker.GetStatus().Lifecycle == BackgroundWorkerLifecycle.Completed;</code></example>
public enum BackgroundWorkerLifecycle
{
    /// <summary>The host has not started the worker.</summary>
    NotStarted,

    /// <summary>The worker is waiting for application startup.</summary>
    Starting,

    /// <summary>The worker can execute work, including while idle.</summary>
    Running,

    /// <summary>The worker has closed admission and is stopping.</summary>
    Stopping,

    /// <summary>The worker shut down normally.</summary>
    Stopped,

    /// <summary>The worker is disabled by configuration.</summary>
    Disabled,

    /// <summary>A direct startup-only worker finished its procedure.</summary>
    Completed,

    /// <summary>A worker loop faulted or exited unexpectedly.</summary>
    Faulted,
}

/// <summary>Captures the current lifecycle, queue, and latest executed work outcome.</summary>
/// <param name="ServiceType">The concrete hosted worker type.</param>
/// <param name="Lifecycle">The current hosted lifecycle.</param>
/// <param name="IsRunning">Whether the worker is available to run work.</param>
/// <param name="Health">The worker health, or null for an intentionally inactive worker.</param>
/// <param name="Schedule">The configured automatic schedule.</param>
/// <param name="StartupWorkCompleted">Whether a startup-only producer has finished.</param>
/// <param name="QueueEnabled">Whether the worker has a FIFO.</param>
/// <param name="QueueDepth">The number of occupied waiting slots, or null for a direct worker.</param>
/// <param name="QueueCapacity">The configured waiting slots, or null for a direct worker.</param>
/// <param name="ActiveWorkCount">Zero while idle or one during execution.</param>
/// <param name="ActiveWorkStartedAt">The start time of the active invocation, if any.</param>
/// <param name="LastWorkFinishedAt">The completion time of the last executed invocation.</param>
/// <param name="LastWorkDuration">The elapsed duration of the last executed invocation.</param>
/// <param name="LastWorkOutcome">The terminal outcome of the last executed invocation.</param>
/// <example><code>var queueDepth = worker.GetStatus().QueueDepth;</code></example>
public sealed record BackgroundWorkerServiceStatus(
    Type ServiceType,
    BackgroundWorkerLifecycle Lifecycle,
    bool IsRunning,
    HealthStatus? Health,
    BackgroundWorkerSchedule Schedule,
    bool StartupWorkCompleted,
    bool QueueEnabled,
    int? QueueDepth,
    int? QueueCapacity,
    int ActiveWorkCount,
    DateTimeOffset? ActiveWorkStartedAt,
    DateTimeOffset? LastWorkFinishedAt,
    TimeSpan? LastWorkDuration,
    BackgroundWorkOutcome? LastWorkOutcome);
