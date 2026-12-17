// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Diagnostics;

/// <summary>Runs bounded metrics storage capture work without a Jobs dependency.</summary>
/// <param name="coordinator">The local capture and writer admission coordinator.</param>
/// <param name="options">The capture cadence and shutdown budget.</param>
/// <param name="lifetime">The host startup and stopping signals.</param>
/// <param name="timeProvider">The clock used for background scheduling.</param>
/// <param name="resources">The optional shared-resource lease renewer and shutdown releaser.</param>
/// <param name="logger">The optional sink for recoverable shutdown failures.</param>
/// <example><code>services.AddMetricsStorage();</code></example>
public sealed class MetricsStorageCaptureService(MetricsStorageCoordinator coordinator, MetricsStorageOptions options, IHostApplicationLifetime lifetime, TimeProvider timeProvider = null, MetricsResourceCoordinator resources = null, ILogger<MetricsStorageCaptureService> logger = null)
    : BackgroundWorkerService(new() { Interval = options.CaptureInterval, StartupDelay = TimeSpan.Zero, StopTimeout = options.ShutdownTimeout }, lifetime, null, logger, timeProvider)
{
    /// <summary>Stops capture and releases owned resources within the remaining shutdown budget.</summary>
    /// <example><code>await worker.StopAsync(stoppingToken);</code></example>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        try { await base.StopAsync(cancellationToken).ConfigureAwait(false); }
        finally
        {
            var remaining = options.ShutdownTimeout - Stopwatch.GetElapsedTime(started);
            if (resources is not null && remaining > TimeSpan.Zero && !cancellationToken.IsCancellationRequested)
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); stop.CancelAfter(remaining);
                try { await resources.ReleaseAsync(stop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
                {
                    logger?.LogWarning(exception, "[{LogKey}] resource release unavailable; leases expire automatically", Metrics.LogKey);
                }
            }
        }
    }

    /// <inheritdoc />
    protected override bool IsEnabled => true;

    /// <inheritdoc />
    protected override async Task ExecuteIterationAsync(CancellationToken cancellationToken)
    {
        if (resources is not null) await resources.RenewAsync(cancellationToken).ConfigureAwait(false);
        await coordinator.CaptureAsync(cancellationToken).ConfigureAwait(false);
    }
}
