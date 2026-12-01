namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

using System.Net;

/// <summary>Submits on-demand requests to the hosted log maintenance worker.</summary>
/// <example><code>var result = queue.TryEnqueue(cutoff, archive: true, batchSize: 1000, delayInterval: TimeSpan.Zero);</code></example>
public class LogEntryMaintenanceQueue
{
    private readonly Lock gate = new();
    private readonly Queue<(DateTimeOffset OlderThan, bool Archive, int BatchSize, TimeSpan DelayInterval)> standalone;
    private Func<DateTimeOffset?, DateTimeOffset?, int, TimeSpan, Result<BackgroundWorkReceipt<long>>> submit;

    /// <summary>Creates a queue that accepts requests for a standalone consumer until a hosted worker binds to it.</summary>
    /// <example><code>var queue = new LogEntryMaintenanceQueue();</code></example>
    public LogEntryMaintenanceQueue()
        : this(standalone: true)
    {
    }

    private LogEntryMaintenanceQueue(bool standalone)
    {
        this.standalone = standalone ? new() : null;
    }

    /// <summary>Creates a submission queue that requires an available hosted worker.</summary>
    /// <example><code>var queue = LogEntryMaintenanceQueue.CreateForHostedWorker();</code></example>
    public static LogEntryMaintenanceQueue CreateForHostedWorker() => new(standalone: false);

    /// <summary>Submits an archive or delete request to the standalone queue or to the bound hosted worker.</summary>
    /// <exception cref="HttpRequestException">The hosted worker cannot accept the request.</exception>
    /// <example><code>queue.Enqueue(cutoff, archive: true, batchSize: 1000, delayInterval: TimeSpan.Zero);</code></example>
    public void Enqueue(DateTimeOffset olderThan, bool archive, int batchSize, TimeSpan delayInterval)
    {
        lock (this.gate)
        {
            if (this.submit is null && this.standalone is not null)
            {
                this.standalone.Enqueue((olderThan, archive, batchSize, delayInterval));
                return;
            }
        }

        EnsureAccepted(this.TryEnqueue(olderThan, archive, batchSize, delayInterval));
    }

    /// <summary>Removes the next request buffered by a standalone queue before it was bound to a worker.</summary>
    /// <returns>True when a standalone request was returned.</returns>
    /// <example><code>if (queue.TryDequeue(out var request)) { await ProcessAsync(request); }</code></example>
    public bool TryDequeue(out (DateTimeOffset OlderThan, bool Archive, int BatchSize, TimeSpan DelayInterval) request)
    {
        lock (this.gate)
        {
            request = default;
            return this.standalone?.TryDequeue(out request) == true;
        }
    }

    /// <summary>Attempts to admit an archive or delete request and returns its completion receipt.</summary>
    /// <example><code>var receipt = queue.TryEnqueue(cutoff, archive: true, batchSize: 1000, delayInterval: TimeSpan.Zero);</code></example>
    public Result<BackgroundWorkReceipt<long>> TryEnqueue(DateTimeOffset olderThan, bool archive, int batchSize, TimeSpan delayInterval) =>
        this.Submit(archive ? olderThan : null, archive ? null : olderThan, batchSize, delayInterval);

    /// <summary>Admits archive followed by delete as a single request.</summary>
    /// <example><code>queue.EnqueuePurge(cutoff, batchSize: 1000, delayInterval: TimeSpan.Zero);</code></example>
    public void EnqueuePurge(DateTimeOffset olderThan, int batchSize, TimeSpan delayInterval)
    {
        EnsureAccepted(this.TryEnqueuePurge(olderThan, batchSize, delayInterval));
    }

    /// <summary>Attempts to admit a purge and returns the receipt for both phases.</summary>
    /// <example><code>var result = queue.TryEnqueuePurge(cutoff, 1000, TimeSpan.Zero);</code></example>
    public Result<BackgroundWorkReceipt<long>> TryEnqueuePurge(DateTimeOffset olderThan, int batchSize, TimeSpan delayInterval) =>
        this.Submit(olderThan, olderThan, batchSize, delayInterval);

    internal void Bind(Func<DateTimeOffset?, DateTimeOffset?, int, TimeSpan, Result<BackgroundWorkReceipt<long>>> handler)
    {
        lock (this.gate)
        {
            if (this.submit is not null)
            {
                throw new InvalidOperationException("The log maintenance queue already has a worker.");
            }

            Volatile.Write(ref this.submit, handler);
        }
    }

    private Result<BackgroundWorkReceipt<long>> Submit(DateTimeOffset? archive, DateTimeOffset? delete, int batchSize, TimeSpan delayInterval) =>
        Volatile.Read(ref this.submit)?.Invoke(archive, delete, Math.Max(1, batchSize), delayInterval)
        ?? Result<BackgroundWorkReceipt<long>>.Failure(new ServiceUnavailableError("The log maintenance worker is unavailable."));

    private static void EnsureAccepted(Result<BackgroundWorkReceipt<long>> result)
    {
        if (result.IsFailure)
        {
            throw new HttpRequestException(result.Errors.First().Message, null, HttpStatusCode.ServiceUnavailable);
        }
    }
}
