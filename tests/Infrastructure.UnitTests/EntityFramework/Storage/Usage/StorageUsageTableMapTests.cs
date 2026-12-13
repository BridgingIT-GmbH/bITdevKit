// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.UnitTests.EntityFramework.Storage;

using Application.Storage;
using Infrastructure.EntityFramework;
using Infrastructure.EntityFramework.Storage;
using Microsoft.EntityFrameworkCore;

/// <summary>Verifies mapped relation identities and bounded native sample SQL.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~StorageUsageTableMapTests</code></example>
public sealed class StorageUsageTableMapTests
{
    /// <summary>Allows endpoint aliases for one database while rejecting an override shared across different databases.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~RegisterDatabase_Override_RejectsDifferentDatabaseNames</code></example>
    [Fact]
    public void RegisterDatabase_Override_RejectsDifferentDatabaseNames()
    {
        using var first = new UsageMappingContext(new DbContextOptionsBuilder<UsageMappingContext>().UseSqlServer("Server=first;Database=archive;Integrated Security=true").Options);
        using var alias = new UsageMappingContext(new DbContextOptionsBuilder<UsageMappingContext>().UseSqlServer("Server=alias;Database=archive;Integrated Security=true").Options);
        using var conflicting = new UsageMappingContext(new DbContextOptionsBuilder<UsageMappingContext>().UseSqlServer("Server=second;Database=other;Integrated Security=true").Options);
        var sut = new StorageUsageStoreIdentity();
        var options = new EntityFrameworkStorageUsageOptions { PhysicalStoreId = "archive" };

        var database = sut.RegisterDatabase(first, options);

        sut.RegisterDatabase(alias, options).ShouldBe(database);
        Should.Throw<InvalidOperationException>(() => sut.RegisterDatabase(conflicting, options));
        first.Database.GetDbConnection().State.ShouldBe(System.Data.ConnectionState.Closed);
        conflicting.Database.GetDbConnection().State.ShouldBe(System.Data.ConnectionState.Closed);
    }

    /// <summary>Verifies create custom mapping uses numeric columns and unique groups.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Create_CustomMapping_UsesNumericColumnsAndUniqueGroups</code></example>
    [Fact]
    public void Create_CustomMapping_UsesNumericColumnsAndUniqueGroups()
    {
        using var context = new UsageMappingContext(new DbContextOptionsBuilder<UsageMappingContext>().UseSqlite("Data Source=:memory:").Options);
        var map = StorageUsageTableMap.Create(context.Model, StorageUsageFeature.Documents);
        map.Items.Table.ShouldBe("CustomDocuments");
        map.OriginalColumn.ShouldBe("OriginalBytes");
        map.StoredColumn.ShouldBe("StoredContentLength");
        map.DataTables.Count.ShouldBe(1);
        map.DimensionTables.Count.ShouldBe(2);
        map.DataTables.Intersect(map.DimensionTables).ShouldBeEmpty();
        var identity = new StorageUsageStoreIdentity().Describe(context, StorageUsageFeature.Documents, map, new());
        identity.Capabilities.IsSupported.ShouldBeFalse();
        identity.DatabaseKey.ShouldNotContain("memory");
    }

    /// <summary>Verifies sample sql quotes identifiers and projects only metadata.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~SampleSql_QuotesIdentifiersAndProjectsOnlyMetadata</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SampleSql_QuotesIdentifiersAndProjectsOnlyMetadata(bool postgres)
    {
        var map = new StorageUsageTableMap { Items = new("ar\"ch]ive", "Documents"), ScopeColumn = "Type", OriginalColumn = "ContentLength", StoredColumn = "StoredContentLength" };
        var sql = postgres ? PostgresStorageUsageReader.SampleSql(map, 0.1, 16) : SqlServerStorageUsageReader.SampleSql(map, 0.1, 16);
        sql.ShouldContain("TABLESAMPLE SYSTEM");
        foreach (var forbidden in new[] { "BERNOULLI", "ORDER BY", "COUNT(", "SUM(", "GROUP BY", "DISTINCT", "TransformMetadata", "ContentHash", "Properties" }) sql.ShouldNotContain(forbidden);
        sql.ShouldContain("17");
        StorageUsageReader.SamplePercent(100_000, new()).ShouldBeLessThan(StorageUsageReader.SamplePercent(10_000, new()));
        StorageUsageReader.SamplePercent(1, new()).ShouldBe(50);
    }

    /// <summary>Maps custom relation and size-column names for identity checks.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~UsageMappingContext</code></example>
    public sealed class UsageMappingContext(DbContextOptions<UsageMappingContext> options) : DbContext(options), IDocumentStoreContext
    {
        /// <inheritdoc />
        public DbSet<StorageDocument> StorageDocuments { get; set; }

        protected override void OnModelCreating(ModelBuilder builder)
        {
            builder.Entity<StorageDocument>().ToTable("CustomDocuments");
            builder.Entity<StorageDocument>().Property(row => row.ContentLength).HasColumnName("OriginalBytes");
        }
    }
}
