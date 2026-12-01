// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Storage;

/// <summary>Submits bounded maintenance work to the hosted document storage worker.</summary>
/// <example><code>var queue = services.GetRequiredService&lt;IDocumentStorageMaintenanceQueue&gt;();</code></example>
public interface IDocumentStorageMaintenanceQueue
{
    /// <summary>Attempts to submit a bounded query-based deletion for the named typed client.</summary>
    /// <typeparam name="T">The type handled by the named client.</typeparam>
    /// <param name="request">The target, query, and deletion limits.</param>
    /// <returns>A receipt on admission, or a failure if the request is invalid or the queue is unavailable.</returns>
    /// <example><code>var admitted = queue.EnqueueDeleteByQuery(new DocumentDeleteByQueryMaintenanceRequest&lt;Report&gt;("archive", query, new() { MaxItems = 100 }));</code></example>
    Result<BackgroundWorkReceipt<DocumentBatchResult<DocumentKey>>> EnqueueDeleteByQuery<T>(
        DocumentDeleteByQueryMaintenanceRequest<T> request) where T : class, new();

    /// <summary>Attempts to submit an expiration sweep across the configured retention-capable document clients.</summary>
    /// <param name="workOptions">Optional waiting and execution deadlines.</param>
    /// <returns>A receipt on admission, or a failure if the queue is unavailable.</returns>
    /// <example><code>var admitted = queue.EnqueueRetentionSweep();</code></example>
    Result<BackgroundWorkReceipt<IReadOnlyList<DocumentRetentionSweepResult>>> EnqueueRetentionSweep(BackgroundWorkOptions workOptions = null);
}
