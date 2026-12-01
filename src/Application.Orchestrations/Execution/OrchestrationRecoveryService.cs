// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Orchestrations;

using BridgingIT.DevKit.Common;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// Performs periodic orchestration recovery for due timers and incomplete waiting boundaries.
/// </summary>
/// <example><code>services.AddOrchestrations();</code></example>
public class OrchestrationRecoveryService : BackgroundWorkerService
{
    private readonly InMemoryOrchestrationExecutor executor;
    private readonly IOrchestrationStorageProvider persistenceProvider;
    private readonly IOrchestrationClock clock;
    private readonly OrchestrationExecutionSettings settings;
    private readonly ILogger<OrchestrationRecoveryService> logger;
    private readonly IDatabaseReadyService databaseReadyService;
    private bool databaseReadinessChecked;

    /// <summary>
    /// Initializes a new instance of the <see cref="OrchestrationRecoveryService"/> class.
    /// </summary>
    /// <param name="executor">The orchestration executor used to repair and continue instances.</param>
    /// <param name="persistenceProvider">The orchestration persistence provider.</param>
    /// <param name="clock">The orchestration clock.</param>
    /// <param name="applicationLifetime">The host application lifetime used to defer startup until the application is ready.</param>
    /// <param name="settings">The orchestration execution settings.</param>
    /// <param name="loggerFactory">The logger factory used to create the service logger.</param>
    /// <param name="databaseReadyService">The optional database readiness service; when available the first sweep waits until the registered databases are ready.</param>
    public OrchestrationRecoveryService(
        InMemoryOrchestrationExecutor executor,
        IOrchestrationStorageProvider persistenceProvider,
        IOrchestrationClock clock,
        IHostApplicationLifetime applicationLifetime,
        OrchestrationExecutionSettings settings,
        ILoggerFactory loggerFactory = null,
        IDatabaseReadyService databaseReadyService = null)
        : base(new()
        {
            StartupDelay = TimeSpan.FromTicks(Math.Max(0, (settings ?? throw new ArgumentNullException(nameof(settings))).StartupDelay.Ticks)),
            Interval = settings.BackgroundSweepInterval,
        }, applicationLifetime, null, loggerFactory?.CreateLogger<OrchestrationRecoveryService>())
    {
        this.databaseReadyService = databaseReadyService;
        this.executor = executor ?? throw new ArgumentNullException(nameof(executor));
        this.persistenceProvider = persistenceProvider ?? throw new ArgumentNullException(nameof(persistenceProvider));
        this.clock = clock ?? throw new ArgumentNullException(nameof(clock));
        this.settings = settings;
        this.logger = (loggerFactory ?? NullLoggerFactory.Instance).CreateLogger<OrchestrationRecoveryService>();
    }

    /// <summary>
    /// Performs a single recovery sweep that repairs incomplete waiting boundaries and continues due timer instances.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token used to stop the sweep.</param>
    /// <returns>A task that completes when the recovery sweep has finished.</returns>
    public async Task SweepOnceAsync(CancellationToken cancellationToken = default)
    {
        await this.RepairWaitingInstancesAsync(cancellationToken).ConfigureAwait(false);
        await this.ContinueDueTimersAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <example><code>var description = worker.Description;</code></example>
    public override string Description => "Repairs incomplete orchestration waits and continues due timers.";

    /// <inheritdoc />
    protected override bool IsEnabled => this.settings.EnableBackgroundExecution;

    /// <inheritdoc />
    protected override bool PropagateWorkerFault => false;

    /// <inheritdoc />
    protected override string AutomaticOperationName => "orchestration-recovery-sweep";

    /// <inheritdoc />
    protected override Task DelayAutomaticWorkAsync(TimeSpan delay, CancellationToken cancellationToken) =>
        this.clock.DelayAsync(delay, cancellationToken);

    /// <inheritdoc />
    protected override async Task ExecuteIterationAsync(CancellationToken cancellationToken)
    {
        if (!this.databaseReadinessChecked)
        {
            await this.WaitForDatabaseReadyAsync(cancellationToken).ConfigureAwait(false);
            this.databaseReadinessChecked = true;
        }

        await this.RunSweepSafelyAsync(cancellationToken).ConfigureAwait(false);
    }

    // Touching a database that is still being created makes the creator's ALTER DATABASE block on pooled connections.
    private async Task WaitForDatabaseReadyAsync(CancellationToken cancellationToken)
    {
        if (this.databaseReadyService is null)
        {
            return;
        }

        try
        {
            await this.databaseReadyService.WaitForReadyAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            this.logger.LogWarning(exception, "[{LogKey}] orchestration recovery service database not ready, continuing: {ErrorMessage}", Constants.LogKey, exception.Message);
        }
    }

    private async Task RunSweepSafelyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await this.SweepOnceAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            this.logger.LogWarning(exception, "[{LogKey}] orchestration recovery sweep failed; the service will retry on the next interval: {ErrorMessage}", Constants.LogKey, exception.Message);
            this.ReportIterationOutcome(Result.Failure(new Error("The orchestration recovery sweep failed.")));
        }
    }

    private async Task RepairWaitingInstancesAsync(CancellationToken cancellationToken)
    {
        var skip = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var batch = await this.persistenceProvider.Queries.QueryAsync(new OrchestrationInstanceQuery
            {
                Statuses = [OrchestrationStatus.Waiting],
                Skip = skip,
                Take = this.settings.BackgroundSweepBatchSize,
            }, cancellationToken).ConfigureAwait(false);

            if (batch.Items.Count == 0)
            {
                return;
            }

            foreach (var snapshot in batch.Items)
            {
                using var logScope = this.BeginOrchestrationScope(snapshot.InstanceId, snapshot.OrchestrationName, snapshot.CurrentState);
                try
                {
                    var result = await this.executor.RepairWaitingInstanceAsync(snapshot.InstanceId, cancellationToken).ConfigureAwait(false);
                    if (result.Result == InMemoryOrchestrationExecutor.RecoveryActionResult.Repaired)
                    {
                        this.logger.LogInformation("[{LogKey}] recovered missing orchestration timer(s) (instanceId={InstanceId}, count={Count})", Constants.LogKey, snapshot.InstanceId, result.AffectedTimerCount);
                    }
                    else if (result.Result == InMemoryOrchestrationExecutor.RecoveryActionResult.SkippedLeaseConflict)
                    {
                        this.logger.LogDebug("[{LogKey}] skipped waiting-boundary repair because another worker owns the lease (instanceId={InstanceId})", Constants.LogKey, snapshot.InstanceId);
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    this.logger.LogError(exception, "[{LogKey}] orchestration waiting-boundary recovery failed (instanceId={InstanceId})", Constants.LogKey, snapshot.InstanceId);
                }
            }

            if (batch.Items.Count < this.settings.BackgroundSweepBatchSize)
            {
                return;
            }

            skip += batch.Items.Count;
        }
    }

    private async Task ContinueDueTimersAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var instanceIds = (await this.persistenceProvider.Timers.GetDueAsync(this.clock.UtcNow, cancellationToken).ConfigureAwait(false))
                .Select(item => item.InstanceId)
                .Distinct()
                .Take(this.settings.BackgroundSweepBatchSize)
                .ToArray();

            if (instanceIds.Length == 0)
            {
                return;
            }

            foreach (var instanceId in instanceIds)
            {
                using var logScope = this.BeginOrchestrationScope(instanceId);
                try
                {
                    var result = await this.executor.ContinueInstanceForRecoveryAsync(instanceId, cancellationToken).ConfigureAwait(false);
                    if (result.Result == InMemoryOrchestrationExecutor.RecoveryActionResult.Continued)
                    {
                        this.logger.LogInformation("[{LogKey}] continued orchestration instance for due timer recovery (instanceId={InstanceId})", Constants.LogKey, instanceId);
                    }
                    else if (result.Result == InMemoryOrchestrationExecutor.RecoveryActionResult.SkippedLeaseConflict)
                    {
                        this.logger.LogDebug("[{LogKey}] skipped due-timer continuation because another worker owns the lease (instanceId={InstanceId})", Constants.LogKey, instanceId);
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    this.logger.LogError(exception, "[{LogKey}] orchestration due-timer continuation failed (instanceId={InstanceId})", Constants.LogKey, instanceId);
                }
            }

            if (instanceIds.Length < this.settings.BackgroundSweepBatchSize)
            {
                return;
            }
        }
    }

    private IDisposable BeginOrchestrationScope(Guid instanceId, string orchestrationName = null, string stateName = null)
    {
        var state = new Dictionary<string, object>
        {
            ["OrchestrationInstanceId"] = instanceId,
        };

        if (!string.IsNullOrWhiteSpace(orchestrationName))
        {
            state["OrchestrationName"] = orchestrationName;
        }

        if (!string.IsNullOrWhiteSpace(stateName))
        {
            state["OrchestrationState"] = stateName;
        }

        return this.logger.BeginScope(state);
    }
}
