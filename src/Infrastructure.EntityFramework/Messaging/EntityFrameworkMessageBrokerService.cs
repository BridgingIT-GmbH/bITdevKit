// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework.Messaging;

using Microsoft.Extensions.Hosting;

/// <summary>Polls persisted broker messages for the Entity Framework transport.</summary>
/// <example><code>services.AddMessaging().WithEntityFrameworkBroker&lt;AppDbContext&gt;();</code></example>
public class EntityFrameworkMessageBrokerService : BackgroundWorkerService
{
    private readonly ILogger logger;
    private readonly EntityFrameworkMessageBrokerOptions options;
    private readonly Func<CancellationToken, Task> processWork;

    /// <summary>Initializes a hosted broker poller using the system clock.</summary>
    /// <example><code>var worker = new EntityFrameworkMessageBrokerService(loggers, lifetime, options, process);</code></example>
    public EntityFrameworkMessageBrokerService(
        ILoggerFactory loggerFactory,
        IHostApplicationLifetime applicationLifetime,
        EntityFrameworkMessageBrokerOptions options,
        Func<CancellationToken, Task> processWork)
        : this(loggerFactory, applicationLifetime, options, processWork, TimeProvider.System)
    {
    }

    /// <summary>Initializes a hosted broker poller using the supplied clock.</summary>
    /// <example><code>var worker = new EntityFrameworkMessageBrokerService(loggers, lifetime, options, process, clock);</code></example>
    public EntityFrameworkMessageBrokerService(
        ILoggerFactory loggerFactory,
        IHostApplicationLifetime applicationLifetime,
        EntityFrameworkMessageBrokerOptions options,
        Func<CancellationToken, Task> processWork,
        TimeProvider timeProvider)
        : base(new()
        {
            StartupDelay = TimeSpan.FromTicks(Math.Max(0, (options ??= new()).StartupDelay.Ticks)),
            Interval = options.ProcessingInterval,
        }, applicationLifetime, null, loggerFactory?.CreateLogger<EntityFrameworkMessageBrokerService>(), timeProvider)
    {
        ArgumentNullException.ThrowIfNull(processWork);
        this.options = options;
        this.processWork = processWork;
        this.logger = loggerFactory?.CreateLogger<EntityFrameworkMessageBrokerService>()
            ?? NullLogger<EntityFrameworkMessageBrokerService>.Instance;
    }

    /// <inheritdoc />
    /// <example><code>var description = worker.Description;</code></example>
    public override string Description => "Processes persisted Entity Framework broker messages on each poll.";

    /// <inheritdoc />
    protected override bool IsEnabled => this.options.Enabled;

    /// <inheritdoc />
    protected override bool PropagateWorkerFault => false;

    /// <inheritdoc />
    protected override string AutomaticOperationName => "message-broker-poll";

    /// <inheritdoc />
    protected override Task WaitForPeriodicIterationAsync(bool first, CancellationToken cancellationToken) =>
        this.WaitForPeriodicTickAsync(cancellationToken);

    /// <inheritdoc />
    protected override async Task ExecuteIterationAsync(CancellationToken cancellationToken)
    {
        if (this.options.ProcessingDelay > TimeSpan.Zero)
        {
            await Task.Delay(this.options.ProcessingDelay, this.TimeProvider, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await this.processWork(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            this.logger.LogError(exception, "[{LogKey}] entity framework message broker service failed: {ErrorMessage}", Constants.LogKey, exception.Message);
            this.ReportIterationOutcome(Result.Failure(new Error("The message broker poll failed.")));
        }
    }
}
