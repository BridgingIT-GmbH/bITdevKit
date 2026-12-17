// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading.Channels;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

public abstract partial class BackgroundWorkerService
{
    // Keep at most this many lifecycle events waiting behind an observer.
    private readonly Channel<WorkDiagnostic> workDiagnostics = Channel.CreateBounded<WorkDiagnostic>(
        new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            AllowSynchronousContinuations = false,
        });

    /// <summary>Reads the worker lifecycle, queue state, and latest executed work outcome.</summary>
    /// <example><code>var ready = worker.GetStatus().Health == HealthStatus.Healthy;</code></example>
    public BackgroundWorkerServiceStatus GetStatus()
    {
        lock (this.gate)
        {
            var lifecycle = this.lifecycle;
            if (lifecycle == BackgroundWorkerLifecycle.NotStarted && this.hasCustomExecution && this.ExecuteTask is { } execution)
            {
                lifecycle = execution.Status switch
                {
                    TaskStatus.Faulted => BackgroundWorkerLifecycle.Faulted,
                    TaskStatus.Canceled => BackgroundWorkerLifecycle.Stopped,
                    TaskStatus.RanToCompletion => BackgroundWorkerLifecycle.Completed,
                    _ => BackgroundWorkerLifecycle.Running,
                };
            }

            return new(
                this.GetType(),
                lifecycle,
                lifecycle == BackgroundWorkerLifecycle.Running,
                lifecycle switch
                {
                    BackgroundWorkerLifecycle.NotStarted or BackgroundWorkerLifecycle.Starting or BackgroundWorkerLifecycle.Stopping => HealthStatus.Degraded,
                    BackgroundWorkerLifecycle.Running => HealthStatus.Healthy,
                    BackgroundWorkerLifecycle.Faulted => HealthStatus.Unhealthy,
                    _ => null,
                },
                this.options.Schedule,
                this.startupWorkCompleted,
                this.queue is not null,
                this.queue is not null ? this.queueDepth : null,
                this.options.QueueCapacity,
                this.active is null ? 0 : 1,
                this.active?.Status.StartedAt,
                this.lastExecuted?.FinishedAt,
                this.lastWorkDuration,
                this.lastExecuted?.Outcome);
        }
    }

    private WorkLogScope BeginWorkLogScope(BackgroundWorkStatus status)
    {
        try
        {
            return new(this.logger.BeginScope(new Dictionary<string, object> { [CorrelationId.HeaderName] = status.CorrelationId }));
        }
        catch (Exception)
        {
            // A logging provider must not prevent the invocation from running.
            return default;
        }
    }

    private void LogWorkerError(Exception exception, string failure)
    {
        try
        {
            this.logger.LogError(exception, "Background worker {Failure} (worker={Worker})", failure, this.GetType().Name);
        }
        catch (Exception)
        {
            // A logging failure must not change the worker's fault policy or interrupt shutdown.
        }
    }

    private async Task PublishWorkDiagnosticsAsync()
    {
        await foreach (var diagnostic in this.workDiagnostics.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                var status = diagnostic.Status;
                using var correlation = CorrelationId.BeginScope(status.CorrelationId);
                using var logScope = this.BeginWorkLogScope(status);
                if (diagnostic.Exception is { } exception)
                {
                    this.LogWorkerError(exception, "operation failed");
                }

                if (status.State == BackgroundWorkState.Completed)
                {
                    this.metrics.RecordCompletion(status, diagnostic.Duration);
                }

                // A successful poll can be empty. Workers log the work they actually performed.
                var level = status.Trigger == BackgroundWorkTrigger.Periodic && status.Outcome is null or BackgroundWorkOutcome.Succeeded
                    ? LogLevel.Trace
                    : LogLevel.Debug;
                if (!this.logger.IsEnabled(level))
                {
                    continue;
                }

                if (status.State == BackgroundWorkState.Completed)
                {
                    this.logger.Log(level,
                        "Background work finished (requestId={RequestId}, operation={Operation}, trigger={Trigger}, outcome={Outcome})",
                        status.RequestId, status.OperationName, status.Trigger, status.Outcome);
                }
                else
                {
                    this.logger.Log(level,
                        "Background work started (requestId={RequestId}, operation={Operation}, trigger={Trigger})",
                        status.RequestId, status.OperationName, status.Trigger);
                }
            }
            catch (Exception)
            {
                // An observer failure must not stop further diagnostics.
            }
        }
    }

    private readonly record struct WorkDiagnostic(BackgroundWorkStatus Status, TimeSpan? Duration = null, Exception Exception = null);

    private readonly struct WorkLogScope(IDisposable scope) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                scope?.Dispose();
            }
            catch (Exception)
            {
                // Disposing a log scope must not change the handler's result.
            }
        }
    }

    private sealed class WorkerMetrics : IDisposable
    {
        private readonly BackgroundWorkerService worker;
        private readonly string serviceName;
        private readonly Meter meter = new(Metrics.MeterName);
        private readonly Counter<long> completed;
        private readonly Counter<long> admissions;
        private readonly Histogram<double> duration;
        private readonly Histogram<double> queueWait;

        public WorkerMetrics(BackgroundWorkerService worker)
        {
            this.worker = worker;
            this.serviceName = worker.GetType().Name;
            this.completed = this.meter.CreateCounter<long>("bdk_background_worker_completed");
            this.duration = this.meter.CreateHistogram<double>("bdk_background_worker_duration", "ms");
            this.meter.CreateObservableGauge("bdk_background_worker_active",
                () => new Measurement<int>(worker.GetStatus().ActiveWorkCount, this.ServiceTag()));
            if (worker.queue is not null)
            {
                this.admissions = this.meter.CreateCounter<long>("bdk_background_worker_queue_admissions");
                this.queueWait = this.meter.CreateHistogram<double>("bdk_background_worker_queue_wait", "ms");
                this.meter.CreateObservableGauge("bdk_background_worker_queue_depth",
                    () => new Measurement<int>(worker.GetStatus().QueueDepth.GetValueOrDefault(), this.ServiceTag()));
                this.meter.CreateObservableGauge("bdk_background_worker_queue_capacity",
                    () => new Measurement<int>(worker.options.QueueCapacity.GetValueOrDefault(), this.ServiceTag()));
            }
        }

        public void RecordAdmission(BackgroundWorkTrigger trigger, Admission admission)
        {
            try
            {
                this.admissions?.Add(1, this.Tags(trigger, admission.ToString().ToLowerInvariant()));
            }
            catch (Exception)
            {
                // A listener must not change admission.
            }
        }

        public void RecordStart(WorkItem item)
        {
            if (item.Status.AdmittedAt is null)
            {
                return;
            }

            try
            {
                var elapsed = this.worker.TimeProvider.GetElapsedTime(item.AdmissionTimestamp, item.StartTimestamp);
                this.queueWait.Record(elapsed.TotalMilliseconds, this.Tags(item.Status.Trigger, "started"));
            }
            catch (Exception)
            {
                // A listener must not prevent work from starting.
            }
        }

        public void RecordCompletion(BackgroundWorkStatus status, TimeSpan? duration)
        {
            var tags = this.Tags(status.Trigger, status.Outcome.ToString().ToLowerInvariant());
            this.completed.Add(1, tags);
            if (duration is { } elapsed)
            {
                this.duration.Record(elapsed.TotalMilliseconds, tags);
            }
        }

        public void Dispose() => this.meter.Dispose();

        private KeyValuePair<string, object> ServiceTag() => new("service", this.serviceName);

        private TagList Tags(BackgroundWorkTrigger trigger, string outcome) => new()
        {
            this.ServiceTag(),
            new("trigger", trigger.ToString().ToLowerInvariant()),
            new("outcome", outcome),
        };
    }
}
