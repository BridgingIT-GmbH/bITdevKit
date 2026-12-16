// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.Secrets;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using static BridgingIT.DevKit.Infrastructure.IntegrationTests.Secrets.SecretDatabaseFixture;

/// <summary>Verifies the migration model produced by the three Secrets sets on a plain host context.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~SecretEntityMappingTests</code></example>
public sealed class SecretEntityMappingTests
{
    /// <summary>Checks table identities, indexed string ordering, ownership and the single key slot on each supported engine.</summary>
    /// <example><code>tests.SecretSets_DiscoveredByConvention_PreserveRelationalSchema("sqlite", "BINARY");</code></example>
    [Theory]
    [InlineData("sqlite", "BINARY")]
    [InlineData("sqlserver", "Latin1_General_100_BIN2")]
    [InlineData("postgres", "C")]
    [Trait("IntegrationPhase", "06")]
    public void SecretSets_DiscoveredByConvention_PreserveRelationalSchema(string engine, string collation)
    {
        // Arrange
        var options = new DbContextOptionsBuilder<ContractContext>();
        using var context = new ContractContext(engine switch
        {
            "sqlite" => options.UseSqlite("Data Source=:memory:").Options,
            "sqlserver" => options.UseSqlServer("Server=localhost;Database=SecretsModel;Integrated Security=true").Options,
            "postgres" => options.UseNpgsql("Host=localhost;Database=SecretsModel").Options,
            _ => throw new ArgumentOutOfRangeException(nameof(engine))
        });

        // Act
        var sut = context.GetService<IDesignTimeModel>().Model;

        // Assert
        sut.GetEntityTypes().Count().ShouldBe(3);
        var names = sut.FindEntityType(typeof(SecretNameEntity));
        names.GetTableName().ShouldBe("__Secrets_Names");
        names.FindProperty(nameof(SecretNameEntity.SecretId)).ValueGenerated.ShouldBe(ValueGenerated.OnAdd);
        names.FindProperty(nameof(SecretNameEntity.Revision)).IsConcurrencyToken.ShouldBeTrue();
        var normalized = names.FindProperty(nameof(SecretNameEntity.NormalizedName));
        normalized.GetCollation().ShouldBe(collation);
        names.FindIndex(normalized).IsUnique.ShouldBeTrue();
        names.FindProperty(nameof(SecretNameEntity.ConfigurationPath)).GetCollation().ShouldBe(collation);
        names.GetIndexes().Count(index => index.GetFilter() != null).ShouldBe(2);

        var versions = sut.FindEntityType(typeof(SecretVersionEntity));
        versions.GetTableName().ShouldBe("__Secrets_Versions");
        versions.FindPrimaryKey().Properties.Select(p => p.Name).ShouldBe(new[] { "SecretId", "VersionNumber" });
        var owner = versions.GetForeignKeys().Single();
        owner.PrincipalEntityType.ShouldBe(names);
        owner.DeleteBehavior.ShouldBe(DeleteBehavior.Cascade);
        versions.FindProperty(nameof(SecretVersionEntity.EncryptionKeyId)).GetCollation().ShouldBe(collation);
        versions.GetIndexes().Single().Properties.Select(p => p.Name).ShouldBe(new[] { "EncryptionKeyId", "SecretId", "VersionNumber" });

        var keys = sut.FindEntityType(typeof(SecretEncryptionKeyEntity));
        keys.GetTableName().ShouldBe("__Secrets_EncryptionKeys");
        keys.FindProperty(nameof(SecretEncryptionKeyEntity.Id)).ValueGenerated.ShouldBe(ValueGenerated.Never);
        keys.FindProperty(nameof(SecretEncryptionKeyEntity.Revision)).IsConcurrencyToken.ShouldBeTrue();
        keys.GetCheckConstraints().Single().Sql.ShouldBe("\"Id\" = 1");
    }
}
