// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Jobs;

using BridgingIT.DevKit.Common;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// Runs trigger materialization and due-occurrence execution in the background.
/// </summary>
/// <example><code>services.AddJobScheduler();</code></example>
public partial class JobSchedulerBackgroundService : BackgroundWorkerService
{
    private readonly IOperationProfiler profiling;
    private readonly JobSchedulerService scheduler;
    private readonly IHostApplicationLifetime applicationLifetime;
    private readonly JobSchedulerHostedOptions options;
    private readonly IJobSchedulerExceptionHandler[] exceptionHandlers;
    private readonly JobSchedulerMetrics metrics;
    private readonly ILogger<JobSchedulerBackgroundService> logger;
    private readonly SemaphoreSlim concurrencyGate;
    private readonly TaskCompletionSource<DateTimeOffset> activation = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenRegistration activationRegistration;
    private DateTimeOffset schedulerStartedUtc;

    /// <summary>Initializes the scheduler worker, optionally isolating profiling ownership at independent job entries.</summary>
    /// <example>Registered by AddJobs; Profiling registration is optional.</example>
    public JobSchedulerBackgroundService(
        TimeProvider timeProvider,
        JobSchedulerService scheduler,
        IHostApplicationLifetime applicationLifetime,
        JobSchedulerHostedOptions options = null,
        IEnumerable<IJobSchedulerExceptionHandler> exceptionHandlers = null,
        ILoggerFactory loggerFactory = null,
        IMetricsService metricsService = null,
        IOperationProfiler profiling = null)
        : base(new()
        {
            StartupDelay = TimeSpan.FromTicks(Math.Max(0, (options ??= new()).StartupDelay.Ticks)),
            Interval = options.SweepInterval,
        }, applicationLifetime, null, loggerFactory?.CreateLogger<JobSchedulerBackgroundService>(),
            timeProvider ?? throw new ArgumentNullException(nameof(timeProvider)))
    {
        this.profiling = profiling;
        this.scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        this.applicationLifetime = applicationLifetime;
        this.exceptionHandlers = exceptionHandlers?.ToArray() ?? [];
        this.options = options;
        this.logger = (loggerFactory ?? NullLoggerFactory.Instance).CreateLogger<JobSchedulerBackgroundService>();
        this.metrics = new JobSchedulerMetrics(metricsService);
        this.concurrencyGate = new SemaphoreSlim(Math.Max(1, this.options.MaxConcurrency), Math.Max(1, this.options.MaxConcurrency));
    }

    /// <summary>
    /// Performs one scheduler sweep.
    /// </summary>
    public async Task SweepOnceAsync(CancellationToken cancellationToken = default)
    {
        this.schedulerStartedUtc = this.schedulerStartedUtc == default ? this.TimeProvider.GetUtcNow() : this.schedulerStartedUtc;

        using var activity = JobSchedulerInstrumentation.StartSweepActivity(this.scheduler.SchedulerInstanceId);
        var recovered = await this.scheduler.RecoverExpiredLeasesAsync(cancellationToken).ConfigureAwait(false);
        if (recovered > 0)
        {
            TypedLogger.LogRecoveredExpiredLeaseOccurrences(this.logger, Constants.LogKey, recovered);
        }

        var materialized = await this.scheduler.MaterializeScheduledOccurrencesAsync(this.schedulerStartedUtc, this.options.MaxCatchUpOccurrences, cancellationToken).ConfigureAwait(false);
        if (materialized.IsFailure)
        {
            TypedLogger.LogBackgroundTriggerMaterializationFailed(this.logger, Constants.LogKey, materialized.Messages.FirstOrDefault() ?? materialized.Errors.FirstOrDefault()?.Message);
        }
        else if (materialized.Value.Count > 0)
        {
            TypedLogger.LogMaterializedSchedulerOccurrences(this.logger, Constants.LogKey, materialized.Value.Count);
        }

        var dueOccurrences = await this.scheduler.ListReadyOccurrencesAsync(cancellationToken).ConfigureAwait(false);
        activity?.SetTag("jobs.sweep.recovered_count", recovered);
        activity?.SetTag("jobs.sweep.materialized_count", materialized.IsSuccess ? materialized.Value.Count : 0);
        activity?.SetTag("jobs.sweep.ready_count", dueOccurrences.Count);
        if (dueOccurrences.Count == 0)
        {
            this.metrics.RecordSweepCycle(recovered, materialized.IsSuccess ? materialized.Value.Count : 0, 0, this.scheduler.ActiveExecutionCount, this.options.MaxConcurrency);
            return;
        }

        var availableSlots = Math.Max(0, this.options.MaxConcurrency - this.scheduler.ActiveExecutionCount);
        if (availableSlots == 0)
        {
            this.metrics.RecordSweepCycle(recovered, materialized.IsSuccess ? materialized.Value.Count : 0, dueOccurrences.Count, this.scheduler.ActiveExecutionCount, this.options.MaxConcurrency);
            TypedLogger.LogSweepDeferredNoWorkerSlots(
                this.logger,
                Constants.LogKey,
                this.scheduler.SchedulerInstanceId,
                dueOccurrences.Count,
                this.scheduler.ActiveExecutionCount,
                this.options.MaxConcurrency);
            return;
        }

        this.metrics.RecordSweepCycle(recovered, materialized.IsSuccess ? materialized.Value.Count : 0, dueOccurrences.Count, this.scheduler.ActiveExecutionCount, this.options.MaxConcurrency);

        var selected = dueOccurrences.Take(Math.Min(this.options.BatchSize, availableSlots)).ToArray();
        TypedLogger.LogSweepDispatchingReadyOccurrences(
            this.logger,
            Constants.LogKey,
            this.scheduler.SchedulerInstanceId,
            dueOccurrences.Count,
            selected.Length,
            availableSlots,
            this.options.BatchSize);
        var tasks = selected.Select(occurrence => this.RunWorkerAsync(occurrence.OccurrenceId, cancellationToken)).ToArray();
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <example><code>var description = worker.Description;</code></example>
    public override string Description => "Materializes scheduled job occurrences and dispatches due jobs.";

    /// <summary>Captures the scheduler activation time at the application-start signal.</summary>
    /// <example><code>await worker.StartAsync(cancellationToken);</code></example>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (this.IsEnabled)
        {
            this.activationRegistration = this.applicationLifetime.ApplicationStarted.UnsafeRegister(
                static worker => ((JobSchedulerBackgroundService)worker).CaptureSchedulerActivation(), this);
        }

        return base.StartAsync(cancellationToken);
    }

    /// <inheritdoc />
    protected override bool IsEnabled => this.options.EnableBackgroundExecution;

    /// <inheritdoc />
    protected override bool PropagateWorkerFault => false;

    /// <inheritdoc />
    protected override string AutomaticOperationName => "scheduler-sweep";

    /// <inheritdoc />
    protected override async Task ExecuteIterationAsync(CancellationToken cancellationToken)
    {
        this.schedulerStartedUtc = await this.activation.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        await this.RunSweepSafelyAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <example><code>worker.Dispose();</code></example>
    public override void Dispose()
    {
        base.Dispose();
        this.activationRegistration.Dispose();
        this.concurrencyGate.Dispose();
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
            await this.HandleUnhandledExceptionAsync(exception, cancellationToken).ConfigureAwait(false);
            TypedLogger.LogBackgroundSweepFailed(this.logger, exception, Constants.LogKey, exception.Message);
            this.ReportIterationOutcome(Result.Failure(new Error("The scheduler sweep failed.")));
        }
    }

    private async Task HandleUnhandledExceptionAsync(Exception exception, CancellationToken cancellationToken)
    {
        var context = new JobSchedulerExceptionContext
        {
            SchedulerInstanceId = this.scheduler.SchedulerInstanceId,
            Source = JobSchedulerExceptionSource.BackgroundService,
            Exception = exception,
        };

        foreach (var handler in this.exceptionHandlers)
        {
            try
            {
                await handler.HandleAsync(context, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Do not let exception handlers hide the scheduler's original failure semantics.
            }
        }
    }

    private void CaptureSchedulerActivation()
    {
        try
        {
            this.activation.TrySetResult(this.TimeProvider.GetUtcNow());
        }
        catch (Exception exception)
        {
            this.activation.TrySetException(exception);
        }
    }

    private async Task RunWorkerAsync(Guid occurrenceId, CancellationToken cancellationToken)
    {
        using var boundary = this.BeginProfilingBoundary();
        await this.concurrencyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await this.scheduler.ExecuteStoredOccurrenceAsync(occurrenceId, cancellationToken).ConfigureAwait(false);
            if (result.IsFailure)
            {
                TypedLogger.LogBackgroundOccurrenceExecutionSkippedOrFailed(this.logger, Constants.LogKey, this.scheduler.SchedulerInstanceId, occurrenceId, result.Messages.FirstOrDefault() ?? result.Errors.FirstOrDefault()?.Message);
            }
        }
        finally
        {
            this.concurrencyGate.Release();
        }
    }

    private IDisposable BeginProfilingBoundary()
    {
        return this.profiling.BeginSafeExecutionBoundary();
    }

    private static partial class TypedLogger
    {
        [LoggerMessage(0, LogLevel.Debug, "[{LogKey}] recovered {Count} expired lease occurrence(s)")]
        public static partial void LogRecoveredExpiredLeaseOccurrences(ILogger logger, string logKey, int count);

        [LoggerMessage(1, LogLevel.Warning, "[{LogKey}] background trigger materialization failed ({Message})")]
        public static partial void LogBackgroundTriggerMaterializationFailed(ILogger logger, string logKey, string message);

        [LoggerMessage(2, LogLevel.Debug, "[{LogKey}] materialized {Count} scheduler occurrence(s)")]
        public static partial void LogMaterializedSchedulerOccurrences(ILogger logger, string logKey, int count);

        [LoggerMessage(3, LogLevel.Debug, "[{LogKey}] job scheduler sweep deferred ready occurrences, no worker slots available (instanceId={SchedulerInstanceId}, ready={ReadyCount}, activeExecutions={ActiveExecutionCount}, maxConcurrency={MaxConcurrency})")]
        public static partial void LogSweepDeferredNoWorkerSlots(ILogger logger, string logKey, string schedulerInstanceId, int readyCount, int activeExecutionCount, int maxConcurrency);

        [LoggerMessage(4, LogLevel.Debug, "[{LogKey}] job scheduler sweep dispatching ready occurrences (instanceId={SchedulerInstanceId}, ready={ReadyCount}, selected={SelectedCount}, availableSlots={AvailableSlots}, batchSize={BatchSize})")]
        public static partial void LogSweepDispatchingReadyOccurrences(ILogger logger, string logKey, string schedulerInstanceId, int readyCount, int selectedCount, int availableSlots, int batchSize);

        [LoggerMessage(10, LogLevel.Warning, "[{LogKey}] job scheduler background sweep failed; the service will retry on the next interval: {ErrorMessage}")]
        public static partial void LogBackgroundSweepFailed(ILogger logger, Exception exception, string logKey, string errorMessage);

        [LoggerMessage(11, LogLevel.Debug, "[{LogKey}] background occurrence execution skipped or failed (instanceId={SchedulerInstanceId}, occurrenceId={OccurrenceId}, message={Message})")]
        public static partial void LogBackgroundOccurrenceExecutionSkippedOrFailed(ILogger logger, string logKey, string schedulerInstanceId, Guid occurrenceId, string message);
    }
}
