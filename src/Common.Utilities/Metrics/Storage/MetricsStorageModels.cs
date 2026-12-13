// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Contains immutable scalar query headers and a versioned source-owned payload.</summary>
/// <example><code>var record = new MetricsStorageRecord { SourceKey = "system_metrics" };</code></example>
public record MetricsStorageRecord
{
    /// <summary>The measurement ownership category.</summary>
    /// <example><code>var value = record.OwnershipKind;</code></example>
    public MetricsOwnershipKind OwnershipKind { get; init; } = MetricsOwnershipKind.NodeRun;

    /// <summary>The opaque index identity of the complete owner.</summary>
    /// <example><code>var value = record.OwnerKey;</code></example>
    public string OwnerKey { get; init; } = string.Empty;

    /// <summary>The logical node owning process activity, otherwise empty.</summary>
    /// <example><code>var value = record.NodeId;</code></example>
    public string NodeId { get; init; } = string.Empty;

    /// <summary>The opaque exact logical-node equality key.</summary>
    /// <example><code>var value = record.NodeKey;</code></example>
    public string NodeKey { get; init; } = string.Empty;

    /// <summary>The process owning activity, otherwise empty for shared resources.</summary>
    /// <example><code>var value = record.RunId;</code></example>
    public Guid RunId { get; init; } = Guid.Empty;

    /// <summary>The opaque shared physical resource, otherwise empty.</summary>
    /// <example><code>var value = record.ResourceId;</code></example>
    public string ResourceId { get; init; } = string.Empty;

    /// <summary>The collector logical node, independent of ownership.</summary>
    /// <example><code>var value = record.CollectedByNodeId;</code></example>
    public string CollectedByNodeId { get; init; } = string.Empty;

    /// <summary>The collector process run.</summary>
    /// <example><code>var value = record.CollectedByRunId;</code></example>
    public Guid CollectedByRunId { get; init; } = Guid.Empty;

    /// <summary>The resource authority captured with this observation.</summary>
    /// <example><code>var value = record.ResourceLeaseToken;</code></example>
    public Guid ResourceLeaseToken { get; init; } = Guid.Empty;

    /// <summary>The increasing resource fence captured with this observation.</summary>
    /// <example><code>var value = record.ResourceLeaseFence;</code></example>
    public long ResourceLeaseFence { get; init; } = 0;

    /// <summary>The collection epoch used to preserve pause boundaries.</summary>
    /// <example><code>var value = record.CollectionVersion;</code></example>
    public long CollectionVersion { get; init; } = 0;

    /// <summary>The on-demand request completed by this fenced resource publication.</summary>
    /// <example><code>var value = record.CollectionRequestId;</code></example>
    public Guid? CollectionRequestId { get; init; }

    /// <summary>The retry-stable record identity.</summary>
    /// <example><code>var value = record.Id;</code></example>
    public string Id { get; init; } = string.Empty;

    /// <summary>The durable clear generation.</summary>
    /// <example><code>var value = record.Generation;</code></example>
    public long Generation { get; init; } = 1;

    /// <summary>The record purpose.</summary>
    /// <example><code>var value = record.Kind;</code></example>
    public MetricsStorageRecordKind Kind { get; init; } = MetricsStorageRecordKind.History;

    /// <summary>The registered source identity.</summary>
    /// <example><code>var value = record.SourceKey;</code></example>
    public string SourceKey { get; init; } = string.Empty;

    /// <summary>The exact query stream identity.</summary>
    /// <example><code>var value = record.StreamKey;</code></example>
    public string StreamKey { get; init; } = string.Empty;

    /// <summary>The DevKit feature name.</summary>
    /// <example><code>var value = record.Feature;</code></example>
    public string Feature { get; init; } = string.Empty;

    /// <summary>The optional instrument name.</summary>
    /// <example><code>var value = record.MetricName;</code></example>
    public string MetricName { get; init; } = string.Empty;

    /// <summary>The opaque physical store identity.</summary>
    /// <example><code>var value = record.PhysicalSourceKey;</code></example>
    public string PhysicalSourceKey { get; init; } = string.Empty;

    /// <summary>The opaque client identity.</summary>
    /// <example><code>var value = record.ClientKey;</code></example>
    public string ClientKey { get; init; } = string.Empty;

    /// <summary>The selector scope.</summary>
    /// <example><code>var value = record.ScopeKind;</code></example>
    public MetricsStorageScopeKind ScopeKind { get; init; } = MetricsStorageScopeKind.Feature;

    /// <summary>The opaque scope identity.</summary>
    /// <example><code>var value = record.ScopeKey;</code></example>
    public string ScopeKey { get; init; } = string.Empty;

    /// <summary>The original UTC Unix millisecond observation time.</summary>
    /// <example><code>var value = record.ObservedAt;</code></example>
    public long ObservedAt { get; init; } = 0;

    /// <summary>The UTC Unix millisecond expiration time.</summary>
    /// <example><code>var value = record.ExpiresAt;</code></example>
    public long ExpiresAt { get; init; } = 0;

    /// <summary>The process run that captured the record.</summary>
    /// <example><code>var value = record.WriterRunId;</code></example>
    public Guid WriterRunId { get; init; } = Guid.Empty;

    /// <summary>The monotonic revision within a run.</summary>
    /// <example><code>var value = record.CaptureSequence;</code></example>
    public long CaptureSequence { get; init; } = 0;

    /// <summary>The source payload format version.</summary>
    /// <example><code>var value = record.PayloadVersion;</code></example>
    public int PayloadVersion { get; init; } = 1;

    /// <summary>The UTF-8 payload byte count.</summary>
    /// <example><code>var value = record.PayloadBytes;</code></example>
    public int PayloadBytes { get; init; } = 0;

    /// <summary>The opaque source-owned JSON payload.</summary>
    /// <example><code>var value = record.PayloadJson;</code></example>
    public string PayloadJson { get; init; } = "{}";

    /// <summary>Gets the conservative retained-memory charge, including indexes.</summary>
    /// <example><code>var bytes = record.AccountedBytes;</code></example>
    public long AccountedBytes => HeaderBytes + (this.PayloadBytes * 2L);

    /// <summary>Bounds owner/provenance headers, scalar fields, and indexed retained references.</summary>
    /// <example><code>var charge = MetricsStorageRecord.HeaderBytes + payloadBytes * 2L;</code></example>
    public const int HeaderBytes = 4096;
}

/// <summary>Defines the supported MetricsStorageRecordKind values.</summary>
/// <example><code>var value = MetricsStorageRecordKind.Checkpoint;</code></example>
public enum MetricsStorageRecordKind
{
    /// <summary>Identifies Checkpoint records.</summary>
    Checkpoint = 1,

    /// <summary>Identifies History records.</summary>
    History = 2,

}

/// <summary>Defines the supported MetricsStorageScopeKind values.</summary>
/// <example><code>var value = MetricsStorageScopeKind.Feature;</code></example>
public enum MetricsStorageScopeKind
{
    /// <summary>Identifies Feature records.</summary>
    Feature,

    /// <summary>Identifies Client records.</summary>
    Client,

    /// <summary>Identifies Container records.</summary>
    Container,

    /// <summary>Identifies DocumentType records.</summary>
    DocumentType,

    /// <summary>Identifies Location records.</summary>
    Location,

    /// <summary>Identifies Route records.</summary>
    Route,

}

/// <summary>Stores one typed clear, writer, or resource coordination row.</summary>
/// <example><code>var state = new MetricsStorageState { WriterRunId = Guid.NewGuid() };</code></example>
public record MetricsStorageState
{
    /// <summary>The indexed coordination row category.</summary>
    /// <example><code>var value = record.Kind;</code></example>
    public MetricsStorageStateKind Kind { get; init; } = MetricsStorageStateKind.Global;

    /// <summary>The incompatible metrics schema version.</summary>
    /// <example><code>var value = record.SchemaVersion;</code></example>
    public int SchemaVersion { get; init; } = 2;

    /// <summary>The logical writer or current collector node.</summary>
    /// <example><code>var value = record.NodeId;</code></example>
    public string NodeId { get; init; } = string.Empty;

    /// <summary>The opaque resource for a resource state row.</summary>
    /// <example><code>var value = record.ResourceId;</code></example>
    public string ResourceId { get; init; } = string.Empty;

    /// <summary>The resource feature used by bounded catalog queries.</summary>
    /// <example><code>var value = record.Feature;</code></example>
    public string Feature { get; init; } = string.Empty;

    /// <summary>The current per-run or resource admission token.</summary>
    /// <example><code>var value = record.Token;</code></example>
    public Guid Token { get; init; } = Guid.Empty;

    /// <summary>The monotonically increasing resource ownership fence.</summary>
    /// <example><code>var value = record.Fence;</code></example>
    public long Fence { get; init; } = 0;

    /// <summary>The provider UTC lease expiry in Unix milliseconds.</summary>
    /// <example><code>var value = record.LeaseExpiresAt;</code></example>
    public long LeaseExpiresAt { get; init; } = 0;

    /// <summary>The last successful provider admission time.</summary>
    /// <example><code>var value = record.LastSeenAt;</code></example>
    public long LastSeenAt { get; init; } = 0;

    /// <summary>The actual process start used to order retained runs.</summary>
    /// <example><code>var value = record.ProcessStartedAt;</code></example>
    public long ProcessStartedAt { get; init; } = 0;

    /// <summary>The latest expiry of measurements referencing this metadata.</summary>
    /// <example><code>var value = record.ReferencedExpiresAt;</code></example>
    public long ReferencedExpiresAt { get; init; } = 0;

    /// <summary>The bounded metadata retention cutoff.</summary>
    /// <example><code>var value = record.KeepUntil;</code></example>
    public long KeepUntil { get; init; } = 0;

    /// <summary>The bounded metadata body, excluded from query predicates.</summary>
    /// <example><code>var value = record.MetadataJson;</code></example>
    public string MetadataJson { get; init; } = "{}";

    /// <summary>The coalesced on-demand collection request.</summary>
    /// <example><code>var value = record.PendingRequestId;</code></example>
    public Guid? PendingRequestId { get; init; } = null;

    /// <summary>The provider UTC request acceptance time.</summary>
    /// <example><code>var value = record.RequestedAt;</code></example>
    public long? RequestedAt { get; init; } = null;

    /// <summary>The bounded pending request expiry.</summary>
    /// <example><code>var value = record.RequestExpiresAt;</code></example>
    public long? RequestExpiresAt { get; init; } = null;

    /// <summary>The last successfully published request.</summary>
    /// <example><code>var value = record.CompletedRequestId;</code></example>
    public Guid? CompletedRequestId { get; init; } = null;

    /// <summary>The last fenced request completion time.</summary>
    /// <example><code>var value = record.CompletedRequestAt;</code></example>
    public long? CompletedRequestAt { get; init; } = null;

    /// <summary>The canonical typed state-row key.</summary>
    /// <example><code>var value = state.Id;</code></example>
    public string Id { get; init; } = MetricsStorageIdentity.GlobalStateId;

    /// <summary>The active generation.</summary>
    /// <example><code>var value = state.Generation;</code></example>
    public long Generation { get; init; } = 1;

    /// <summary>The active process fence.</summary>
    /// <example><code>var value = state.WriterRunId;</code></example>
    public Guid WriterRunId { get; init; } = Guid.Empty;

    /// <summary>The last confirmed clear request.</summary>
    /// <example><code>var value = state.LastClearId;</code></example>
    public Guid? LastClearId { get; init; } = null;

    /// <summary>The last successful clear time.</summary>
    /// <example><code>var value = state.ClearedAt;</code></example>
    public long? ClearedAt { get; init; } = null;

    /// <summary>The portable concurrency token.</summary>
    /// <example><code>var value = state.ConcurrencyVersion;</code></example>
    public Guid ConcurrencyVersion { get; init; } = Guid.NewGuid();

    /// <summary>Gets the opaque node equality key used instead of provider-specific text collation.</summary>
    /// <example><code>var key = record.NodeKey;</code></example>
    public string NodeKey => string.IsNullOrEmpty(this.NodeId) ? string.Empty : MetricsStorageIdentity.Hash("node", this.NodeId);

    /// <summary>Gets the indexed metadata expiry without inspecting measurement records.</summary>
    /// <example><code>var expires = record.MetadataExpiresAt;</code></example>
    public long MetadataExpiresAt => this.Kind == MetricsStorageStateKind.Global ? long.MaxValue : Math.Max(Math.Max(this.LeaseExpiresAt, this.ReferencedExpiresAt), Math.Max(this.KeepUntil, this.RequestExpiresAt ?? 0));

    /// <summary>Gets the stable metadata ordering key for indexed keyset paging.</summary>
    /// <example><code>var key = record.CatalogKey;</code></example>
    public string CatalogKey => this.Kind == MetricsStorageStateKind.RunWriter
        ? this.NodeId + ":" + (ulong.MaxValue - unchecked((ulong)(this.ProcessStartedAt ^ long.MinValue))).ToString("D20", System.Globalization.CultureInfo.InvariantCulture) + ":" + this.WriterRunId.ToString("N")
        : this.Feature + ":" + this.ResourceId;

    /// <summary>Gets the UTF-8 metadata size used before materializing a catalog page.</summary>
    /// <example><code>var bytes = record.MetadataBytes;</code></example>
    public int MetadataBytes => System.Text.Encoding.UTF8.GetByteCount(this.MetadataJson);

}

/// <summary>Opens or reconciles a provider using one process identity.</summary>
/// <param name="WriterRunId">The stable current process run.</param>
/// <param name="Node">The shared descriptor for this execution.</param>
/// <param name="WriterToken">The retry-stable writer admission token.</param>
/// <example><code>var type = typeof(MetricsStorageOpenRequest);</code></example>
public record MetricsStorageOpenRequest(Guid WriterRunId, NodeRun Node = null, Guid WriterToken = default)
{
    /// <summary>Gets the optional local health report captured for this writer renewal.</summary>
    /// <example><code>var report = request.HealthReport;</code></example>
    public MetricsHealthReport HealthReport { get; init; }
}

/// <summary>Owns a retry-stable write batch.</summary>
/// <param name="WriterRunId">The active run.</param>
/// <param name="Generation">The captured generation.</param>
/// <param name="Records">The immutable bounded records.</param>
/// <param name="WriterToken">The exact admitted process writer token.</param>
/// <example><code>var type = typeof(MetricsStorageBatch);</code></example>
public record MetricsStorageBatch(Guid WriterRunId, long Generation, IReadOnlyList<MetricsStorageRecord> Records, Guid WriterToken = default);

/// <summary>Advances the durable clear boundary.</summary>
/// <param name="WriterRunId">The active run.</param>
/// <param name="Generation">The expected generation.</param>
/// <param name="ClearId">The idempotent clear request.</param>
/// <param name="Now">The clear UTC time.</param>
/// <param name="WriterToken">The exact admitted process writer token.</param>
/// <example><code>var type = typeof(MetricsStorageClearRequest);</code></example>
public record MetricsStorageClearRequest(Guid WriterRunId, long Generation, Guid ClearId, long Now, Guid WriterToken = default);

/// <summary>Selects one bounded maintenance batch.</summary>
/// <param name="Generation">The active generation.</param>
/// <param name="Now">The fixed UTC expiration cutoff.</param>
/// <param name="Take">The maximum candidates.</param>
/// <param name="Retired">Whether to sweep retired generations.</param>
/// <example><code>var type = typeof(MetricsStorageSweepRequest);</code></example>
public record MetricsStorageSweepRequest(long Generation, long Now, int Take, bool Retired);

/// <summary>Seeks a source checkpoint page.</summary>
/// <param name="Generation">The active generation.</param>
/// <param name="SourceKey">The exact source.</param>
/// <param name="Now">The expiration cutoff.</param>
/// <param name="Take">The maximum examined candidates.</param>
/// <param name="Cursor">The opaque continuation.</param>
/// <param name="OwnershipKind">The optional ownership category.</param>
/// <param name="NodeId">The optional exact logical node.</param>
/// <param name="RunId">The optional exact process run.</param>
/// <param name="ResourceId">The optional exact shared resource.</param>
/// <example><code>var type = typeof(MetricsCheckpointQuery);</code></example>
public record MetricsCheckpointQuery(long Generation, string SourceKey, long Now, int Take = 256, string Cursor = null, MetricsOwnershipKind? OwnershipKind = null, string NodeId = null, Guid? RunId = null, string ResourceId = null)
{
    /// <summary>Limits the accounted record bytes admitted from this page to the caller's remaining query allowance.</summary>
    /// <example><code>var bounded = query with { RemainingBytes = options.QueryCacheBytes - bytes };</code></example>
    public long RemainingBytes { get; init; } = long.MaxValue;
}

/// <summary>Seeks actual historical observations newest first.</summary>
/// <param name="Generation">The active generation.</param>
/// <param name="StreamKey">The exact stream.</param>
/// <param name="Now">The expiration cutoff.</param>
/// <param name="Take">The maximum examined candidates.</param>
/// <param name="Cursor">The opaque continuation.</param>
/// <param name="From">The inclusive observation cutoff.</param>
/// <param name="To">The inclusive observation ceiling.</param>
/// <example><code>var type = typeof(MetricsHistoryQuery);</code></example>
public record MetricsHistoryQuery(long Generation, string StreamKey, long Now, int Take = 256, string Cursor = null, long? From = null, long? To = null)
{
    /// <summary>Limits the accounted record bytes admitted from this page to the caller's remaining query allowance.</summary>
    /// <example><code>var bounded = query with { RemainingBytes = options.QueryCacheBytes - bytes };</code></example>
    public long RemainingBytes { get; init; } = long.MaxValue;
}

/// <summary>Returns one bounded query page.</summary>
/// <param name="Records">The detached visible observations.</param>
/// <param name="Cursor">The next opaque cursor.</param>
/// <param name="HasMore">Whether more candidates exist.</param>
/// <param name="Examined">The bounded candidate count.</param>
/// <example><code>var type = typeof(MetricsStoragePage);</code></example>
public record MetricsStoragePage(IReadOnlyList<MetricsStorageRecord> Records, string Cursor, bool HasMore, int Examined)
{
    /// <summary>Indicates that the store evicted potentially matching history to stay within capacity.</summary>
    /// <example><code>var partial = page.CapacityLimited;</code></example>
    public bool CapacityLimited { get; init; }

    /// <summary>Indicates that the next visible record exceeded the remaining query allowance.</summary>
    /// <example><code>if (page.BudgetLimited) reasons.Add("budget");</code></example>
    public bool BudgetLimited { get; init; }
}

/// <summary>Reports an atomic write result.</summary>
/// <param name="Accepted">The committed observations.</param>
/// <param name="Duplicates">The retry duplicates.</param>
/// <param name="Expired">The expired observations.</param>
/// <param name="Rejected">The obsolete revisions.</param>
/// <example><code>var type = typeof(MetricsStorageWriteResult);</code></example>
public record MetricsStorageWriteResult(int Accepted, int Duplicates, int Expired, int Rejected);

/// <summary>Reports one maintenance batch.</summary>
/// <param name="Deleted">The deleted records.</param>
/// <param name="HasMore">Whether another bounded continuation is needed.</param>
/// <param name="MetadataDeleted">The bounded number of expired metadata rows removed.</param>
/// <example><code>var type = typeof(MetricsStorageSweepResult);</code></example>
public record MetricsStorageSweepResult(int Deleted, bool HasMore, int MetadataDeleted = 0);

/// <summary>Exposes detached persistence health without backend I/O.</summary>
/// <param name="Provider">The selected provider type.</param>
/// <param name="Restoration">The cached recovery state.</param>
/// <param name="Generation">The active generation.</param>
/// <param name="Pending">The charged records.</param>
/// <param name="PendingBytes">The charged bytes.</param>
/// <param name="Dropped">The reported loss.</param>
/// <param name="LastFlush">The last committed flush.</param>
/// <param name="Failure">The safe failure reason.</param>
/// <param name="Expired">The observations expired before persistence.</param>
/// <param name="Rejected">The observations rejected during admission.</param>
/// <param name="Evicted">The observations evicted by memory retention limits.</param>
/// <param name="InFlight">The selected and retrying observations.</param>
/// <param name="InFlightBytes">The charged active-batch bytes.</param>
/// <example><code>var type = typeof(MetricsStorageStatus);</code></example>
public record MetricsStorageStatus(string Provider, string Restoration, long Generation, int Pending, long PendingBytes, long Dropped, DateTimeOffset? LastFlush, string Failure, long Expired = 0, long Rejected = 0, long Evicted = 0, int InFlight = 0, long InFlightBytes = 0)
{
    /// <summary>Gets the earliest admission time among pending and in-flight records.</summary>
    /// <example><code>var since = status.OldestPendingAtUtc;</code></example>
    public DateTimeOffset? OldestPendingAtUtc { get; init; }

    /// <summary>Gets the number of failed storage operations in the current run and clear generation.</summary>
    /// <example><code>var failures = status.FailureCount;</code></example>
    public long FailureCount { get; init; }

    /// <summary>Gets the most recent storage failure time, including a failure that has since recovered.</summary>
    /// <example><code>var last = status.LastFailureAtUtc;</code></example>
    public DateTimeOffset? LastFailureAtUtc { get; init; }

    /// <summary>Gets the safe reason code for the most recent storage failure.</summary>
    /// <example><code>var reason = status.LastFailureReason;</code></example>
    public string LastFailureReason { get; init; }

    /// <summary>Gets the last time the writer observed a new loss before persistence.</summary>
    /// <example><code>var loss = status.LastLossAtUtc;</code></example>
    public DateTimeOffset? LastLossAtUtc { get; init; }

    /// <summary>Gets whether a successful writer cycle has yet to drain the queue without another loss.</summary>
    /// <example><code>var recovering = status.HasUnresolvedLoss;</code></example>
    public bool HasUnresolvedLoss { get; init; }

    /// <summary>Gets whether writer admission failed and no usable session remains.</summary>
    /// <example><code>var unavailable = status.ProviderUnavailable;</code></example>
    public bool ProviderUnavailable { get; init; }

    /// <summary>Gets the current writer health, evaluated independently of collection.</summary>
    /// <example><code>var state = status.Health;</code></example>
    public MetricsHealthState Health { get; init; }
}
