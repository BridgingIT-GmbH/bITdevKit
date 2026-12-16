// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Exposes the three Secrets sets that EF Core discovers and maps through the entities' configuration attributes.</summary>
/// <example>
/// <code>
/// public sealed class AppDbContext(DbContextOptions&lt;AppDbContext&gt; options) : DbContext(options), ISecretsContext
/// {
///     public DbSet&lt;SecretNameEntity&gt; SecretNames => this.Set&lt;SecretNameEntity&gt;();
///     public DbSet&lt;SecretVersionEntity&gt; SecretVersions => this.Set&lt;SecretVersionEntity&gt;();
///     public DbSet&lt;SecretEncryptionKeyEntity&gt; SecretEncryptionKeys => this.Set&lt;SecretEncryptionKeyEntity&gt;();
/// }
/// </code>
/// </example>
public interface ISecretsContext
{
    /// <summary>Gets current metadata and the active version number for each reserved name.</summary>
    /// <example><code>var names = context.SecretNames.AsNoTracking();</code></example>
    DbSet<SecretNameEntity> SecretNames { get; }

    /// <summary>Gets the retained versions of each secret, including their stored payloads.</summary>
    /// <example><code>var versions = context.SecretVersions.Where(v => v.SecretId == secretId);</code></example>
    DbSet<SecretVersionEntity> SecretVersions { get; }

    /// <summary>Gets the single wrapped master key used by certificate-protected stores.</summary>
    /// <example><code>var provisioned = await context.SecretEncryptionKeys.AnyAsync();</code></example>
    DbSet<SecretEncryptionKeyEntity> SecretEncryptionKeys { get; }
}
