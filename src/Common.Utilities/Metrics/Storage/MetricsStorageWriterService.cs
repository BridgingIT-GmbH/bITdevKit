// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Hosting;

/// <summary>Runs bounded metrics storage writer work without a Jobs dependency.</summary>
/// <example><code>services.AddMetricsStorage();</code></example>
public sealed class MetricsStorageWriterService(MetricsStorageCoordinator coordinator, MetricsStorageOptions options, IHostApplicationLifetime lifetime, TimeProvider timeProvider = null)
    : BackgroundWorkerService(new() { Interval = options.FlushInterval, StartupDelay = TimeSpan.Zero, StopTimeout = options.ShutdownTimeout }, lifetime, timeProvider)
{
    /// <inheritdoc />
    protected override bool IsEnabled => true;

    /// <inheritdoc />
    protected override async Task ExecuteIterationAsync(CancellationToken cancellationToken)
    {
        await coordinator.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Captures final completed observations and drains within the configured shutdown deadline.</summary>
    /// <example><code>await worker.StopAsync(token);</code></example>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.ShutdownTimeout);
        try
        {
            await base.StopAsync(timeout.Token).ConfigureAwait(false);
            await coordinator.CaptureAsync(timeout.Token, force: true).ConfigureAwait(false);
            await coordinator.FlushAsync(timeout.Token, force: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        finally { coordinator.ReportShutdownLoss(); }
    }
}
