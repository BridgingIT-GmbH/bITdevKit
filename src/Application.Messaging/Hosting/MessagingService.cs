// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Messaging;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

/// <summary>Owns the message broker scope from host startup through subscription cleanup.</summary>
/// <example><code>services.AddMessaging();</code></example>
public class MessagingService : BackgroundWorkerService
{
    private readonly ILogger logger;
    private readonly MessagingOptions options;
    private readonly IServiceProvider serviceProvider;

    /// <summary>Initializes the hosted messaging worker.</summary>
    /// <example><code>var worker = new MessagingService(loggers, lifetime, services, options);</code></example>
    public MessagingService(
        ILoggerFactory loggerFactory,
        IHostApplicationLifetime applicationLifetime,
        IServiceProvider serviceProvider,
        MessagingOptions options)
        : base(new()
        {
            Schedule = BackgroundWorkerSchedule.StartupOnly,
            StartupDelay = TimeSpan.FromTicks(Math.Max(0, options?.StartupDelay.Ticks ?? 0)),
        }, applicationLifetime, null, loggerFactory?.CreateLogger<MessagingService>())
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);
        this.serviceProvider = serviceProvider;
        this.logger = loggerFactory?.CreateLogger<MessagingService>() ?? NullLogger<MessagingService>.Instance;
        this.options = options ?? new MessagingOptions();
    }

    /// <inheritdoc />
    /// <example><code>var description = worker.Description;</code></example>
    public override string Description => "Initializes the message broker and manages its subscriptions through host shutdown.";

    /// <inheritdoc />
    protected override bool IsEnabled => this.options.Enabled;

    /// <inheritdoc />
    protected override bool PropagateWorkerFault => false;

    /// <inheritdoc />
    protected override async Task ExecuteIterationAsync(CancellationToken cancellationToken)
    {
        await using var scope = this.serviceProvider.CreateAsyncScope();
        var broker = scope.ServiceProvider.GetService<IMessageBrokerRuntime>();
        if (broker is null)
        {
            this.logger.LogWarning("[{LogKey}] broker message service not started because no broker is registered", Constants.LogKey);
            return;
        }

        try
        {
            this.logger.LogInformation("[{LogKey}] broker message service started (broker={MessageBroker})", Constants.LogKey, broker.GetType().Name);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await broker.Unsubscribe().ConfigureAwait(false);
        }
    }
}
