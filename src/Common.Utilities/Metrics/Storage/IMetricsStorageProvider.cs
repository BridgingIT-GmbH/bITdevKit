// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Provides bounded storage beneath metric collection and aggregation.</summary>
/// <example><code>var state = await provider.OpenAsync(new(runId), token);</code></example>
public interface IMetricsStorageProvider : IMetricsStorageStateStore
{
    /// <summary>Claims or reconciles the current process fence.</summary>
    /// <example><code>await provider.OpenAsync(new(runId), token);</code></example>
    Task<Result<MetricsStorageState>> OpenAsync(MetricsStorageOpenRequest request, CancellationToken cancellationToken = default);

    /// <summary>Commits an idempotent bounded batch under its captured fence.</summary>
    /// <example><code>await provider.WriteBatchAsync(batch, token);</code></example>
    Task<Result<MetricsStorageWriteResult>> WriteBatchAsync(MetricsStorageBatch batch, CancellationToken cancellationToken = default);

    /// <summary>Seeks a bounded checkpoint page for an exact source.</summary>
    /// <example><code>await provider.ReadCheckpointsAsync(query, token);</code></example>
    Task<Result<MetricsStoragePage>> ReadCheckpointsAsync(MetricsCheckpointQuery query, CancellationToken cancellationToken = default);

    /// <summary>Seeks a bounded history page for an exact stream.</summary>
    /// <example><code>await provider.ReadHistoryAsync(query, token);</code></example>
    Task<Result<MetricsStoragePage>> ReadHistoryAsync(MetricsHistoryQuery query, CancellationToken cancellationToken = default);

    /// <summary>Advances the generation once for the supplied clear identity.</summary>
    /// <example><code>await provider.ClearAsync(request, token);</code></example>
    Task<Result<MetricsStorageState>> ClearAsync(MetricsStorageClearRequest request, CancellationToken cancellationToken = default);

    /// <summary>Deletes one bounded indexed candidate batch.</summary>
    /// <example><code>await provider.SweepAsync(request, token);</code></example>
    Task<Result<MetricsStorageSweepResult>> SweepAsync(MetricsStorageSweepRequest request, CancellationToken cancellationToken = default);
}
