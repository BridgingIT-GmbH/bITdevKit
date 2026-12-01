// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Storage;

/// <summary>Configures the hosted maintenance worker for a storage feature.</summary>
/// <example><code>services.AddBlobStorage().WithMaintenanceService(o =&gt; o.SweepInterval(TimeSpan.FromMinutes(30)).QueueCapacity(64));</code></example>
public sealed class StorageMaintenanceServiceOptionsBuilder
{
    private readonly StorageMaintenanceServiceOptions options;

    internal StorageMaintenanceServiceOptionsBuilder(StorageMaintenanceServiceOptions options) => this.options = options;

    /// <summary>Enables or disables the maintenance worker.</summary>
    /// <example><code>builder.Enabled(false);</code></example>
    public StorageMaintenanceServiceOptionsBuilder Enabled(bool enabled)
    {
        this.options.IsEnabled = enabled;
        return this;
    }

    /// <summary>Sets whether the worker submits periodic sweeps.</summary>
    /// <example><code>builder.AutomaticSweeps(false);</code></example>
    public StorageMaintenanceServiceOptionsBuilder AutomaticSweeps(bool enabled)
    {
        this.options.GetRetentionOptions().Enabled = enabled;
        return this;
    }

    /// <summary>Sets the maximum number of waiting requests.</summary>
    /// <example><code>builder.QueueCapacity(64);</code></example>
    public StorageMaintenanceServiceOptionsBuilder QueueCapacity(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        this.options.QueueCapacity = capacity;
        return this;
    }

    /// <summary>Sets the delay after application startup before the first automatic sweep.</summary>
    /// <example><code>builder.StartupDelay(TimeSpan.FromSeconds(15));</code></example>
    public StorageMaintenanceServiceOptionsBuilder StartupDelay(TimeSpan delay)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        this.options.GetRetentionOptions().StartupDelay = delay;
        return this;
    }

    /// <summary>Sets the delay between automatic sweeps.</summary>
    /// <example><code>builder.SweepInterval(TimeSpan.FromHours(1));</code></example>
    public StorageMaintenanceServiceOptionsBuilder SweepInterval(TimeSpan interval)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        this.options.GetRetentionOptions().SweepInterval = interval;
        return this;
    }

    /// <summary>Sets the maximum time the worker waits for graceful shutdown.</summary>
    /// <example><code>builder.StopTimeout(TimeSpan.FromSeconds(10));</code></example>
    public StorageMaintenanceServiceOptionsBuilder StopTimeout(TimeSpan timeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        this.options.GetRetentionOptions().StopTimeout = timeout;
        return this;
    }

    /// <summary>Sets the maximum number of expired records a provider processes in one batch.</summary>
    /// <example><code>builder.BatchSize(500);</code></example>
    public StorageMaintenanceServiceOptionsBuilder BatchSize(int size)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        this.options.GetRetentionOptions().BatchSize = size;
        return this;
    }

    /// <summary>Sets the maximum batches per store in one sweep.</summary>
    /// <example><code>builder.MaxBatchesPerStore(4);</code></example>
    public StorageMaintenanceServiceOptionsBuilder MaxBatchesPerStore(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        this.options.GetRetentionOptions().MaxBatchesPerStore = count;
        return this;
    }

    /// <summary>Sets the delay between provider-side sweep batches.</summary>
    /// <example><code>builder.BatchDelay(TimeSpan.FromMilliseconds(100));</code></example>
    public StorageMaintenanceServiceOptionsBuilder BatchDelay(TimeSpan delay)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        this.options.GetRetentionOptions().BatchDelay = delay;
        return this;
    }

    /// <summary>Sets the number of terminal requests retained for inspection. Use zero to disable history.</summary>
    /// <example><code>builder.WorkHistoryCapacity(32);</code></example>
    public StorageMaintenanceServiceOptionsBuilder WorkHistoryCapacity(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        this.options.WorkHistoryCapacity = capacity;
        return this;
    }

    /// <summary>Sets optional waiting and execution deadlines for automatic sweeps.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A configured deadline is zero or negative.</exception>
    /// <example><code>builder.AutomaticSweepWorkOptions(new() { ExecutionTimeout = TimeSpan.FromMinutes(2) });</code></example>
    public StorageMaintenanceServiceOptionsBuilder AutomaticSweepWorkOptions(BackgroundWorkOptions options)
    {
        options?.Validate();
        this.options.AutomaticSweepWorkOptions = options;
        return this;
    }
}
