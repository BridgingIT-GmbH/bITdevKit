// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>Persists one retained version. Metadata queries must omit its payload.</summary>
/// <example><code>var numbers = db.SecretVersions.Select(x => x.VersionNumber);</code></example>
[Table("__Secrets_Versions")]
[EntityTypeConfiguration(typeof(SecretVersionEntity.Configuration))]
public sealed class SecretVersionEntity
{
    /// <summary>Gets or sets the owning name's generated key.</summary>
    /// <example><code>var id = version.SecretId;</code></example>
    public long SecretId { get; set; }

    /// <summary>Gets or sets the logical version independent of storage encryption.</summary>
    /// <example><code>var number = version.VersionNumber;</code></example>
    public long VersionNumber { get; set; }

    /// <summary>Gets or sets whether this version requires redaction.</summary>
    /// <example><code>var sensitive = version.IsSecret;</code></example>
    public bool IsSecret { get; set; } = true;

    /// <summary>Gets or sets whether the payload represents opaque bytes.</summary>
    /// <example><code>var binary = version.IsBinary;</code></example>
    public bool IsBinary { get; set; }

    /// <summary>Gets or sets the original MIME type.</summary>
    /// <example><code>var type = version.ContentType;</code></example>
    public string ContentType { get; set; }

    /// <summary>Gets or sets the version description.</summary>
    /// <example><code>var description = version.Description;</code></example>
    public string Description { get; set; }

    /// <summary>Gets or sets the original creation time.</summary>
    /// <example><code>var created = version.CreatedAtUtc;</code></example>
    public DateTimeOffset? CreatedAtUtc { get; set; }

    /// <summary>Gets or sets the most recent logical update time.</summary>
    /// <example><code>var updated = version.UpdatedAtUtc;</code></example>
    public DateTimeOffset? UpdatedAtUtc { get; set; }

    /// <summary>Gets or sets the expiration retained for a restore.</summary>
    /// <example><code>var expiration = version.ExpiresAtUtc;</code></example>
    public DateTimeOffset? ExpiresAtUtc { get; set; }

    /// <summary>Gets or sets whether the payload contains a keyed envelope.</summary>
    /// <example><code>var encrypted = version.Encrypted;</code></example>
    public bool Encrypted { get; set; }

    /// <summary>Gets or sets the key identifier or null for a plaintext record.</summary>
    /// <example><code>var keyId = version.EncryptionKeyId;</code></example>
    public string EncryptionKeyId { get; set; }

    /// <summary>Gets or sets the protected or plaintext storage representation.</summary>
    /// <example><code>var size = version.Payload.Length;</code></example>
    [JsonIgnore]
    public byte[] Payload { get; set; }

    /// <summary>Configures the version history, ownership and the encryption key index when EF Core discovers the entity.</summary>
    /// <example><code>var configuration = new SecretVersionEntity.Configuration();</code></example>
    public sealed class Configuration : IEntityTypeConfiguration<SecretVersionEntity>
    {
        /// <summary>Maps the entity to <c>__Secrets_Versions</c> in the host's default schema.</summary>
        /// <example><code>configuration.Configure(builder);</code></example>
        public void Configure(EntityTypeBuilder<SecretVersionEntity> builder)
        {
            builder.HasKey(x => new { x.SecretId, x.VersionNumber });
            builder.HasOne<SecretNameEntity>().WithMany().HasForeignKey(x => x.SecretId).OnDelete(DeleteBehavior.Cascade);
            builder.Property(x => x.CreatedAtUtc).HasConversion(SecretColumnConfiguration.UtcTicks);
            builder.Property(x => x.UpdatedAtUtc).HasConversion(SecretColumnConfiguration.UtcTicks);
            builder.Property(x => x.ExpiresAtUtc).HasConversion(SecretColumnConfiguration.UtcTicks);
            builder.Property(x => x.EncryptionKeyId).HasMaxLength(256).UseCollation(SecretColumnConfiguration.GetBytewiseCollation(builder.Metadata.Model));
            builder.Property(x => x.Payload).IsRequired();
            builder.HasIndex(x => new { x.EncryptionKeyId, x.SecretId, x.VersionNumber });
        }
    }
}
