// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Diagnostics.HealthChecks;

public abstract partial class BackgroundWorkerService
{
    /// <summary>Reads the worker lifecycle, queue state, and latest executed work outcome.</summary>
    /// <example><code>var ready = worker.GetStatus().Health == HealthStatus.Healthy;</code></example>
    public BackgroundWorkerServiceStatus GetStatus()
    {
        lock (this.gate)
        {
            return new(
                this.GetType(),
                this.lifecycle,
                this.lifecycle == BackgroundWorkerLifecycle.Running,
                this.lifecycle switch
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
            this.completed = this.meter.CreateCounter<long>("bdk.background.worker.completed");
            this.duration = this.meter.CreateHistogram<double>("bdk.background.worker.duration", "ms");
            this.meter.CreateObservableGauge("bdk.background.worker.active",
                () => new Measurement<int>(worker.GetStatus().ActiveWorkCount, this.ServiceTag()));
            if (worker.queue is not null)
            {
                this.admissions = this.meter.CreateCounter<long>("bdk.background.worker.queue.admissions");
                this.queueWait = this.meter.CreateHistogram<double>("bdk.background.worker.queue.wait", "ms");
                this.meter.CreateObservableGauge("bdk.background.worker.queue.depth",
                    () => new Measurement<int>(worker.GetStatus().QueueDepth.GetValueOrDefault(), this.ServiceTag()));
                this.meter.CreateObservableGauge("bdk.background.worker.queue.capacity",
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
