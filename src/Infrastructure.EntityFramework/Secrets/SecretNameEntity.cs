// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>Holds the current state of a reserved name independently of all version payloads.</summary>
/// <example><code>var rows = db.SecretNames.AsNoTracking();</code></example>
[Table("__Secrets_Names")]
[EntityTypeConfiguration(typeof(SecretNameEntity.Configuration))]
public sealed class SecretNameEntity
{
    /// <summary>Gets or sets the database-generated key shared by the retained versions.</summary>
    /// <example><code>var id = row.SecretId;</code></example>
    public long SecretId { get; set; }

    /// <summary>Gets or sets the spelling chosen when the name was first created.</summary>
    /// <example><code>var name = row.Name;</code></example>
    public string Name { get; set; }

    /// <summary>Gets or sets the unique case-normalized name for lookup and paging.</summary>
    /// <example><code>var cursor = row.NormalizedName;</code></example>
    public string NormalizedName { get; set; }

    /// <summary>Gets or sets the normalized path used for indexed configuration collision checks.</summary>
    /// <example><code>var path = row.ConfigurationPath;</code></example>
    public string ConfigurationPath { get; set; }

    /// <summary>Gets or sets the latest logical version number.</summary>
    /// <example><code>var current = row.CurrentVersion;</code></example>
    public long CurrentVersion { get; set; }

    /// <summary>Gets or sets the opaque optimistic concurrency token.</summary>
    /// <example><code>var expected = row.Revision;</code></example>
    public string Revision { get; set; }

    /// <summary>Gets or sets whether reads are enabled.</summary>
    /// <example><code>var enabled = row.Enabled;</code></example>
    public bool Enabled { get; set; }

    /// <summary>Gets or sets the current version's disclosure classification.</summary>
    /// <example><code>var sensitive = row.IsSecret;</code></example>
    public bool IsSecret { get; set; } = true;

    /// <summary>Gets or sets whether the current version contains binary data.</summary>
    /// <example><code>var binary = row.IsBinary;</code></example>
    public bool IsBinary { get; set; }

    /// <summary>Gets or sets the current MIME type.</summary>
    /// <example><code>var type = row.ContentType;</code></example>
    public string ContentType { get; set; }

    /// <summary>Gets or sets the operator's description.</summary>
    /// <example><code>var description = row.Description;</code></example>
    public string Description { get; set; }

    /// <summary>Gets or sets the creation time.</summary>
    /// <example><code>var created = row.CreatedAtUtc;</code></example>
    public DateTimeOffset? CreatedAtUtc { get; set; }

    /// <summary>Gets or sets the most recent logical update time.</summary>
    /// <example><code>var updated = row.UpdatedAtUtc;</code></example>
    public DateTimeOffset? UpdatedAtUtc { get; set; }

    /// <summary>Gets or sets the current version's expiration.</summary>
    /// <example><code>var expiration = row.ExpiresAtUtc;</code></example>
    public DateTimeOffset? ExpiresAtUtc { get; set; }

    /// <summary>Gets or sets when the name was deleted, or null while active.</summary>
    /// <example><code>var deleted = row.DeletedAtUtc.HasValue;</code></example>
    public DateTimeOffset? DeletedAtUtc { get; set; }

    /// <summary>Gets or sets the exclusive end of the recovery window.</summary>
    /// <example><code>var deadline = row.RecoverUntilUtc;</code></example>
    public DateTimeOffset? RecoverUntilUtc { get; set; }

    /// <summary>Configures the current metadata, unique name lookup and expiration indexes when EF Core discovers the entity.</summary>
    /// <example><code>var configuration = new SecretNameEntity.Configuration();</code></example>
    public sealed class Configuration : IEntityTypeConfiguration<SecretNameEntity>
    {
        /// <summary>Maps the entity to <c>__Secrets_Names</c> in the host's default schema.</summary>
        /// <example><code>configuration.Configure(builder);</code></example>
        public void Configure(EntityTypeBuilder<SecretNameEntity> builder)
        {
            var collation = SecretColumnConfiguration.GetBytewiseCollation(builder.Metadata.Model);
            builder.HasKey(x => x.SecretId);
            builder.Property(x => x.SecretId).ValueGeneratedOnAdd();
            builder.Property(x => x.Name).HasMaxLength(256).IsRequired();
            builder.Property(x => x.NormalizedName).HasMaxLength(256).IsRequired().UseCollation(collation);
            builder.Property(x => x.ConfigurationPath).HasMaxLength(256).UseCollation(collation);
            builder.Property(x => x.Revision).HasMaxLength(128).IsRequired().IsConcurrencyToken();
            builder.Property(x => x.CreatedAtUtc).HasConversion(SecretColumnConfiguration.UtcTicks);
            builder.Property(x => x.UpdatedAtUtc).HasConversion(SecretColumnConfiguration.UtcTicks);
            builder.Property(x => x.DeletedAtUtc).HasConversion(SecretColumnConfiguration.UtcTicks);
            builder.Property(x => x.RecoverUntilUtc).HasConversion(SecretColumnConfiguration.UtcTicks);
            builder.Property(x => x.ExpiresAtUtc).HasConversion(SecretColumnConfiguration.UtcTicks);
            builder.HasIndex(x => x.NormalizedName).IsUnique();
            builder.HasIndex(x => x.ConfigurationPath);
            builder.HasIndex(x => new { x.ExpiresAtUtc, x.SecretId }).HasFilter("\"ExpiresAtUtc\" IS NOT NULL");
            builder.HasIndex(x => new { x.RecoverUntilUtc, x.SecretId }).HasFilter("\"RecoverUntilUtc\" IS NOT NULL");
        }
    }
}
