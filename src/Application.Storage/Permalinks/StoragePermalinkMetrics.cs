// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Storage;

using BridgingIT.DevKit.Common;

/// <summary>
/// Emits low-cardinality Storage Permalink metrics.
/// </summary>
/// <example>
/// <code>
/// var metrics = new StoragePermalinkMetrics(metricsService);
/// </code>
/// </example>
public sealed class StoragePermalinkMetrics
{
    /// <summary>
    /// The OpenTelemetry meter name.
    /// </summary>
    public const string MeterName = Metrics.MeterName;

    private const string OperationsName = "bdk_storagepermalinks_operations";
    private const string OperationDurationName = "bdk_storagepermalinks_operation_duration";
    private const string DownloadsName = "bdk_storagepermalinks_downloads";
    private const string DownloadDurationName = "bdk_storagepermalinks_download_duration";
    private const string SyncEventsName = "bdk_storagepermalinks_sync_events";
    private const string SyncDurationName = "bdk_storagepermalinks_sync_duration";
    private const string SyncRetriesName = "bdk_storagepermalinks_sync_retries";
    private const string QueueDepthName = "bdk_storagepermalinks_sync_queue_depth";
    private readonly IMetricsService metricsService;
    private long queueDepth;

    /// <summary>
    /// Initializes permalink metrics.
    /// </summary>
    public StoragePermalinkMetrics(IMetricsService metricsService = null)
    {
        this.metricsService = metricsService;
        this.metricsService?.SetGauge(QueueDepthName, 0);
    }

    /// <summary>
    /// Starts an operation timing measurement.
    /// </summary>
    public MetricsTimestamp Start() => this.metricsService?.StartTimestamp() ?? default;

    /// <summary>
    /// Records one completed registry or maintenance operation.
    /// </summary>
    public void RecordOperation(string operation, MetricsTimestamp started, IResult result, StorageResourceKind? kind = null, string provider = null) =>
        this.Record(OperationsName, OperationDurationName, operation, started, Outcome(result), kind, provider);

    /// <summary>
    /// Records one permalink download request.
    /// </summary>
    public void RecordDownload(MetricsTimestamp started, string outcome, StorageResourceKind? kind = null)
    {
        var tags = Tags("download", outcome, kind, null);
        this.metricsService?.AddCounter(DownloadsName, tags: tags);
        if (this.metricsService?.IsTimestampValid(started) == true) this.metricsService.RecordHistogram(
            DownloadDurationName,
            started.Elapsed.TotalMilliseconds,
            "ms",
            tags);
    }

    /// <summary>
    /// Records a synchronization event state.
    /// </summary>
    public void RecordSync(StorageResourceChangedNotification notification, string outcome, MetricsTimestamp? started = null, string provider = null)
    {
        var tags = Tags(notification.ChangeKind.ToString().ToLowerInvariant(), outcome, notification.Location.Kind, provider);
        this.metricsService?.AddCounter(SyncEventsName, tags: tags);
        if (started.HasValue)
        {
            if (this.metricsService?.IsTimestampValid(started.Value) == true) this.metricsService.RecordHistogram(
                SyncDurationName,
                started.Value.Elapsed.TotalMilliseconds,
                "ms",
                tags);
        }
    }

    /// <summary>
    /// Records a synchronization retry.
    /// </summary>
    public void RecordRetry(StorageResourceChangedNotification notification, string provider = null) =>
        this.metricsService?.AddCounter(
            SyncRetriesName,
            tags: Tags(notification.ChangeKind.ToString().ToLowerInvariant(), "retry", notification.Location.Kind, provider));

    /// <summary>
    /// Increments the queued-event gauge.
    /// </summary>
    public void IncrementQueueDepth()
    {
        var value = Interlocked.Increment(ref this.queueDepth);
        this.metricsService?.SetGauge(QueueDepthName, value);
    }

    /// <summary>
    /// Decrements the queued-event gauge.
    /// </summary>
    public void DecrementQueueDepth()
    {
        var value = Interlocked.Decrement(ref this.queueDepth);
        this.metricsService?.SetGauge(QueueDepthName, value);
    }

    private void Record(
        string counterName,
        string histogramName,
        string operation,
        MetricsTimestamp started,
        string outcome,
        StorageResourceKind? kind,
        string provider)
    {
        var tags = Tags(operation, outcome, kind, provider);
        this.metricsService?.AddCounter(counterName, tags: tags);
        if (this.metricsService?.IsTimestampValid(started) == true) this.metricsService.RecordHistogram(
            histogramName,
            started.Elapsed.TotalMilliseconds,
            "ms",
            tags);
    }

    private static MetricTag[] Tags(
        string operation,
        string outcome,
        StorageResourceKind? kind,
        string provider)
    {
        var tags = new List<MetricTag>
        {
            new("operation", operation),
            new("outcome", outcome),
        };

        if (kind.HasValue)
        {
            tags.Add(new("storage.kind", kind.Value.ToString().ToLowerInvariant()));
        }

        if (!string.IsNullOrWhiteSpace(provider))
        {
            tags.Add(new("registry.provider", provider.ToLowerInvariant()));
        }

        return [.. tags];
    }

    private static string Outcome(IResult result) => result switch
    {
        { IsSuccess: true } => "success",
        _ when result.Errors.Any(x => x is StoragePermalinkNotFoundError) => "not_found",
        _ when result.Errors.Any(x => x is StoragePermalinkConflictError) => "conflict",
        _ when result.Errors.Any(x => x is OperationCancelledError) => "cancelled",
        _ => "failure"
    };
}
