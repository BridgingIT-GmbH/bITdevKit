// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

public abstract partial class BackgroundWorkerService
{
    /// <summary>Reads waiting work, the current invocation, and retained terminal metadata.</summary>
    /// <example><code>var recent = worker.GetWorkSnapshot().Recent;</code></example>
    public BackgroundWorkSnapshot GetWorkSnapshot()
    {
        lock (this.gate)
        {
            return new(
                Array.AsReadOnly(this.pending.Values.Select(static item => item.Status).ToArray()),
                this.active?.Status,
                Array.AsReadOnly(this.ReadHistory().ToArray()));
        }
    }

    /// <summary>Reads status for an admitted, active, or recently completed invocation.</summary>
    /// <returns>The work status, or null when the ID is unknown or has been evicted.</returns>
    /// <example><code>var state = worker.GetWorkStatus(receipt.RequestId);</code></example>
    public BackgroundWorkStatus GetWorkStatus(Guid requestId)
    {
        lock (this.gate)
        {
            if (this.active?.Status.RequestId == requestId)
            {
                return this.active.Status;
            }

            return this.pending.TryGetValue(requestId, out var item)
                ? item.Status
                : this.ReadHistory().FirstOrDefault(status => status.RequestId == requestId);
        }
    }

    /// <summary>Cancels a waiting invocation or requests cooperative cancellation of active work.</summary>
    /// <returns>True when this call accepted the cancellation request.</returns>
    /// <example><code>worker.TryCancelWork(receipt.RequestId);</code></example>
    public bool TryCancelWork(Guid requestId)
    {
        WorkItem running = null;
        CompletedWork cancelled = null;
        lock (this.gate)
        {
            if (this.active?.Status.RequestId == requestId)
            {
                running = this.MarkActiveCancellation(this.active, BackgroundWorkCancellationReason.Requested);
            }
            else if (this.pending.Remove(requestId, out var item))
            {
                cancelled = this.CancelPending(item, BackgroundWorkCancellationReason.Requested);
            }
        }

        running?.SignalCancellation();
        if (cancelled is not null)
        {
            this.PublishCompletion(cancelled);
        }

        return running is not null || cancelled is not null;
    }

    private IReadOnlyList<BackgroundWorkStatus> ReadHistory() =>
        this.history.Query(DateTimeOffset.MinValue, DateTimeOffset.MaxValue, Math.Max(1, this.history.Capacity));

    private BackgroundWorkCancellationReason? GetCancellationReason(WorkItem item)
    {
        lock (this.gate)
        {
            return item.Status.CancellationReason;
        }
    }

    private void TryInterruptActive(WorkItem item, BackgroundWorkCancellationReason reason)
    {
        WorkItem running;
        lock (this.gate)
        {
            running = this.MarkActiveCancellation(item, reason);
        }

        running?.SignalCancellation();
    }

    private WorkItem MarkActiveCancellation(WorkItem item, BackgroundWorkCancellationReason reason)
    {
        if (item is null || !ReferenceEquals(this.active, item) || item.Status.CancellationReason is not null)
        {
            return null;
        }

        item.Status = item.Status with { CancellationReason = reason };
        return item;
    }

    private CompletedWork CancelPending(WorkItem item, BackgroundWorkCancellationReason reason)
    {
        item.Status = item.Status with { CancellationReason = reason };
        return this.Finish(item, new(BackgroundWorkOutcome.Cancelled, Error: new OperationCancelledError()));
    }

    private void CloseAdmission()
    {
        WorkItem running;
        List<BackgroundWorkStatus> cancelled = null;
        lock (this.gate)
        {
            this.lifecycle = this.lifecycle switch
            {
                BackgroundWorkerLifecycle.Starting or BackgroundWorkerLifecycle.Running => BackgroundWorkerLifecycle.Stopping,
                BackgroundWorkerLifecycle.NotStarted => BackgroundWorkerLifecycle.Stopped,
                _ => this.lifecycle,
            };
            this.queue?.Writer.TryComplete();
            running = this.MarkActiveCancellation(this.active, BackgroundWorkCancellationReason.Shutdown);
            if (this.queue is not null)
            {
                while (this.queue.Reader.TryRead(out var item))
                {
                    this.queueDepth--;
                    if (this.pending.Remove(item.Status.RequestId))
                    {
                        var completion = this.CancelPending(item, BackgroundWorkCancellationReason.Shutdown);
                        item.Completion.TrySetResult(completion.Completion);
                        cancelled ??= [];
                        cancelled.Add(completion.Status);
                    }
                }
            }
        }

        running?.SignalCancellation();
        if (cancelled is not null)
        {
            // Shutdown drains the queue once. Keep only status metadata in the deferred diagnostics.
            ThreadPool.UnsafeQueueUserWorkItem(static batch =>
            {
                foreach (var work in batch.Cancelled)
                {
                    batch.Worker.RecordCompletion(work, duration: null);
                }
            }, (Worker: this, Cancelled: cancelled), preferLocal: false);
        }
    }
}
