// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Runs startup, periodic, and on-demand work with one execution slot per hosted instance.</summary>
/// <remarks>Queue-enabled workers admit all invocations to a bounded process-local FIFO.</remarks>
/// <example><code>
/// public sealed class CleanupWorker(IHostApplicationLifetime lifetime)
///     : BackgroundWorkerService(BackgroundWorkerServiceOptions.Periodic(TimeSpan.FromHours(1)), lifetime)
/// {
///     protected override Task ExecuteIterationAsync(CancellationToken token) =&gt; CleanupAsync(token);
/// }
/// </code></example>
public abstract partial class BackgroundWorkerService : BackgroundService
{
    private readonly Lock gate = new();
    private readonly BackgroundWorkerServiceOptions options;
    private readonly IHostApplicationLifetime applicationLifetime;
    private readonly IServiceScopeFactory scopeFactory;
    private readonly ILogger logger;
    private readonly Channel<WorkItem> queue;
    private readonly Func<CancellationToken, Task> iteration;
    private readonly BoundedTimeSeries<BackgroundWorkStatus> history;
    private readonly Dictionary<Guid, WorkItem> pending = [];
    private readonly WorkerMetrics metrics;
    private readonly bool hasCustomExecution;
    private BackgroundWorkerLifecycle lifecycle;
    private bool startupWorkCompleted;
    private bool disposed;
    private WorkItem active;
    private int queueDepth;
    private BackgroundWorkStatus lastExecuted;
    private TimeSpan? lastWorkDuration;
    private BackgroundWorkExecution iterationOutcome;
    private ProfilingPeriodicTimer periodicTimer;

    /// <summary>Initializes a worker that runs automatic work directly.</summary>
    /// <example><code>base(BackgroundWorkerServiceOptions.StartupOnly(), lifetime)</code></example>
    protected BackgroundWorkerService(
        BackgroundWorkerServiceOptions options,
        IHostApplicationLifetime applicationLifetime,
        TimeProvider timeProvider = null)
        : this(options, applicationLifetime, null, null, timeProvider)
    {
    }

    /// <summary>Initializes a worker with dependency injection scopes and execution logging.</summary>
    /// <example><code>base(BackgroundWorkerServiceOptions.QueueOnly(32), lifetime, scopes, logger)</code></example>
    protected BackgroundWorkerService(
        BackgroundWorkerServiceOptions options,
        IHostApplicationLifetime applicationLifetime,
        IServiceScopeFactory scopeFactory,
        ILogger logger,
        TimeProvider timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        this.options = options.Snapshot();
        this.applicationLifetime = applicationLifetime ?? throw new ArgumentNullException(nameof(applicationLifetime));
        this.scopeFactory = scopeFactory;
        this.logger = logger ?? NullLogger.Instance;
        this.TimeProvider = timeProvider ?? TimeProvider.System;
        var execute = this.ExecuteAsync;
        this.hasCustomExecution = execute.Method.DeclaringType != typeof(BackgroundWorkerService);
        this.history = new(this.options.WorkHistoryCapacity, static status => status.FinishedAt.GetValueOrDefault());

        if (this.options.Schedule != BackgroundWorkerSchedule.None)
        {
            this.iteration = this.ExecuteIterationAsync;
            if (this.iteration.Method.DeclaringType == typeof(BackgroundWorkerService))
            {
                throw new InvalidOperationException("An automatic schedule requires an ExecuteIterationAsync override.");
            }
        }

        if (this.options.QueueCapacity is { } capacity)
        {
            ArgumentNullException.ThrowIfNull(scopeFactory);
            ArgumentNullException.ThrowIfNull(logger);
            this.queue = Channel.CreateBounded<WorkItem>(new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = false, // Shutdown also drains waiting items.
                SingleWriter = false,
                AllowSynchronousContinuations = false,
            });
        }

        this.metrics = new(this);
    }

    /// <summary>Gets a short, plain-text description of the worker's purpose, or <see langword="null"/> if omitted.</summary>
    /// <example><code>public override string Description =&gt; "Removes expired reports on a schedule.";</code></example>
    public virtual string Description => null;

    /// <summary>Gets whether this worker accepts or schedules work.</summary>
    /// <example><code>protected override bool IsEnabled =&gt; settings.Enabled;</code></example>
    protected virtual bool IsEnabled => true;

    /// <summary>Gets whether the worker waits for the application-started signal before accepting or running work.</summary>
    /// <example><code>protected override bool WaitForHostStartup =&gt; false;</code></example>
    protected virtual bool WaitForHostStartup => true;

    /// <summary>Gets whether a worker fault propagates to the host's background service exception policy.</summary>
    /// <example><code>protected override bool PropagateWorkerFault =&gt; false;</code></example>
    protected virtual bool PropagateWorkerFault => true;

    /// <summary>Waits for a configured automatic work delay using the worker clock.</summary>
    /// <example><code>protected override Task DelayAutomaticWorkAsync(TimeSpan delay, CancellationToken token) =&gt; clock.DelayAsync(delay, token);</code></example>
    protected virtual Task DelayAutomaticWorkAsync(TimeSpan delay, CancellationToken cancellationToken) =>
        Task.Delay(delay, this.TimeProvider, cancellationToken);

    /// <summary>Waits before a periodic iteration. The default runs the first iteration immediately after startup.</summary>
    /// <example><code>protected override async Task WaitForPeriodicIterationAsync(bool first, CancellationToken token) =&gt; await timer.WaitForNextTickAsync(token);</code></example>
    protected virtual Task WaitForPeriodicIterationAsync(bool first, CancellationToken cancellationToken) =>
        first ? Task.CompletedTask : this.DelayAutomaticWorkAsync(this.options.Interval, cancellationToken);

    /// <summary>Waits for the next tick on the configured interval, including before the first iteration.</summary>
    /// <example><code>protected override Task WaitForPeriodicIterationAsync(bool first, CancellationToken token) =&gt; this.WaitForPeriodicTickAsync(token);</code></example>
    protected async Task WaitForPeriodicTickAsync(CancellationToken cancellationToken, bool waitForTick = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (this.periodicTimer is null)
        {
            this.periodicTimer = new ProfilingPeriodicTimer(this.options.Interval, this.TimeProvider);
            cancellationToken.UnsafeRegister(static worker => ((BackgroundWorkerService)worker).DisposePeriodicTimer(), this);
        }

        if (waitForTick)
        {
            await this.periodicTimer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Gets the worker clock used for delays and execution observations.</summary>
    /// <example><code>var cutoff = this.TimeProvider.GetUtcNow();</code></example>
    protected TimeProvider TimeProvider { get; }

    /// <summary>Gets the operation name to record when an automatic invocation is admitted.</summary>
    /// <example><code>protected override string AutomaticOperationName =&gt; Sweep.Name;</code></example>
    protected virtual string AutomaticOperationName =>
        this.options.Schedule == BackgroundWorkerSchedule.StartupOnly ? "startup" : "periodic-iteration";

    /// <summary>Gets the name of an optional monitored operation that runs before periodic scheduling begins.</summary>
    /// <example><code>protected override string PeriodicStartupOperationName =&gt; "prepare-reports";</code></example>
    protected virtual string PeriodicStartupOperationName => null;

    /// <summary>Executes the optional one-time preparation for a periodic worker.</summary>
    /// <example><code>protected override Task ExecutePeriodicStartupAsync(CancellationToken token) =&gt; PrepareAsync(token);</code></example>
    protected virtual Task ExecutePeriodicStartupAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Gets whether the startup procedure needs another attempt after a normally returned invocation.</summary>
    /// <example><code>protected override bool ShouldRetryStartupWork =&gt; !providersReady;</code></example>
    protected virtual bool ShouldRetryStartupWork => false;

    /// <summary>Executes one monitored startup or periodic invocation.</summary>
    /// <example><code>protected override Task ExecuteIterationAsync(CancellationToken token) =&gt; CleanupAsync(token);</code></example>
    protected virtual Task ExecuteIterationAsync(CancellationToken cancellationToken) =>
        throw new InvalidOperationException("An automatic schedule requires an ExecuteIterationAsync override.");

    /// <summary>Runs a typed operation in the automatic invocation's current slot and owns its dependency scope.</summary>
    /// <example><code>protected override Task ExecuteIterationAsync(CancellationToken token) =&gt;
    ///     this.ExecuteAutomaticAsync(Sweep, default(ValueTuple), token);</code></example>
    protected async Task ExecuteAutomaticAsync<TRequest, TResult>(
        BackgroundWorkOperation<TRequest, TResult> operation,
        TRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        this.iterationOutcome = await this.ExecuteScopedAsync(operation, request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Records the result returned by an untyped automatic callback.</summary>
    /// <param name="result">The result of the invocation.</param>
    /// <param name="partial">Whether a successful result contains both completed and failed work.</param>
    /// <example><code>this.ReportIterationOutcome(await SweepAsync(token));</code></example>
    protected void ReportIterationOutcome(IResult result, bool partial = false)
    {
        ArgumentNullException.ThrowIfNull(result);
        this.iterationOutcome = new(result, partial);
    }

    /// <inheritdoc />
    /// <remarks>Existing hosted service subclasses can supply their own loop. Override the iteration hooks to use shared scheduling and tracking.</remarks>
    /// <example><code>protected override Task ExecuteAsync(CancellationToken token) =&gt; base.ExecuteAsync(token);</code></example>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        lock (this.gate)
        {
            if (this.disposed || this.lifecycle == BackgroundWorkerLifecycle.Stopped)
            {
                return;
            }

            this.lifecycle = BackgroundWorkerLifecycle.Starting;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, this.applicationLifetime.ApplicationStopping);
        using var close = stop.Token.UnsafeRegister(static state => ((BackgroundWorkerService)state).CloseAdmission(), this);
        try
        {
            if (!this.IsEnabled || (this.iteration is null && this.queue is null))
            {
                this.SetLifecycle(BackgroundWorkerLifecycle.Disabled);
                return;
            }

            if (this.WaitForHostStartup)
            {
                await this.WaitForApplicationStartedAsync(stop.Token).ConfigureAwait(false);
            }

            lock (this.gate)
            {
                if (this.lifecycle != BackgroundWorkerLifecycle.Starting || this.IsStopping(stop.Token))
                {
                    return;
                }

                this.lifecycle = BackgroundWorkerLifecycle.Running;
            }

            _ = Task.Run(this.PublishWorkDiagnosticsAsync);
            if (this.queue is null)
            {
                await this.ProduceAutomaticAsync(stop.Token).ConfigureAwait(false);
                if (!this.IsStopping(stop.Token) && this.GetStatus().StartupWorkCompleted)
                {
                    this.SetLifecycle(BackgroundWorkerLifecycle.Completed);
                }
            }
            else
            {
                await this.RunQueueAsync(stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Host shutdown is expected.
        }
        catch (Exception exception)
        {
            this.SetLifecycle(BackgroundWorkerLifecycle.Faulted);
            if (this.PropagateWorkerFault)
            {
                throw;
            }

            this.LogWorkerError(exception, "faulted");
        }
        finally
        {
            this.DisposePeriodicTimer();
            this.CloseAdmission();
            lock (this.gate)
            {
                if (this.lifecycle is BackgroundWorkerLifecycle.Starting or BackgroundWorkerLifecycle.Stopping)
                {
                    this.lifecycle = BackgroundWorkerLifecycle.Stopped;
                }
            }
        }
    }

    private void DisposePeriodicTimer()
    {
        try
        {
            this.periodicTimer?.Dispose();
        }
        catch (Exception exception)
        {
            this.LogWorkerError(exception, "timer disposal failed");
        }
    }

    /// <summary>Closes admission, cancels owned work, and waits up to the configured stop timeout.</summary>
    /// <remarks>If the stop timer cannot be created, shutdown is still requested and the timer error propagates.</remarks>
    /// <example><code>await worker.StopAsync(cancellationToken);</code></example>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        this.CloseAdmission();

        CancellationTokenSource timeout;
        try
        {
            timeout = new(this.options.StopTimeout, this.TimeProvider);
        }
        catch
        {
            await base.StopAsync(new CancellationToken(canceled: true)).ConfigureAwait(false);
            throw;
        }

        using (timeout)
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token))
        {
            await base.StopAsync(stop.Token).ConfigureAwait(false);
        }
    }

    /// <summary>Releases the worker's process-local queue and metrics.</summary>
    /// <example><code>worker.Dispose();</code></example>
    public override void Dispose()
    {
        lock (this.gate)
        {
            if (this.disposed)
            {
                return;
            }

            this.disposed = true;
        }

        this.CloseAdmission();
        base.Dispose();
        this.workDiagnostics.Writer.TryComplete();
        this.metrics.Dispose();
    }

    private async Task RunQueueAsync(CancellationTokenSource stop)
    {
        var consumer = this.ConsumeAsync(stop.Token);
        if (this.iteration is null)
        {
            await consumer.ConfigureAwait(false);
            this.AssertQueueStopped(stop.Token);
            return;
        }

        var producer = this.ProduceAutomaticAsync(stop.Token);
        var finished = await Task.WhenAny(consumer, producer).ConfigureAwait(false);
        if (finished == producer && producer.IsCompletedSuccessfully
            && this.options.Schedule == BackgroundWorkerSchedule.StartupOnly && !this.IsStopping(stop.Token))
        {
            await consumer.ConfigureAwait(false);
            this.AssertQueueStopped(stop.Token);
            return;
        }

        var stopped = this.IsStopping(stop.Token) || this.GetStatus().Lifecycle == BackgroundWorkerLifecycle.Stopping;
        await stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(consumer, producer).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!stopped)
        {
            throw new InvalidOperationException("A background worker loop exited unexpectedly.");
        }

        if (!stopped)
        {
            throw new InvalidOperationException("A background worker loop exited unexpectedly.");
        }
    }

    private void AssertQueueStopped(CancellationToken stoppingToken)
    {
        if (!this.IsStopping(stoppingToken) && this.GetStatus().Lifecycle == BackgroundWorkerLifecycle.Running)
        {
            throw new InvalidOperationException("The background worker consumer exited unexpectedly.");
        }
    }

    private async Task ProduceAutomaticAsync(CancellationToken stoppingToken)
    {
        if (this.options.StartupDelay > TimeSpan.Zero)
        {
            await this.DelayAutomaticWorkAsync(this.options.StartupDelay, stoppingToken).ConfigureAwait(false);
        }

        var startupOnly = this.options.Schedule == BackgroundWorkerSchedule.StartupOnly;
        var preparationName = startupOnly ? null : this.PeriodicStartupOperationName;
        var first = true;
        while (!this.IsStopping(stoppingToken))
        {
            var preparing = preparationName is not null;
            var startup = startupOnly || preparing;
            if (!startup)
            {
                await this.WaitForPeriodicIterationAsync(first, stoppingToken).ConfigureAwait(false);
                first = false;
                if (this.IsStopping(stoppingToken))
                {
                    return;
                }
            }

            var item = new WorkItem(
                preparationName ?? this.AutomaticOperationName,
                startup ? BackgroundWorkTrigger.Startup : BackgroundWorkTrigger.Periodic,
                CorrelationIdGenerator.Create(),
                this.options.AutomaticWorkOptions,
                preparing ? this.InvokePeriodicStartupAsync : this.InvokeIterationAsync);

            WorkCompletion completed;
            if (this.queue is null)
            {
                lock (this.gate)
                {
                    if (this.lifecycle != BackgroundWorkerLifecycle.Running || this.IsStopping(stoppingToken))
                    {
                        return;
                    }

                    this.Claim(item);
                }

                await this.RunItemAsync(item, propagateExceptions: true).ConfigureAwait(false);
                completed = await item.Completion.Task.ConfigureAwait(false);
            }
            else
            {
                if (await this.AwaitAdmissionAsync(item, stoppingToken).ConfigureAwait(false) != Admission.Accepted)
                {
                    return;
                }

                completed = await item.Completion.Task.WaitAsync(stoppingToken).ConfigureAwait(false);
            }

            if (preparing)
            {
                if (this.IsStopping(stoppingToken))
                {
                    return;
                }

                if (completed.Outcome != BackgroundWorkOutcome.Succeeded)
                {
                    throw new InvalidOperationException("The background worker could not complete its periodic startup operation.");
                }

                preparationName = null;
            }
            else if (startupOnly)
            {
                if (this.IsStopping(stoppingToken))
                {
                    return;
                }

                if (!completed.CanRetryStartup || this.options.StartupRetryDelay is not { } delay || !this.ShouldRetryStartupWork)
                {
                    lock (this.gate)
                    {
                        this.startupWorkCompleted = this.lifecycle == BackgroundWorkerLifecycle.Running;
                    }

                    return;
                }

                await this.DelayAutomaticWorkAsync(delay, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<BackgroundWorkExecution> InvokePeriodicStartupAsync(CancellationToken cancellationToken)
    {
        await this.ExecutePeriodicStartupAsync(cancellationToken).ConfigureAwait(false);
        return default;
    }

    private async Task<BackgroundWorkExecution> InvokeIterationAsync(CancellationToken cancellationToken)
    {
        this.iterationOutcome = default;
        try
        {
            await this.iteration(cancellationToken).ConfigureAwait(false);
            return this.iterationOutcome;
        }
        finally
        {
            this.iterationOutcome = default;
        }
    }

    private async Task<BackgroundWorkExecution> ExecuteScopedAsync<TRequest, TResult>(
        BackgroundWorkOperation<TRequest, TResult> operation, TRequest request, CancellationToken cancellationToken)
    {
        if (this.scopeFactory is null)
        {
            throw new InvalidOperationException("Typed work requires the scope-aware worker constructor.");
        }

        await using var scope = this.scopeFactory.CreateAsyncScope();
        return await operation.ExecuteAsync(scope.ServiceProvider, request, cancellationToken).ConfigureAwait(false);
    }

    private void SetLifecycle(BackgroundWorkerLifecycle state)
    {
        lock (this.gate)
        {
            if (this.lifecycle != BackgroundWorkerLifecycle.Stopping || state == BackgroundWorkerLifecycle.Faulted)
            {
                this.lifecycle = state;
            }
        }
    }

    private bool IsStopping(CancellationToken stoppingToken) =>
        stoppingToken.IsCancellationRequested || this.applicationLifetime.ApplicationStopping.IsCancellationRequested;

    private async Task WaitForApplicationStartedAsync(CancellationToken cancellationToken)
    {
        if (this.applicationLifetime.ApplicationStarted.IsCancellationRequested)
        {
            return;
        }

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var callback = this.applicationLifetime.ApplicationStarted.UnsafeRegister(
            static state => ((TaskCompletionSource)state).TrySetResult(), started);
        await started.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }
}

internal readonly record struct BackgroundWorkExecution(IResult Result, bool Partial);
