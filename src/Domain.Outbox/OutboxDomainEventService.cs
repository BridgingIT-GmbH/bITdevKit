// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain.Outbox;

using BridgingIT.DevKit.Common;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Publishes persisted domain event outbox entries on a periodic timer.</summary>
/// <example><code>var status = worker.GetStatus();</code></example>
public class OutboxDomainEventService : BackgroundWorkerService
{
    private readonly ILogger logger;
    private readonly IOutboxDomainEventWorker worker;
    private readonly OutboxDomainEventOptions options;
    private readonly IDatabaseReadyService databaseReadyService;

    /// <summary>Initializes the hosted domain event outbox poller.</summary>
    /// <example><code>var worker = new OutboxDomainEventService(loggers, outbox, lifetime);</code></example>
    public OutboxDomainEventService(
        ILoggerFactory loggerFactory,
        IOutboxDomainEventWorker worker,
        IHostApplicationLifetime applicationLifetime,
        IDatabaseReadyService databaseReadyService = null,
        OutboxDomainEventOptions options = null)
        : base(new()
        {
            StartupDelay = TimeSpan.FromTicks(Math.Max(0, (options ??= new()).StartupDelay.Ticks)),
            Interval = options.ProcessingInterval,
        }, applicationLifetime, null, loggerFactory?.CreateLogger<OutboxDomainEventService>())
    {
        ArgumentNullException.ThrowIfNull(worker);
        this.worker = worker;
        this.options = options;
        this.databaseReadyService = databaseReadyService;
        this.options.Serializer ??= new SystemTextJsonSerializer();
        this.logger = loggerFactory?.CreateLogger<OutboxDomainEventService>() ?? NullLogger<OutboxDomainEventService>.Instance;
    }

    /// <inheritdoc />
    /// <example><code>var description = worker.Description;</code></example>
    public override string Description => "Publishes persisted domain event outbox entries in batches.";

    /// <inheritdoc />
    protected override bool IsEnabled => this.options.Enabled;

    /// <inheritdoc />
    protected override bool PropagateWorkerFault => false;

    /// <inheritdoc />
    protected override string AutomaticOperationName => "domain-event-outbox-poll";

    /// <inheritdoc />
    protected override string PeriodicStartupOperationName =>
        this.databaseReadyService is not null || this.options.PurgeProcessedOnStartup || this.options.PurgeOnStartup
            ? "domain-event-outbox-startup"
            : null;

    /// <inheritdoc />
    protected override async Task ExecutePeriodicStartupAsync(CancellationToken cancellationToken)
    {
        if (this.databaseReadyService is not null)
        {
            await this.databaseReadyService.WaitForReadyAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (this.options.PurgeProcessedOnStartup)
        {
            await this.worker.PurgeAsync(true, cancellationToken).ConfigureAwait(false);
        }
        else if (this.options.PurgeOnStartup)
        {
            await this.worker.PurgeAsync(false, cancellationToken).ConfigureAwait(false);
        }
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

            if (this.options.AutoArchiveAfter.HasValue)
            {
                await this.worker.ArchiveAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            this.logger.LogError(exception, "[{LogKey}] domain event outbox poll failed", Constants.LogKey);
            this.ReportIterationOutcome(Result.Failure(new Error("The domain event outbox poll failed.")));
        }
    }
}
