// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Identifies how an invocation entered the worker.</summary>
/// <example><code>var wasRequested = work.Trigger == BackgroundWorkTrigger.Explicit;</code></example>
public enum BackgroundWorkTrigger
{
    /// <summary>The worker ran a startup procedure.</summary>
    Startup,

    /// <summary>The worker ran its recurring iteration.</summary>
    Periodic,

    /// <summary>A caller submitted the invocation.</summary>
    Explicit,
}

/// <summary>Describes the current state of a single invocation.</summary>
/// <example><code>var waiting = work.State == BackgroundWorkState.Pending;</code></example>
public enum BackgroundWorkState
{
    /// <summary>The invocation is waiting in the FIFO.</summary>
    Pending,

    /// <summary>The invocation owns the execution slot.</summary>
    Running,

    /// <summary>The invocation has a terminal outcome.</summary>
    Completed,
}

/// <summary>Describes the terminal outcome of an invocation.</summary>
/// <example><code>var expired = work.Outcome == BackgroundWorkOutcome.Expired;</code></example>
public enum BackgroundWorkOutcome
{
    /// <summary>The handler reported success.</summary>
    Succeeded,

    /// <summary>The handler reported a successful result with partial work.</summary>
    Partial,

    /// <summary>The handler reported or threw a failure.</summary>
    Failed,

    /// <summary>The invocation was cancelled.</summary>
    Cancelled,

    /// <summary>The admitted invocation exceeded its waiting limit.</summary>
    Expired,

    /// <summary>The handler observed its execution deadline.</summary>
    TimedOut,
}

/// <summary>Identifies the first cancellation request recorded for work.</summary>
/// <example><code>var timedOut = work.CancellationReason == BackgroundWorkCancellationReason.ExecutionTimeout;</code></example>
public enum BackgroundWorkCancellationReason
{
    /// <summary>An operator or caller cancelled the work by ID.</summary>
    Requested,

    /// <summary>The worker closed admission for shutdown.</summary>
    Shutdown,

    /// <summary>The execution deadline requested cancellation.</summary>
    ExecutionTimeout,
}

/// <summary>Describes one invocation without retaining its payload, executor, or result.</summary>
/// <param name="RequestId">The process-local invocation ID.</param>
/// <param name="OperationName">The operation definition's stable name.</param>
/// <param name="Trigger">The source of the invocation.</param>
/// <param name="State">The current invocation state.</param>
/// <param name="AdmittedAt">The admission time, or null for direct work.</param>
/// <param name="StartedAt">The time the invocation started, if any.</param>
/// <param name="FinishedAt">The time the invocation reached a terminal state, if any.</param>
/// <param name="Outcome">The outcome once the invocation is terminal.</param>
/// <param name="CancellationReason">The first requested cancellation, if any.</param>
/// <example><code>var state = worker.GetWorkStatus(receipt.RequestId);</code></example>
public sealed record BackgroundWorkStatus(
    Guid RequestId,
    string OperationName,
    BackgroundWorkTrigger Trigger,
    BackgroundWorkState State,
    DateTimeOffset? AdmittedAt = null,
    DateTimeOffset? StartedAt = null,
    DateTimeOffset? FinishedAt = null,
    BackgroundWorkOutcome? Outcome = null,
    BackgroundWorkCancellationReason? CancellationReason = null)
{
    /// <summary>Gets the correlation identifier used by the operation and its lifecycle logs.</summary>
    /// <example><code>var correlationId = worker.GetWorkStatus(receipt.RequestId)?.CorrelationId;</code></example>
    public string CorrelationId { get; init; }
}

/// <summary>Captures the worker's waiting, running, and retained terminal metadata.</summary>
/// <param name="Pending">Admitted work still waiting to run.</param>
/// <param name="Active">The invocation currently running, if any.</param>
/// <param name="Recent">The bounded set of terminal work records.</param>
/// <example><code>var waiting = worker.GetWorkSnapshot().Pending;</code></example>
public sealed record BackgroundWorkSnapshot(
    IReadOnlyList<BackgroundWorkStatus> Pending,
    BackgroundWorkStatus Active,
    IReadOnlyList<BackgroundWorkStatus> Recent);
