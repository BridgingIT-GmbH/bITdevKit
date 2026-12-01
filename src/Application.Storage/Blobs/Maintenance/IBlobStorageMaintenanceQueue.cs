// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Storage;

/// <summary>Submits bounded maintenance work to the hosted blob storage worker.</summary>
/// <example><code>var queue = services.GetRequiredService&lt;IBlobStorageMaintenanceQueue&gt;();</code></example>
public interface IBlobStorageMaintenanceQueue
{
    /// <summary>Attempts to submit a bounded prefix deletion for the named store.</summary>
    /// <param name="request">The target and deletion limits.</param>
    /// <returns>A receipt on admission, or a failure if the request is invalid or the queue is unavailable.</returns>
    /// <example><code>var admitted = queue.EnqueueBlobDeletePrefix(new("reports", "exports", "temp/", new() { MaxItems = 100 }));</code></example>
    Result<BackgroundWorkReceipt<BlobDeletePrefixResult>> EnqueueBlobDeletePrefix(BlobDeletePrefixMaintenanceRequest request);

    /// <summary>Attempts to submit an expiration sweep across the configured retention-capable blob stores.</summary>
    /// <param name="workOptions">Optional waiting and execution deadlines.</param>
    /// <returns>A receipt on admission, or a failure if the queue is unavailable.</returns>
    /// <example><code>var admitted = queue.EnqueueRetentionSweep();</code></example>
    Result<BackgroundWorkReceipt<BlobRetentionSweepSummary>> EnqueueRetentionSweep(BackgroundWorkOptions workOptions = null);
}
