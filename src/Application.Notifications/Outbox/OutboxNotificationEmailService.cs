namespace BridgingIT.DevKit.Application.Notifications;

using BridgingIT.DevKit.Common;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Publishes persisted notification email outbox entries on a periodic timer.</summary>
/// <example><code>var status = worker.GetStatus();</code></example>
public class OutboxNotificationEmailService : BackgroundWorkerService
{
    private readonly ILogger logger;
    private readonly IOutboxNotificationEmailWorker worker;
    private readonly OutboxNotificationEmailOptions options;

    /// <summary>Initializes the hosted notification email outbox poller.</summary>
    /// <example><code>var worker = new OutboxNotificationEmailService(loggers, outbox, lifetime);</code></example>
    public OutboxNotificationEmailService(
        ILoggerFactory loggerFactory,
        IOutboxNotificationEmailWorker worker,
        IHostApplicationLifetime applicationLifetime,
        OutboxNotificationEmailOptions options = null)
        : base(new()
        {
            StartupDelay = TimeSpan.FromTicks(Math.Max(0, (options ??= new()).StartupDelay.Ticks)),
            Interval = options.ProcessingInterval,
        }, applicationLifetime, null, loggerFactory?.CreateLogger<OutboxNotificationEmailService>())
    {
        ArgumentNullException.ThrowIfNull(worker);
        this.worker = worker;
        this.options = options;
        this.logger = loggerFactory?.CreateLogger<OutboxNotificationEmailService>() ?? NullLogger<OutboxNotificationEmailService>.Instance;
    }

    /// <inheritdoc />
    /// <example><code>var description = worker.Description;</code></example>
    public override string Description => "Publishes persisted notification email outbox entries in batches.";

    /// <inheritdoc />
    protected override bool IsEnabled => this.options.Enabled;

    /// <inheritdoc />
    protected override bool PropagateWorkerFault => false;

    /// <inheritdoc />
    protected override string AutomaticOperationName => "notification-email-outbox-poll";

    /// <inheritdoc />
    protected override string PeriodicStartupOperationName =>
        this.options.PurgeOnStartup || this.options.PurgeProcessedOnStartup ? "purge-notification-email-outbox" : null;

    /// <inheritdoc />
    protected override Task ExecutePeriodicStartupAsync(CancellationToken cancellationToken)
    {
        if (this.options.PurgeOnStartup)
        {
            return this.worker.PurgeAsync(false, cancellationToken);
        }

        return this.options.PurgeProcessedOnStartup ? this.worker.PurgeAsync(true, cancellationToken) : Task.CompletedTask;
    }

    /// <inheritdoc />
    protected override Task WaitForPeriodicIterationAsync(bool first, CancellationToken cancellationToken) =>
        this.WaitForPeriodicTickAsync(cancellationToken);

    /// <inheritdoc />
    protected override async Task ExecuteIterationAsync(CancellationToken cancellationToken)
    {
        var jitter = this.options.ProcessingJitter > TimeSpan.Zero
            ? TimeSpan.FromMilliseconds(Random.Shared.Next(0, (int)this.options.ProcessingJitter.TotalMilliseconds))
            : TimeSpan.Zero;
        var delay = this.options.ProcessingDelay + jitter;
        if (delay > TimeSpan.Zero)
        {
            await this.DelayAutomaticWorkAsync(delay, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await this.worker.ProcessAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            this.logger.LogError(exception, "[{LogKey}] notification email outbox poll failed", Constants.LogKey);
            this.ReportIterationOutcome(Result.Failure(new Error("The notification email outbox poll failed.")));
        }
    }
}
