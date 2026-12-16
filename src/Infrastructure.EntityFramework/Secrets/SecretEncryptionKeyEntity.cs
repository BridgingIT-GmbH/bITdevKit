// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>Stores the encrypted master key independently of name retention and version pruning.</summary>
/// <example><code>var provisioned = await db.SecretEncryptionKeys.AnyAsync();</code></example>
[Table("__Secrets_EncryptionKeys")]
[EntityTypeConfiguration(typeof(SecretEncryptionKeyEntity.Configuration))]
public sealed class SecretEncryptionKeyEntity
{
    /// <summary>The single store slot. The database never generates this value.</summary>
    /// <example><code>var slot = row.Id;</code></example>
    public int Id { get; set; } = 1;

    /// <summary>Identifies the wrapping format.</summary>
    /// <example><code>var format = row.Format;</code></example>
    public int Format { get; set; }

    /// <summary>Stable identifier used by existing payloads.</summary>
    /// <example><code>var id = row.KeyId;</code></example>
    public string KeyId { get; set; }

    /// <summary>SHA-256 of the public SubjectPublicKeyInfo.</summary>
    /// <example><code>var fingerprint = row.Fingerprint;</code></example>
    public string Fingerprint { get; set; }

    /// <summary>RSA-OAEP ciphertext including the store context digest.</summary>
    /// <example><code>var length = row.WrappedKey.Length;</code></example>
    [JsonIgnore]
    public byte[] WrappedKey { get; set; }

    /// <summary>Prevents an operator from replacing a newer wrapper.</summary>
    /// <example><code>var expected = row.Revision;</code></example>
    public string Revision { get; set; }

    /// <summary>Configures the single wrapped key and optimistic concurrency when EF Core discovers the entity.</summary>
    /// <example><code>var configuration = new SecretEncryptionKeyEntity.Configuration();</code></example>
    public sealed class Configuration : IEntityTypeConfiguration<SecretEncryptionKeyEntity>
    {
        /// <summary>Maps the entity to <c>__Secrets_EncryptionKeys</c> in the host's default schema.</summary>
        /// <example><code>configuration.Configure(builder);</code></example>
        public void Configure(EntityTypeBuilder<SecretEncryptionKeyEntity> builder)
        {
            builder.ToTable(table => table.HasCheckConstraint("CK_Secrets_OneKey", "\"Id\" = 1"));
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id).ValueGeneratedNever();
            builder.Property(x => x.KeyId).HasMaxLength(40).IsRequired();
            builder.Property(x => x.Revision).HasMaxLength(32).IsRequired().IsConcurrencyToken();
            builder.Property(x => x.Fingerprint).HasMaxLength(64).IsRequired();
            builder.Property(x => x.WrappedKey).IsRequired();
        }
    }
}
