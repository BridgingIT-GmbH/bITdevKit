// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Hosting;

/// <summary>Runs bounded metrics storage maintenance work without a Jobs dependency.</summary>
/// <example><code>services.AddMetricsStorage();</code></example>
public sealed class MetricsStorageMaintenanceService(MetricsStorageCoordinator coordinator, MetricsStorageOptions options, IHostApplicationLifetime lifetime, TimeProvider timeProvider = null)
    : BackgroundWorkerService(new() { Interval = options.SweepInterval, StartupDelay = options.SweepStartupDelay, StopTimeout = options.ShutdownTimeout }, lifetime, timeProvider)
{
    /// <inheritdoc />
    protected override bool IsEnabled => true;

    /// <inheritdoc />
    protected override async Task ExecuteIterationAsync(CancellationToken cancellationToken)
    {
        await RunMaintenanceAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RunMaintenanceAsync(CancellationToken cancellationToken)
    {
        while (await coordinator.SweepAsync(cancellationToken).ConfigureAwait(false))
            await Task.Delay(options.SweepContinuationDelay, this.TimeProvider, cancellationToken).ConfigureAwait(false);
    }
}
