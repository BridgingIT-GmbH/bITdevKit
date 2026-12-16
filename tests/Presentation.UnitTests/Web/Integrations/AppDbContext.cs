// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Integrations;

using BridgingIT.DevKit.Common;
using Microsoft.EntityFrameworkCore;

/// <summary>Models a host that opts into the Secrets tables through its DbSet properties.</summary>
/// <example><code>services.AddDbContext&lt;AppDbContext&gt;();</code></example>
public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options), ISecretsContext
{
    /// <inheritdoc />
    /// <example><code>var rows = db.SecretNames;</code></example>
    public DbSet<SecretNameEntity> SecretNames => this.Set<SecretNameEntity>();

    /// <inheritdoc />
    /// <example><code>var rows = db.SecretVersions;</code></example>
    public DbSet<SecretVersionEntity> SecretVersions => this.Set<SecretVersionEntity>();

    /// <inheritdoc />
    /// <example><code>var rows = db.SecretEncryptionKeys;</code></example>
    public DbSet<SecretEncryptionKeyEntity> SecretEncryptionKeys => this.Set<SecretEncryptionKeyEntity>();
}
