// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

using Microsoft.Extensions.Hosting;
using DevKitMetrics = BridgingIT.DevKit.Common.Metrics;

/// <summary>Dispatches independent monitoring reads on the Metrics scheduler cadence.</summary>
/// <example><code>services.AddSqlServerDbContext&lt;CatalogDbContext&gt;(connectionString).WithDatabaseMetrics();</code></example>
public sealed class DatabaseMetricsCollectionService : BackgroundWorkerService
{
    private readonly DatabaseMetricsCollectionCoordinator coordinator;
    private readonly Dictionary<string, Task> running = [];
    private readonly CancellationTokenSource stopping;
    private readonly TimeSpan shutdownTimeout;
    private readonly ILogger<DatabaseMetricsCollectionService> logger;

    /// <summary>Starts the cached gauge subscriptions and uses the storage capture clock for scheduling.</summary>
    /// <example><code>var worker = services.GetRequiredService&lt;DatabaseMetricsCollectionService&gt;();</code></example>
    public DatabaseMetricsCollectionService(DatabaseMetricsCollectionCoordinator coordinator, DatabaseMetricsPublisher publisher,
        MetricsStorageOptions options, IHostApplicationLifetime lifetime, TimeProvider clock, ILogger<DatabaseMetricsCollectionService> logger)
        : base(new() { Interval = options.CaptureInterval, StartupDelay = TimeSpan.Zero, StopTimeout = options.ShutdownTimeout },
            lifetime, null, logger, clock)
    {
        this.coordinator = coordinator;
        this.shutdownTimeout = options.ShutdownTimeout;
        this.logger = logger;
        this.stopping = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
    }

    /// <inheritdoc />
    protected override Task ExecuteIterationAsync(CancellationToken cancellationToken)
    {
        foreach (var id in this.coordinator.GetResources())
        {
            if (cancellationToken.IsCancellationRequested || this.stopping.IsCancellationRequested) break;
            if (this.running.TryGetValue(id, out var previous) && !previous.IsCompleted) continue;
            this.running[id] = this.ReadAsync(id, this.stopping.Token);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(this.shutdownTimeout, this.TimeProvider);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        var cancellation = this.stopping.CancelAsync();
        await base.StopAsync(stop.Token).ConfigureAwait(false);
        if (stop.IsCancellationRequested) return;
        try
        {
            await Task.WhenAll(this.running.Values.Append(cancellation)).WaitAsync(stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        if (!this.stopping.IsCancellationRequested) this.stopping.Cancel();
        this.stopping.Dispose();
        base.Dispose();
    }

    private async Task ReadAsync(string id, CancellationToken cancellationToken)
    {
        try
        {
            await this.coordinator.CollectAsync(id, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            this.logger.LogWarning("[{LogKey}] database metrics iteration failed for {ResourceId}", DevKitMetrics.LogKey, id);
        }
    }
}
