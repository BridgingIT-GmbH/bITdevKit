// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;

/// <summary>
/// Represents a persisted document row for the Entity Framework document store provider.
/// </summary>
/// <example><code>var document = new StorageDocument { Type = "invoice", PartitionKey = "sales", RowKey = "1001" };</code></example>
[Table("__Storage_Documents")]
[EntityTypeConfiguration(typeof(DocumentRowIdConfiguration.Owner))]
// Exact lookups and batch reads use the compact digest tuple.
[Index(nameof(TypeHash), nameof(PartitionKeyHash), nameof(RowKeyHash), IsUnique = true)]
// Partition-scoped listing uses the leading hashes and a range on the raw row key.
[Index(nameof(TypeHash), nameof(PartitionKeyHash), nameof(RowKey))]
// Type-wide paging seeks on raw keys. Hashes distinguish collation-equivalent keys in the query.
[Index(nameof(TypeHash), nameof(PartitionKey), nameof(RowKey))]
// Retention discovers expired documents within a type.
[Index(nameof(TypeHash), nameof(ExpiresAtUnixMilliseconds))]
// Cover scoped Dimension membership and visibility without fetching the content row.
[Index(nameof(TypeHash), nameof(Type), nameof(Id), nameof(ExpiresAtUnixMilliseconds))]
public class StorageDocument
{
    /// <summary>Gets the original serialized payload length before transforms.</summary>
    /// <example><code>var bytes = document.ContentLength;</code></example>
    public long ContentLength { get; set; }

    /// <summary>Gets the final stored payload length after transforms.</summary>
    /// <example><code>var bytes = document.StoredContentLength;</code></example>
    public long StoredContentLength { get; set; }

    /// <summary>Gets or sets the original-name, typed Dimensions snapshot.</summary>
    [Column("Dimensions")]
    public string DimensionsJson { get; set; }

    /// <summary>Gets or sets independently indexed dimension values discovered by EF conventions.</summary>
    public ICollection<StorageDocumentDimension> DimensionValues { get; set; } = [];

    /// <summary>
    /// Defines the fixed maximum length for persisted raw document key values in the EF provider.
    /// </summary>
    public const int MaximumKeyLength = 256;

    /// <summary>Gets or sets the internal row identifier, initialized to a UUIDv7 when the row is created.</summary>
    /// <example><code>var document = new StorageDocument { Id = suppliedId };</code></example>
    [Key]
    public Guid Id { get; set; } = CreateId();

    /// <summary>Creates a UUIDv7 for a document row.</summary>
    /// <example><code>var documentId = StorageDocument.CreateId();</code></example>
    public static Guid CreateId() => Guid.CreateVersion7();

    /// <summary>
    /// Gets or sets the normalized document type name.
    /// </summary>
    [Required]
    [MaxLength(MaximumKeyLength)]
    public string Type { get; set; }

    /// <summary>
    /// Gets or sets the hexadecimal SHA-256 lookup hash, stored as binary by relational providers, for <see cref="Type" />.
    /// </summary>
    /// <example><code>document.TypeHash = HashHelper.ComputeSha256(document.Type);</code></example>
    [Required]
    public string TypeHash { get; set; }

    /// <summary>
    /// Gets or sets the partition key.
    /// </summary>
    [Required]
    [MaxLength(MaximumKeyLength)]
    public string PartitionKey { get; set; }

    /// <summary>
    /// Gets or sets the hexadecimal SHA-256 lookup hash, stored as binary by relational providers, for <see cref="PartitionKey" />.
    /// </summary>
    /// <example><code>document.PartitionKeyHash = HashHelper.ComputeSha256(document.PartitionKey);</code></example>
    [Required]
    public string PartitionKeyHash { get; set; }

    /// <summary>
    /// Gets or sets the row key.
    /// </summary>
    [Required]
    [MaxLength(MaximumKeyLength)]
    public string RowKey { get; set; }

    /// <summary>
    /// Gets or sets the hexadecimal SHA-256 lookup hash, stored as binary by relational providers, for <see cref="RowKey" />.
    /// </summary>
    /// <example><code>document.RowKeyHash = HashHelper.ComputeSha256(document.RowKey);</code></example>
    [Required]
    public string RowKeyHash { get; set; }

    /// <summary>
    /// Gets or sets the serialized document payload.
    /// </summary>
    public byte[] Content { get; set; }

    /// <summary>
    /// Gets or sets the content checksum for the serialized payload.
    /// </summary>
    [MaxLength(80)]
    public string ContentHash { get; set; }

    /// <summary>Gets or sets the transformed payload checksum.</summary>
    [MaxLength(80)]
    public string StoredContentHash { get; set; }

    /// <summary>Gets or sets the logical expiration timestamp as Unix milliseconds.</summary>
    public long? ExpiresAtUnixMilliseconds { get; set; }

    /// <summary>
    /// Gets or sets the worker identifier that currently owns the mutation lease.
    /// </summary>
    [MaxLength(256)]
    public string LockedBy { get; set; }

    /// <summary>
    /// Gets or sets the UTC timestamp until which the current mutation lease remains valid.
    /// </summary>
    public DateTimeOffset? LockedUntil { get; set; }

    /// <summary>
    /// Gets or sets the provider-neutral optimistic concurrency token.
    /// </summary>
    [Required]
    [ConcurrencyCheck]
    public Guid ConcurrencyVersion { get; set; } = Guid.NewGuid();

    /// <summary>
    /// Gets or sets the UTC creation timestamp.
    /// </summary>
    [Required]
    public DateTimeOffset CreatedDate { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// Gets or sets the UTC timestamp of the last content update.
    /// </summary>
    public DateTimeOffset? UpdatedDate { get; set; }

    /// <summary>
    /// Gets or sets the document metadata dictionary.
    /// </summary>
    [NotMapped]
    public IDictionary<string, object> Properties { get; set; } = new Dictionary<string, object>();

    /// <summary>
    /// Gets or sets the serialized metadata payload.
    /// </summary>
    [Column("Properties")]
    public string PropertiesJson
    {
        get => EncodeBag(this.Properties);
        set => this.Properties = DecodeBag(value);
    }

    /// <summary>Gets or sets provider-neutral transform metadata.</summary>
    [NotMapped]
    public IDictionary<string, object> TransformMetadata { get; set; } = new Dictionary<string, object>();

    /// <summary>Gets or sets serialized transform metadata.</summary>
    [Column("TransformMetadata")]
    public string TransformMetadataJson
    {
        get => EncodeBag(this.TransformMetadata);
        set => this.TransformMetadata = DecodeBag(value);
    }

    private static string EncodeBag(IDictionary<string, object> values) => values.IsNullOrEmpty()
        ? null
        : JsonSerializer.Serialize(values.ToDictionary(value => value.Key, value => PropertyBagScalarCodec.Encode(value.Value)));

    private static IDictionary<string, object> DecodeBag(string value) => value.IsNullOrEmpty()
        ? new Dictionary<string, object>()
        : JsonSerializer.Deserialize<Dictionary<string, string>>(value)
            .ToDictionary(item => item.Key, item => PropertyBagScalarCodec.Decode(item.Value));
}
