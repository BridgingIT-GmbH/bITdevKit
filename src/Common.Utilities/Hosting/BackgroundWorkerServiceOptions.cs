// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Configures automatic work, on-demand admission, and shutdown for a hosted worker.</summary>
/// <example><code>var options = BackgroundWorkerServiceOptions.Combined(TimeSpan.FromHours(1), 32);</code></example>
public sealed class BackgroundWorkerServiceOptions
{
    // The .NET timer uses uint.MaxValue to represent an infinite delay.
    private static readonly TimeSpan MaximumTimerDuration = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    /// <summary>Gets or sets the automatic schedule.</summary>
    /// <example><code>options.Schedule = BackgroundWorkerSchedule.StartupOnly;</code></example>
    public BackgroundWorkerSchedule Schedule { get; set; } = BackgroundWorkerSchedule.Periodic;

    /// <summary>Gets or sets the delay after application startup before the first automatic invocation.</summary>
    /// <example><code>options.StartupDelay = TimeSpan.FromSeconds(15);</code></example>
    public TimeSpan StartupDelay { get; set; }

    /// <summary>Gets or sets the fixed delay between completed periodic invocations.</summary>
    /// <example><code>options.Interval = TimeSpan.FromHours(1);</code></example>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Gets or sets the delay before an opted-in startup retry.</summary>
    /// <example><code>options.StartupRetryDelay = TimeSpan.FromSeconds(15);</code></example>
    public TimeSpan? StartupRetryDelay { get; set; }

    /// <summary>Gets or sets the maximum time to wait for graceful shutdown.</summary>
    /// <example><code>options.StopTimeout = TimeSpan.FromSeconds(10);</code></example>
    public TimeSpan StopTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets or sets the number of waiting slots. A null value selects direct execution.</summary>
    /// <example><code>options.QueueCapacity = 32;</code></example>
    public int? QueueCapacity { get; set; }

    /// <summary>Gets or sets the number of terminal work records to retain locally.</summary>
    /// <example><code>options.WorkHistoryCapacity = 64;</code></example>
    public int WorkHistoryCapacity { get; set; } = 64;

    /// <summary>Gets or sets the work controls applied to each automatic invocation.</summary>
    /// <example><code>options.AutomaticWorkOptions = new() { ExecutionTimeout = TimeSpan.FromMinutes(5) };</code></example>
    public BackgroundWorkOptions AutomaticWorkOptions { get; set; }

    /// <summary>Creates a startup-only schedule with optional on-demand capacity.</summary>
    /// <example><code>var options = BackgroundWorkerServiceOptions.StartupOnly(queueCapacity: 32);</code></example>
    public static BackgroundWorkerServiceOptions StartupOnly(int? queueCapacity = null) =>
        new() { Schedule = BackgroundWorkerSchedule.StartupOnly, QueueCapacity = queueCapacity };

    /// <summary>Creates a direct periodic schedule.</summary>
    /// <example><code>var options = BackgroundWorkerServiceOptions.Periodic(TimeSpan.FromMinutes(5));</code></example>
    public static BackgroundWorkerServiceOptions Periodic(TimeSpan interval) => new() { Interval = interval };

    /// <summary>Creates a worker that waits for explicit submissions.</summary>
    /// <example><code>var options = BackgroundWorkerServiceOptions.QueueOnly(32);</code></example>
    public static BackgroundWorkerServiceOptions QueueOnly(int queueCapacity) =>
        new() { Schedule = BackgroundWorkerSchedule.None, QueueCapacity = queueCapacity };

    /// <summary>Creates a periodic schedule whose work shares the explicit submission queue.</summary>
    /// <example><code>var options = BackgroundWorkerServiceOptions.Combined(TimeSpan.FromHours(1), 32);</code></example>
    public static BackgroundWorkerServiceOptions Combined(TimeSpan interval, int queueCapacity) =>
        new() { Interval = interval, QueueCapacity = queueCapacity };

    internal BackgroundWorkerServiceOptions Snapshot()
    {
        if (!Enum.IsDefined(this.Schedule))
        {
            throw new ArgumentOutOfRangeException(nameof(this.Schedule));
        }

        if (this.Schedule != BackgroundWorkerSchedule.None)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(this.StartupDelay, TimeSpan.Zero, nameof(this.StartupDelay));
            ValidateTimerDuration(this.StartupDelay, nameof(this.StartupDelay));
        }

        if (this.Schedule == BackgroundWorkerSchedule.Periodic)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(this.Interval, TimeSpan.Zero, nameof(this.Interval));
            ValidateTimerDuration(this.Interval, nameof(this.Interval));
        }

        if (this.Schedule == BackgroundWorkerSchedule.StartupOnly && this.StartupRetryDelay is { } retryDelay)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(retryDelay, TimeSpan.Zero, nameof(this.StartupRetryDelay));
            ValidateTimerDuration(retryDelay, nameof(this.StartupRetryDelay));
        }

        if (this.QueueCapacity is { } capacity)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity, nameof(this.QueueCapacity));
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(this.StopTimeout, TimeSpan.Zero, nameof(this.StopTimeout));
        ValidateTimerDuration(this.StopTimeout, nameof(this.StopTimeout));
        ArgumentOutOfRangeException.ThrowIfNegative(this.WorkHistoryCapacity);
        this.AutomaticWorkOptions?.Validate();
        return (BackgroundWorkerServiceOptions)this.MemberwiseClone();
    }

    internal static void ValidateTimerDuration(TimeSpan duration, string paramName) =>
        ArgumentOutOfRangeException.ThrowIfGreaterThan(duration, MaximumTimerDuration, paramName);
}
