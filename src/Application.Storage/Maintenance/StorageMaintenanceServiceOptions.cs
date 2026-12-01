// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Storage;

/// <summary>Contains the worker and sweep options for one storage feature.</summary>
/// <example><code>services.AddBlobStorage().WithMaintenanceService(o =&gt; o.QueueCapacity(64));</code></example>
public sealed class StorageMaintenanceServiceOptions
{
    private readonly StorageRetentionOptions retention = new();

    /// <summary>Gets or sets whether the maintenance worker runs.</summary>
    /// <example><code>options.IsEnabled = true;</code></example>
    public bool IsEnabled { get; set; } = true;

    /// <summary>Gets or sets the maximum number of waiting requests.</summary>
    /// <example><code>options.QueueCapacity = 32;</code></example>
    public int QueueCapacity { get; set; } = 32;

    /// <summary>Gets or sets the number of completed requests retained for inspection.</summary>
    /// <example><code>options.WorkHistoryCapacity = 64;</code></example>
    public int WorkHistoryCapacity { get; set; } = 64;

    /// <summary>Gets or sets optional deadlines for automatic sweep requests.</summary>
    /// <example><code>options.AutomaticSweepWorkOptions = new() { MaxQueueAge = TimeSpan.FromMinutes(10) };</code></example>
    public BackgroundWorkOptions AutomaticSweepWorkOptions { get; set; }

    internal StorageRetentionOptions GetRetentionOptions() => this.retention;
}
