// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Defines admission age and cooperative execution limits for one invocation.</summary>
/// <example><code>var limits = new BackgroundWorkOptions { ExecutionTimeout = TimeSpan.FromMinutes(2) };</code></example>
public sealed record BackgroundWorkOptions
{
    /// <summary>Gets the maximum time from admission to start, or null for unlimited queue age.</summary>
    /// <example><code>var limits = new BackgroundWorkOptions { MaxQueueAge = TimeSpan.FromMinutes(1) };</code></example>
    public TimeSpan? MaxQueueAge { get; init; }

    /// <summary>Gets the duration before execution cancellation is requested, or null for unlimited execution.</summary>
    /// <example><code>var limits = new BackgroundWorkOptions { ExecutionTimeout = TimeSpan.FromMinutes(2) };</code></example>
    public TimeSpan? ExecutionTimeout { get; init; }

    /// <summary>Checks that configured deadlines are positive and that the execution timeout fits a .NET timer.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A deadline is zero or negative, or the execution timeout exceeds the timer limit.</exception>
    /// <example><code>limits.Validate();</code></example>
    public void Validate()
    {
        if (this.MaxQueueAge is { } maxQueueAge)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxQueueAge, TimeSpan.Zero, nameof(this.MaxQueueAge));
        }

        if (this.ExecutionTimeout is { } executionTimeout)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(executionTimeout, TimeSpan.Zero, nameof(this.ExecutionTimeout));
            BackgroundWorkerServiceOptions.ValidateTimerDuration(executionTimeout, nameof(this.ExecutionTimeout));
        }
    }
}
