// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.EntityFramework.Metrics;

using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using BridgingIT.DevKit.Common;
using Microsoft.EntityFrameworkCore;

/// <summary>Maps __Metrics_Records entirely through entity annotations.</summary>
/// <example><code>public DbSet&lt;MetricsRecordEntity&gt; MetricsRecords => this.Set&lt;MetricsRecordEntity&gt;();</code></example>
[Table("__Metrics_Records")]
[Index(nameof(Generation), nameof(Kind), nameof(StreamKey), nameof(ObservedAt), nameof(Id), nameof(ExpiresAt), nameof(PayloadBytes), IsDescending = new[] { false, false, false, true, true, false, false })]
[Index(nameof(Generation), nameof(Kind), nameof(SourceKey), nameof(StreamKey), nameof(Id), nameof(ObservedAt), nameof(ExpiresAt), nameof(PayloadBytes))]
[Index(nameof(ExpiresAt), nameof(Id))]
[Index(nameof(Generation), nameof(Id))]
[Index(nameof(Generation), nameof(Kind), nameof(OwnershipKind), nameof(SourceKey), nameof(StreamKey), nameof(Id), nameof(ObservedAt), nameof(ExpiresAt), nameof(PayloadBytes))]
[Index(nameof(Generation), nameof(Kind), nameof(OwnershipKind), nameof(NodeKey), nameof(SourceKey), nameof(StreamKey), nameof(Id), nameof(ObservedAt), nameof(ExpiresAt), nameof(PayloadBytes))]
[Index(nameof(Generation), nameof(Kind), nameof(OwnershipKind), nameof(RunId), nameof(SourceKey), nameof(StreamKey), nameof(Id), nameof(NodeKey), nameof(ObservedAt), nameof(ExpiresAt), nameof(PayloadBytes))]
[Index(nameof(Generation), nameof(Kind), nameof(OwnershipKind), nameof(ResourceId), nameof(SourceKey), nameof(StreamKey), nameof(Id), nameof(ObservedAt), nameof(ExpiresAt), nameof(PayloadBytes))]
public sealed class MetricsRecordEntity
{
    /// <summary>Creates an entity for EF materialization.</summary>
    /// <example><code>var entity = new MetricsRecordEntity();</code></example>
    public MetricsRecordEntity() { }

    /// <summary>Copies a detached storage envelope.</summary>
    /// <example><code>var entity = new MetricsRecordEntity(record);</code></example>
    public MetricsRecordEntity(MetricsStorageRecord record)
    {
        this.OwnershipKind = record.OwnershipKind;
        this.OwnerKey = record.OwnerKey;
        this.NodeId = record.NodeId;
        this.NodeKey = record.NodeKey;
        this.RunId = record.RunId;
        this.ResourceId = record.ResourceId;
        this.CollectedByNodeId = record.CollectedByNodeId;
        this.CollectedByRunId = record.CollectedByRunId;
        this.ResourceLeaseToken = record.ResourceLeaseToken;
        this.ResourceLeaseFence = record.ResourceLeaseFence;
        this.CollectionVersion = record.CollectionVersion;
        this.CollectionRequestId = record.CollectionRequestId;
        this.Id = record.Id;
        this.Generation = record.Generation;
        this.Kind = record.Kind;
        this.SourceKey = record.SourceKey;
        this.StreamKey = record.StreamKey;
        this.Feature = record.Feature;
        this.MetricName = record.MetricName;
        this.PhysicalSourceKey = record.PhysicalSourceKey;
        this.ClientKey = record.ClientKey;
        this.ScopeKind = record.ScopeKind;
        this.ScopeKey = record.ScopeKey;
        this.ObservedAt = record.ObservedAt;
        this.ExpiresAt = record.ExpiresAt;
        this.WriterRunId = record.WriterRunId;
        this.CaptureSequence = record.CaptureSequence;
        this.PayloadVersion = record.PayloadVersion;
        this.PayloadBytes = record.PayloadBytes;
        this.PayloadJson = record.PayloadJson;
    }

    /// <summary>The measurement ownership category.</summary>
    /// <example><code>var value = entity.OwnershipKind;</code></example>
    public MetricsOwnershipKind OwnershipKind { get; set; } = MetricsOwnershipKind.NodeRun;

    /// <summary>The opaque index identity of the complete owner.</summary>
    /// <example><code>var value = entity.OwnerKey;</code></example>
    [Required]
    [MaxLength(64)]
    [Unicode(false)]
    public string OwnerKey { get; set; } = string.Empty;

    /// <summary>The logical node owning process activity, otherwise empty.</summary>
    /// <example><code>var value = entity.NodeId;</code></example>
    [Required]
    [MaxLength(128)]
    [Unicode(false)]
    public string NodeId { get; set; } = string.Empty;

    /// <summary>The opaque exact logical-node equality key.</summary>
    /// <example><code>var value = entity.NodeKey;</code></example>
    [Required]
    [MaxLength(64)]
    [Unicode(false)]
    public string NodeKey { get; set; } = string.Empty;

    /// <summary>The process owning activity, otherwise empty for shared resources.</summary>
    /// <example><code>var value = entity.RunId;</code></example>
    public Guid RunId { get; set; } = Guid.Empty;

    /// <summary>The opaque shared physical resource, otherwise empty.</summary>
    /// <example><code>var value = entity.ResourceId;</code></example>
    [Required]
    [MaxLength(64)]
    [Unicode(false)]
    public string ResourceId { get; set; } = string.Empty;

    /// <summary>The collector logical node, independent of ownership.</summary>
    /// <example><code>var value = entity.CollectedByNodeId;</code></example>
    [Required]
    [MaxLength(128)]
    [Unicode(false)]
    public string CollectedByNodeId { get; set; } = string.Empty;

    /// <summary>The collector process run.</summary>
    /// <example><code>var value = entity.CollectedByRunId;</code></example>
    public Guid CollectedByRunId { get; set; } = Guid.Empty;

    /// <summary>The resource authority captured with this observation.</summary>
    /// <example><code>var value = entity.ResourceLeaseToken;</code></example>
    public Guid ResourceLeaseToken { get; set; } = Guid.Empty;

    /// <summary>The increasing resource fence captured with this observation.</summary>
    /// <example><code>var value = entity.ResourceLeaseFence;</code></example>
    public long ResourceLeaseFence { get; set; } = 0;

    /// <summary>The collection epoch used to preserve pause boundaries.</summary>
    /// <example><code>var value = entity.CollectionVersion;</code></example>
    public long CollectionVersion { get; set; } = 0;

    /// <summary>The on-demand request completed by this fenced resource publication.</summary>
    /// <example><code>var value = entity.CollectionRequestId;</code></example>
    public Guid? CollectionRequestId { get; set; } = null;

    /// <summary>The retry-stable record identity.</summary>
    /// <example><code>var value = entity.Id;</code></example>
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    [Required]
    [MaxLength(64)]
    [Unicode(false)]
    public string Id { get; set; } = string.Empty;

    /// <summary>The durable clear generation.</summary>
    /// <example><code>var value = entity.Generation;</code></example>
    public long Generation { get; set; } = 1;

    /// <summary>The record purpose.</summary>
    /// <example><code>var value = entity.Kind;</code></example>
    public MetricsStorageRecordKind Kind { get; set; } = MetricsStorageRecordKind.History;

    /// <summary>The registered source identity.</summary>
    /// <example><code>var value = entity.SourceKey;</code></example>
    [Required]
    [MaxLength(128)]
    [Unicode(false)]
    public string SourceKey { get; set; } = string.Empty;

    /// <summary>The exact query stream identity.</summary>
    /// <example><code>var value = entity.StreamKey;</code></example>
    [Required]
    [MaxLength(64)]
    [Unicode(false)]
    public string StreamKey { get; set; } = string.Empty;

    /// <summary>The DevKit feature name.</summary>
    /// <example><code>var value = entity.Feature;</code></example>
    [Required]
    [MaxLength(64)]
    [Unicode(false)]
    public string Feature { get; set; } = string.Empty;

    /// <summary>The optional instrument name.</summary>
    /// <example><code>var value = entity.MetricName;</code></example>
    [Required]
    [MaxLength(256)]
    public string MetricName { get; set; } = string.Empty;

    /// <summary>The opaque physical store identity.</summary>
    /// <example><code>var value = entity.PhysicalSourceKey;</code></example>
    [Required]
    [MaxLength(64)]
    [Unicode(false)]
    public string PhysicalSourceKey { get; set; } = string.Empty;

    /// <summary>The opaque client identity.</summary>
    /// <example><code>var value = entity.ClientKey;</code></example>
    [Required]
    [MaxLength(64)]
    [Unicode(false)]
    public string ClientKey { get; set; } = string.Empty;

    /// <summary>The selector scope.</summary>
    /// <example><code>var value = entity.ScopeKind;</code></example>
    public MetricsStorageScopeKind ScopeKind { get; set; } = MetricsStorageScopeKind.Feature;

    /// <summary>The opaque scope identity.</summary>
    /// <example><code>var value = entity.ScopeKey;</code></example>
    [Required]
    [MaxLength(64)]
    [Unicode(false)]
    public string ScopeKey { get; set; } = string.Empty;

    /// <summary>The original UTC Unix millisecond observation time.</summary>
    /// <example><code>var value = entity.ObservedAt;</code></example>
    public long ObservedAt { get; set; } = 0;

    /// <summary>The UTC Unix millisecond expiration time.</summary>
    /// <example><code>var value = entity.ExpiresAt;</code></example>
    public long ExpiresAt { get; set; } = 0;

    /// <summary>The process run that captured the record.</summary>
    /// <example><code>var value = entity.WriterRunId;</code></example>
    public Guid WriterRunId { get; set; } = Guid.Empty;

    /// <summary>The monotonic revision within a run.</summary>
    /// <example><code>var value = entity.CaptureSequence;</code></example>
    public long CaptureSequence { get; set; } = 0;

    /// <summary>The source payload format version.</summary>
    /// <example><code>var value = entity.PayloadVersion;</code></example>
    public int PayloadVersion { get; set; } = 1;

    /// <summary>The UTF-8 payload byte count.</summary>
    /// <example><code>var value = entity.PayloadBytes;</code></example>
    public int PayloadBytes { get; set; } = 0;

    /// <summary>The opaque source-owned JSON payload.</summary>
    /// <example><code>var value = entity.PayloadJson;</code></example>
    [Required]
    public string PayloadJson { get; set; } = "{}";

    /// <summary>Returns a detached immutable storage model.</summary>
    /// <example><code>var record = entity.ToRecord();</code></example>
    public MetricsStorageRecord ToRecord() => new()
    {
        OwnershipKind = this.OwnershipKind,
        OwnerKey = this.OwnerKey,
        NodeId = this.NodeId,
        NodeKey = this.NodeKey,
        RunId = this.RunId,
        ResourceId = this.ResourceId,
        CollectedByNodeId = this.CollectedByNodeId,
        CollectedByRunId = this.CollectedByRunId,
        ResourceLeaseToken = this.ResourceLeaseToken,
        ResourceLeaseFence = this.ResourceLeaseFence,
        CollectionVersion = this.CollectionVersion,
        CollectionRequestId = this.CollectionRequestId,
        Id = this.Id,
        Generation = this.Generation,
        Kind = this.Kind,
        SourceKey = this.SourceKey,
        StreamKey = this.StreamKey,
        Feature = this.Feature,
        MetricName = this.MetricName,
        PhysicalSourceKey = this.PhysicalSourceKey,
        ClientKey = this.ClientKey,
        ScopeKind = this.ScopeKind,
        ScopeKey = this.ScopeKey,
        ObservedAt = this.ObservedAt,
        ExpiresAt = this.ExpiresAt,
        WriterRunId = this.WriterRunId,
        CaptureSequence = this.CaptureSequence,
        PayloadVersion = this.PayloadVersion,
        PayloadBytes = this.PayloadBytes,
        PayloadJson = this.PayloadJson,
    };
}
