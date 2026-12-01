// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Messaging;

using BridgingIT.DevKit.Common;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Publishes persisted message outbox entries on a periodic timer.</summary>
/// <example><code>var status = worker.GetStatus();</code></example>
public class OutboxMessageService : BackgroundWorkerService
{
    private readonly ILogger logger;
    private readonly IOutboxMessageWorker worker;
    private readonly OutboxMessageOptions options;

    /// <summary>Initializes the hosted message outbox poller.</summary>
    /// <example><code>var worker = new OutboxMessageService(loggers, outbox, lifetime);</code></example>
    public OutboxMessageService(
        ILoggerFactory loggerFactory,
        IOutboxMessageWorker worker,
        IHostApplicationLifetime applicationLifetime,
        OutboxMessageOptions options = null)
        : base(new()
        {
            StartupDelay = TimeSpan.FromTicks(Math.Max(0, (options ??= new()).StartupDelay.Ticks)),
            Interval = options.ProcessingInterval,
        }, applicationLifetime, null, loggerFactory?.CreateLogger<OutboxMessageService>())
    {
        ArgumentNullException.ThrowIfNull(worker);
        this.worker = worker;
        this.options = options;
        this.options.Serializer ??= new SystemTextJsonSerializer();
        this.logger = loggerFactory?.CreateLogger<OutboxMessageService>() ?? NullLogger<OutboxMessageService>.Instance;
    }

    /// <inheritdoc />
    /// <example><code>var description = worker.Description;</code></example>
    public override string Description => "Publishes persisted message outbox entries in batches.";

    /// <inheritdoc />
    protected override bool IsEnabled => this.options.Enabled;

    /// <inheritdoc />
    protected override bool PropagateWorkerFault => false;

    /// <inheritdoc />
    protected override string AutomaticOperationName => "message-outbox-poll";

    /// <inheritdoc />
    protected override string PeriodicStartupOperationName =>
        this.options.PurgeProcessedOnStartup || this.options.PurgeOnStartup ? "purge-message-outbox" : null;

    /// <inheritdoc />
    protected override Task ExecutePeriodicStartupAsync(CancellationToken cancellationToken)
    {
        if (this.options.PurgeProcessedOnStartup)
        {
            return this.worker.PurgeAsync(true, cancellationToken);
        }

        return this.options.PurgeOnStartup ? this.worker.PurgeAsync(false, cancellationToken) : Task.CompletedTask;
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
            this.logger.LogError(exception, "[{LogKey}] message outbox poll failed", Constants.LogKey);
            this.ReportIterationOutcome(Result.Failure(new Error("The message outbox poll failed.")));
        }
    }
}
