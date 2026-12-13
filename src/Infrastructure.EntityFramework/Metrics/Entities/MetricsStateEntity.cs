// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.EntityFramework.Metrics;

using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using BridgingIT.DevKit.Common;
using Microsoft.EntityFrameworkCore;

/// <summary>Maps typed coordination metadata through entity annotations in the existing state table.</summary>
/// <example><code>public DbSet&lt;MetricsStateEntity&gt; MetricsState => this.Set&lt;MetricsStateEntity&gt;();</code></example>
[Table("__Metrics_State")]
[Index(nameof(Kind), nameof(CatalogKey), nameof(Id))]
[Index(nameof(Kind), nameof(NodeKey), nameof(CatalogKey), nameof(Id))]
[Index(nameof(Kind), nameof(Feature), nameof(CatalogKey), nameof(Id))]
[Index(nameof(MetadataExpiresAt), nameof(Id))]
public sealed class MetricsStateEntity
{
    /// <summary>Creates a row for EF materialization.</summary>
    /// <example><code>var entity = new MetricsStateEntity();</code></example>
    public MetricsStateEntity() { }

    /// <summary>Copies scalar query headers and the bounded metadata body.</summary>
    /// <example><code>var entity = new MetricsStateEntity(record);</code></example>
    public MetricsStateEntity(MetricsStorageState record)
    {
        this.Kind = record.Kind;
        this.SchemaVersion = record.SchemaVersion;
        this.NodeId = record.NodeId;
        this.ResourceId = record.ResourceId;
        this.Feature = record.Feature;
        this.Token = record.Token;
        this.Fence = record.Fence;
        this.LeaseExpiresAt = record.LeaseExpiresAt;
        this.LastSeenAt = record.LastSeenAt;
        this.ProcessStartedAt = record.ProcessStartedAt;
        this.ReferencedExpiresAt = record.ReferencedExpiresAt;
        this.KeepUntil = record.KeepUntil;
        this.MetadataJson = record.MetadataJson;
        this.PendingRequestId = record.PendingRequestId;
        this.RequestedAt = record.RequestedAt;
        this.RequestExpiresAt = record.RequestExpiresAt;
        this.CompletedRequestId = record.CompletedRequestId;
        this.CompletedRequestAt = record.CompletedRequestAt;
        this.Id = record.Id;
        this.Generation = record.Generation;
        this.WriterRunId = record.WriterRunId;
        this.LastClearId = record.LastClearId;
        this.ClearedAt = record.ClearedAt;
        this.ConcurrencyVersion = record.ConcurrencyVersion;
        this.NodeKey = record.NodeKey;
        this.MetadataExpiresAt = record.MetadataExpiresAt;
        this.CatalogKey = record.CatalogKey;
        this.MetadataBytes = record.MetadataBytes;
    }

    /// <summary>The indexed coordination row category.</summary>
    /// <example><code>var value = entity.Kind;</code></example>
    public MetricsStorageStateKind Kind { get; set; } = MetricsStorageStateKind.Global;

    /// <summary>The incompatible metrics schema version.</summary>
    /// <example><code>var value = entity.SchemaVersion;</code></example>
    public int SchemaVersion { get; set; } = 2;

    /// <summary>The logical writer or current collector node.</summary>
    /// <example><code>var value = entity.NodeId;</code></example>
    [Required]
    [MaxLength(128)]
    [Unicode(false)]
    public string NodeId { get; set; } = string.Empty;

    /// <summary>The opaque resource for a resource state row.</summary>
    /// <example><code>var value = entity.ResourceId;</code></example>
    [Required]
    [MaxLength(64)]
    [Unicode(false)]
    public string ResourceId { get; set; } = string.Empty;

    /// <summary>The resource feature used by bounded catalog queries.</summary>
    /// <example><code>var value = entity.Feature;</code></example>
    [Required]
    [MaxLength(64)]
    [Unicode(false)]
    public string Feature { get; set; } = string.Empty;

    /// <summary>The current per-run or resource admission token.</summary>
    /// <example><code>var value = entity.Token;</code></example>
    public Guid Token { get; set; } = Guid.Empty;

    /// <summary>The monotonically increasing resource ownership fence.</summary>
    /// <example><code>var value = entity.Fence;</code></example>
    public long Fence { get; set; } = 0;

    /// <summary>The provider UTC lease expiry in Unix milliseconds.</summary>
    /// <example><code>var value = entity.LeaseExpiresAt;</code></example>
    public long LeaseExpiresAt { get; set; } = 0;

    /// <summary>The last successful provider admission time.</summary>
    /// <example><code>var value = entity.LastSeenAt;</code></example>
    public long LastSeenAt { get; set; } = 0;

    /// <summary>The actual process start used to order retained runs.</summary>
    /// <example><code>var value = entity.ProcessStartedAt;</code></example>
    public long ProcessStartedAt { get; set; } = 0;

    /// <summary>The latest expiry of measurements referencing this metadata.</summary>
    /// <example><code>var value = entity.ReferencedExpiresAt;</code></example>
    public long ReferencedExpiresAt { get; set; } = 0;

    /// <summary>The bounded metadata retention cutoff.</summary>
    /// <example><code>var value = entity.KeepUntil;</code></example>
    public long KeepUntil { get; set; } = 0;

    /// <summary>The bounded metadata body, excluded from query predicates.</summary>
    /// <example><code>var value = entity.MetadataJson;</code></example>
    [Required]
    public string MetadataJson { get; set; } = "{}";

    /// <summary>The coalesced on-demand collection request.</summary>
    /// <example><code>var value = entity.PendingRequestId;</code></example>
    public Guid? PendingRequestId { get; set; } = null;

    /// <summary>The provider UTC request acceptance time.</summary>
    /// <example><code>var value = entity.RequestedAt;</code></example>
    public long? RequestedAt { get; set; } = null;

    /// <summary>The bounded pending request expiry.</summary>
    /// <example><code>var value = entity.RequestExpiresAt;</code></example>
    public long? RequestExpiresAt { get; set; } = null;

    /// <summary>The last successfully published request.</summary>
    /// <example><code>var value = entity.CompletedRequestId;</code></example>
    public Guid? CompletedRequestId { get; set; } = null;

    /// <summary>The last fenced request completion time.</summary>
    /// <example><code>var value = entity.CompletedRequestAt;</code></example>
    public long? CompletedRequestAt { get; set; } = null;

    /// <summary>The canonical typed state-row identity.</summary>
    /// <example><code>var value = entity.Id;</code></example>
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    [Required]
    [MaxLength(64)]
    [Unicode(false)]
    public string Id { get; set; } = MetricsStorageIdentity.GlobalStateId;

    /// <summary>The acknowledged application clear generation.</summary>
    /// <example><code>var value = entity.Generation;</code></example>
    public long Generation { get; set; } = 1;

    /// <summary>The independent writer or current resource collector run.</summary>
    /// <example><code>var value = entity.WriterRunId;</code></example>
    public Guid WriterRunId { get; set; } = Guid.Empty;

    /// <summary>The last application-wide clear identity.</summary>
    /// <example><code>var value = entity.LastClearId;</code></example>
    public Guid? LastClearId { get; set; } = null;

    /// <summary>The last provider UTC clear time.</summary>
    /// <example><code>var value = entity.ClearedAt;</code></example>
    public long? ClearedAt { get; set; } = null;

    /// <summary>The portable optimistic concurrency token.</summary>
    /// <example><code>var value = entity.ConcurrencyVersion;</code></example>
    [ConcurrencyCheck]
    public Guid ConcurrencyVersion { get; set; } = Guid.NewGuid();

    /// <summary>The opaque exact logical-node equality key.</summary>
    /// <example><code>var value = entity.NodeKey;</code></example>
    [Required]
    [MaxLength(64)]
    [Unicode(false)]
    public string NodeKey { get; set; } = string.Empty;

    /// <summary>The indexed metadata expiry.</summary>
    /// <example><code>var value = entity.MetadataExpiresAt;</code></example>
    public long MetadataExpiresAt { get; set; } = 0;

    /// <summary>The indexed metadata ordering key.</summary>
    /// <example><code>var value = entity.CatalogKey;</code></example>
    [Required]
    [MaxLength(256)]
    [Unicode(false)]
    public string CatalogKey { get; set; } = string.Empty;

    /// <summary>The bounded metadata UTF-8 size.</summary>
    /// <example><code>var value = entity.MetadataBytes;</code></example>
    public int MetadataBytes { get; set; } = 0;

    /// <summary>Returns a detached provider-independent coordination row.</summary>
    /// <example><code>var row = entity.ToRecord();</code></example>
    public MetricsStorageState ToRecord() => new()
    {
        Kind = this.Kind,
        SchemaVersion = this.SchemaVersion,
        NodeId = this.NodeId,
        ResourceId = this.ResourceId,
        Feature = this.Feature,
        Token = this.Token,
        Fence = this.Fence,
        LeaseExpiresAt = this.LeaseExpiresAt,
        LastSeenAt = this.LastSeenAt,
        ProcessStartedAt = this.ProcessStartedAt,
        ReferencedExpiresAt = this.ReferencedExpiresAt,
        KeepUntil = this.KeepUntil,
        MetadataJson = this.MetadataJson,
        PendingRequestId = this.PendingRequestId,
        RequestedAt = this.RequestedAt,
        RequestExpiresAt = this.RequestExpiresAt,
        CompletedRequestId = this.CompletedRequestId,
        CompletedRequestAt = this.CompletedRequestAt,
        Id = this.Id,
        Generation = this.Generation,
        WriterRunId = this.WriterRunId,
        LastClearId = this.LastClearId,
        ClearedAt = this.ClearedAt,
        ConcurrencyVersion = this.ConcurrencyVersion,
    };
}
