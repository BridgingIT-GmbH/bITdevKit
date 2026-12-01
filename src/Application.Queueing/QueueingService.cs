namespace BridgingIT.DevKit.Application.Queueing;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>Applies queue subscriptions after host startup and owns the broker until shutdown.</summary>
/// <example><code>services.AddQueueing();</code></example>
public class QueueingService : BackgroundWorkerService
{
    private readonly ILogger logger;
    private readonly QueueingOptions options;
    private readonly QueueingRegistrationStore registrationStore;
    private readonly IServiceProvider serviceProvider;

    /// <summary>Initializes a new queueing hosted service.</summary>
    /// <example><code>var worker = new QueueingService(loggers, lifetime, services, registrations, options);</code></example>
    public QueueingService(
        ILoggerFactory loggerFactory,
        IHostApplicationLifetime applicationLifetime,
        IServiceProvider serviceProvider,
        QueueingRegistrationStore registrationStore,
        QueueingOptions options)
        : base(new()
        {
            Schedule = BackgroundWorkerSchedule.StartupOnly,
            StartupDelay = TimeSpan.FromTicks(Math.Max(0, options?.StartupDelay.Ticks ?? 0)),
        }, applicationLifetime, null, loggerFactory?.CreateLogger<QueueingService>())
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);
        ArgumentNullException.ThrowIfNull(registrationStore);
        this.serviceProvider = serviceProvider;
        this.registrationStore = registrationStore;
        this.logger = loggerFactory?.CreateLogger<QueueingService>() ?? NullLogger<QueueingService>.Instance;
        this.options = options ?? new QueueingOptions();
    }

    /// <inheritdoc />
    /// <example><code>var description = worker.Description;</code></example>
    public override string Description => "Applies queue subscriptions and runs the configured broker processor.";

    /// <inheritdoc />
    protected override bool IsEnabled => this.options.Enabled;

    /// <inheritdoc />
    protected override bool PropagateWorkerFault => false;

    /// <inheritdoc />
    protected override async Task ExecuteIterationAsync(CancellationToken cancellationToken)
    {
        await using var scope = this.serviceProvider.CreateAsyncScope();
        var broker = scope.ServiceProvider.GetService<IQueueBrokerRuntime>();
        if (broker is null)
        {
            this.logger.LogWarning("[{LogKey}] queueing service not started because no broker is registered", Constants.LogKey);
            return;
        }

        try
        {
            foreach (var subscription in this.registrationStore.Subscriptions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await broker.Subscribe(subscription.MessageType, subscription.HandlerType).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var processor = scope.ServiceProvider.GetService<IQueueBrokerBackgroundProcessor>();
            this.logger.LogInformation("[{LogKey}] queueing service started (broker={QueueBroker}, subscriptions={SubscriptionCount})",
                Constants.LogKey, broker.GetType().Name, this.registrationStore.Subscriptions.Count);

            if (processor is not null)
            {
                await processor.RunAsync(cancellationToken).ConfigureAwait(false);
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await broker.Unsubscribe().ConfigureAwait(false);
        }
    }
}
