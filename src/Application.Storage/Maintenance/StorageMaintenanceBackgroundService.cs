// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Storage;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

/// <summary>Maps a storage feature's maintenance settings to its hosted worker.</summary>
/// <example><code>services.AddDocumentStorage().WithMaintenanceService(o =&gt; o.SweepInterval(TimeSpan.FromMinutes(30)));</code></example>
public abstract class StorageMaintenanceBackgroundService : BackgroundWorkerService
{
    private readonly bool enabled;

    /// <summary>Initializes a hosted maintenance worker for one storage feature.</summary>
    /// <example><code>services.AddBlobStorage().WithMaintenanceService(o =&gt; o.AutomaticSweeps(false));</code></example>
    protected StorageMaintenanceBackgroundService(
        StorageMaintenanceServiceOptions options,
        bool storageEnabled,
        IServiceScopeFactory scopeFactory,
        IHostApplicationLifetime applicationLifetime,
        ILogger logger,
        TimeProvider timeProvider)
        : base(CreateWorkerOptions(options), applicationLifetime, scopeFactory, logger, timeProvider)
    {
        this.enabled = storageEnabled && options.IsEnabled;
        this.RetentionOptions = options.GetRetentionOptions();
    }

    /// <summary>Gets the limits for provider-native retention sweeps.</summary>
    /// <example><code>var maximumBatches = this.RetentionOptions.MaxBatchesPerStore;</code></example>
    protected StorageRetentionOptions RetentionOptions { get; }

    /// <inheritdoc />
    protected override bool IsEnabled => this.enabled;

    private static BackgroundWorkerServiceOptions CreateWorkerOptions(StorageMaintenanceServiceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var retention = options.GetRetentionOptions();
        return new()
        {
            Schedule = retention.Enabled ? BackgroundWorkerSchedule.Periodic : BackgroundWorkerSchedule.None,
            QueueCapacity = options.QueueCapacity,
            WorkHistoryCapacity = options.WorkHistoryCapacity,
            AutomaticWorkOptions = options.AutomaticSweepWorkOptions,
            StartupDelay = retention.StartupDelay,
            Interval = retention.SweepInterval,
            StopTimeout = retention.StopTimeout
        };
    }
}
