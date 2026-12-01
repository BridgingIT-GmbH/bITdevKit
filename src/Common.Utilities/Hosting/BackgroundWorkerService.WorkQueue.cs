// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;

public abstract partial class BackgroundWorkerService
{
    /// <summary>Attempts to admit typed work immediately and returns its receipt on acceptance.</summary>
    /// <example><code>return this.Enqueue(Refresh, request, limits);</code></example>
    protected Result<BackgroundWorkReceipt<TResult>> Enqueue<TRequest, TResult>(
        BackgroundWorkOperation<TRequest, TResult> operation,
        TRequest request,
        BackgroundWorkOptions workOptions = null)
    {
        var item = this.CreateExplicitItem(operation, request, workOptions);
        var admission = this.TryAdmit(item, CancellationToken.None);
        this.metrics.RecordAdmission(item.Status.Trigger, admission);
        return CreateReceipt<TResult>(item, admission);
    }

    /// <summary>Waits for a queue slot. Caller cancellation applies until the work is admitted.</summary>
    /// <example><code>return await this.EnqueueAsync(Refresh, request, limits, cancellationToken);</code></example>
    protected async ValueTask<Result<BackgroundWorkReceipt<TResult>>> EnqueueAsync<TRequest, TResult>(
        BackgroundWorkOperation<TRequest, TResult> operation,
        TRequest request,
        BackgroundWorkOptions workOptions = null,
        CancellationToken cancellationToken = default)
    {
        var item = this.CreateExplicitItem(operation, request, workOptions);
        var admission = await this.AwaitAdmissionAsync(item, cancellationToken).ConfigureAwait(false);
        return CreateReceipt<TResult>(item, admission);
    }

    private WorkItem CreateExplicitItem<TRequest, TResult>(
        BackgroundWorkOperation<TRequest, TResult> operation,
        TRequest request,
        BackgroundWorkOptions workOptions)
    {
        ArgumentNullException.ThrowIfNull(operation);
        workOptions?.Validate();
        return new(operation.Name, BackgroundWorkTrigger.Explicit, workOptions,
            token => this.ExecuteScopedAsync(operation, request, token));
    }

    private static Result<BackgroundWorkReceipt<TResult>> CreateReceipt<TResult>(WorkItem item, Admission admission)
    {
        return admission switch
        {
            Admission.Accepted => Result<BackgroundWorkReceipt<TResult>>.Success(
                new(item.Status.RequestId, ReadResultAsync<TResult>(item.Completion.Task))),
            Admission.Cancelled => Result<BackgroundWorkReceipt<TResult>>.Failure(new OperationCancelledError()),
            Admission.Full => Result<BackgroundWorkReceipt<TResult>>.Failure(
                new ServiceUnavailableError("The background worker queue is full.")),
            _ => Result<BackgroundWorkReceipt<TResult>>.Failure(
                new ServiceUnavailableError("The background worker queue is unavailable.")),
        };
    }

    private static async Task<Result<TResult>> ReadResultAsync<TResult>(Task<WorkCompletion> completion)
    {
        var outcome = await completion.ConfigureAwait(false);
        return outcome.Error is { } error
            ? Result<TResult>.Failure(error)
            : (Result<TResult>)outcome.Result;
    }

    private Admission TryAdmit(WorkItem item, CancellationToken cancellationToken)
    {
        lock (this.gate)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Admission.Cancelled;
            }

            if (this.queue is null || this.lifecycle != BackgroundWorkerLifecycle.Running || this.IsStopping(CancellationToken.None))
            {
                return Admission.Unavailable;
            }

            if (!this.queue.Writer.TryWrite(item))
            {
                return Admission.Full;
            }

            item.AdmissionTimestamp = this.TimeProvider.GetTimestamp();
            item.Status = item.Status with { AdmittedAt = this.TimeProvider.GetUtcNow() };
            this.pending.Add(item.Status.RequestId, item);
            this.queueDepth++;
            return Admission.Accepted;
        }
    }

    private async ValueTask<Admission> AwaitAdmissionAsync(WorkItem item, CancellationToken cancellationToken)
    {
        Admission admission;
        try
        {
            while ((admission = this.TryAdmit(item, cancellationToken)) == Admission.Full)
            {
                if (!await this.queue.Writer.WaitToWriteAsync(cancellationToken).ConfigureAwait(false))
                {
                    admission = Admission.Unavailable;
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            admission = Admission.Cancelled;
        }

        this.metrics.RecordAdmission(item.Status.Trigger, admission);
        return admission;
    }

    private async Task ConsumeAsync(CancellationToken stoppingToken)
    {
        while (await this.queue.Reader.WaitToReadAsync(stoppingToken).ConfigureAwait(false))
        {
            WorkItem item;
            CompletedWork expired = null;
            lock (this.gate)
            {
                if (this.lifecycle != BackgroundWorkerLifecycle.Running || this.IsStopping(stoppingToken)
                    || !this.queue.Reader.TryRead(out item))
                {
                    break;
                }

                this.queueDepth--;
                if (item.Status.State == BackgroundWorkState.Completed)
                {
                    continue;
                }

                this.pending.Remove(item.Status.RequestId);
                if (item.Options?.MaxQueueAge is { } maxAge
                    && this.TimeProvider.GetElapsedTime(item.AdmissionTimestamp) >= maxAge)
                {
                    expired = this.Finish(item, new(
                        BackgroundWorkOutcome.Expired, Error: new TimeoutError("The background work expired while waiting.")));
                }
                else
                {
                    this.Claim(item);
                }
            }

            if (expired is not null)
            {
                this.PublishCompletion(expired);
            }
            else
            {
                await this.RunItemAsync(item, propagateExceptions: false).ConfigureAwait(false);
            }
        }
    }

    private void Claim(WorkItem item)
    {
        item.StartTimestamp = this.TimeProvider.GetTimestamp();
        item.Status = item.Status with { State = BackgroundWorkState.Running, StartedAt = this.TimeProvider.GetUtcNow() };
        item.BeginCancellation();
        this.active = item;
    }

    private async Task RunItemAsync(WorkItem item, bool propagateExceptions)
    {
        var token = item.CancellationToken;
        this.metrics.RecordStart(item);
        WorkCompletion completion;
        ExceptionDispatchInfo failure = null;
        try
        {
            using var deadline = item.Options?.ExecutionTimeout is { } limit ? new CancellationDeadline(limit, this.TimeProvider) : null;
            using var timeout = deadline?.Token.UnsafeRegister(
                _ => this.TryInterruptActive(item, BackgroundWorkCancellationReason.ExecutionTimeout), null);
            token.ThrowIfCancellationRequested();
            var execution = await item.ExecuteAsync(token).ConfigureAwait(false);
            var outcome = execution.Result?.IsFailure == true ? BackgroundWorkOutcome.Failed
                : execution.Partial ? BackgroundWorkOutcome.Partial : BackgroundWorkOutcome.Succeeded;
            completion = new(outcome, execution.Result, CanRetryStartup: true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            var timedOut = this.GetCancellationReason(item) == BackgroundWorkCancellationReason.ExecutionTimeout;
            completion = timedOut
                ? new(BackgroundWorkOutcome.TimedOut, Error: new TimeoutError("The background work execution timed out."))
                : new(BackgroundWorkOutcome.Cancelled, Error: new OperationCancelledError());
        }
        catch (Exception exception)
        {
            completion = new(BackgroundWorkOutcome.Failed, Error: new Error("The background work failed."));
            if (propagateExceptions)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
        }

        try
        {
            this.Complete(item, completion);
        }
        finally
        {
            item.ReleaseCancellation();
        }

        failure?.Throw();
    }

    private void Complete(WorkItem item, WorkCompletion completion)
    {
        CompletedWork work;
        lock (this.gate)
        {
            work = this.Finish(item, completion);
        }

        this.PublishCompletion(work);
    }

    // The lifecycle lock owns waiting slots, the active invocation, and terminal transitions.
    private CompletedWork Finish(WorkItem item, WorkCompletion completion)
    {
        var status = item.Status with
        {
            State = BackgroundWorkState.Completed,
            FinishedAt = this.TimeProvider.GetUtcNow(),
            Outcome = completion.Outcome,
        };
        item.Status = status;
        this.history.Add(status);
        TimeSpan? duration = null;
        if (ReferenceEquals(this.active, item))
        {
            this.active = null;
            duration = this.TimeProvider.GetElapsedTime(item.StartTimestamp);
            this.lastExecuted = status;
            this.lastWorkDuration = duration;
        }

        return new(item, status, duration, completion with
        {
            CanRetryStartup = completion.CanRetryStartup && status.CancellationReason is null,
        });
    }

    private void PublishCompletion(CompletedWork work)
    {
        work.Item.Completion.TrySetResult(work.Completion);
        this.RecordCompletion(work.Status, work.Duration);
    }

    private void RecordCompletion(BackgroundWorkStatus status, TimeSpan? duration)
    {
        try
        {
            this.metrics.RecordCompletion(status, duration);
            this.logger.Log(
                status.Outcome == BackgroundWorkOutcome.Failed ? LogLevel.Warning : LogLevel.Debug,
                "Background work finished (requestId={RequestId}, operation={Operation}, trigger={Trigger}, outcome={Outcome})",
                status.RequestId, status.OperationName, status.Trigger, status.Outcome);
        }
        catch (Exception)
        {
            // An observer failure must not stop subsequent work.
        }
    }

    private enum Admission { Accepted, Full, Cancelled, Unavailable }

    private sealed record CompletedWork(WorkItem Item, BackgroundWorkStatus Status, TimeSpan? Duration, WorkCompletion Completion);

    private readonly record struct WorkCompletion(
        BackgroundWorkOutcome Outcome, IResult Result = null, IResultError Error = null, bool CanRetryStartup = false);

    private sealed class WorkItem(
        string name,
        BackgroundWorkTrigger trigger,
        BackgroundWorkOptions options,
        Func<CancellationToken, Task<BackgroundWorkExecution>> executeAsync)
    {
        private readonly Lock cancellationGate = new();
        private CancellationTokenSource cancellation;
        private Task cancellationCallbacks = Task.CompletedTask;
        private bool cancellationReleased;

        public BackgroundWorkOptions Options { get; } = options;
        public Func<CancellationToken, Task<BackgroundWorkExecution>> ExecuteAsync { get; } = executeAsync;
        public TaskCompletionSource<WorkCompletion> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public BackgroundWorkStatus Status { get; set; } = new(Guid.NewGuid(), name, trigger, BackgroundWorkState.Pending);
        public long AdmissionTimestamp { get; set; }
        public long StartTimestamp { get; set; }
        public CancellationToken CancellationToken => this.cancellation.Token;

        public void BeginCancellation() => this.cancellation = new CancellationTokenSource();

        public void SignalCancellation()
        {
            lock (this.cancellationGate)
            {
                if (!this.cancellationReleased)
                {
                    this.cancellationCallbacks = this.cancellation.CancelAsync();
                }
            }
        }

        public void ReleaseCancellation()
        {
            Task callbacks;
            lock (this.cancellationGate)
            {
                this.cancellationReleased = true;
                callbacks = this.cancellationCallbacks;
            }

            _ = DisposeAfterCallbacksAsync(this.cancellation, callbacks);
        }

        private static async Task DisposeAfterCallbacksAsync(CancellationTokenSource source, Task callbacks)
        {
            try
            {
                await callbacks.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // A cancellation callback cannot fault the worker or the admission caller.
            }
            finally
            {
                source.Dispose();
            }
        }
    }
}
