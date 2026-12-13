// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.UnitTests.EntityFramework.ActiveEntity;

using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Infrastructure.EntityFramework;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

/// <summary>Verifies explicit audit-backed restoration, version checks, and configured query-filter boundaries.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ActiveEntityRestoreTests</code></example>
public sealed class ActiveEntityRestoreTests
{
    /// <summary>Restores through the audit behavior without changing creation metadata or losing optimistic concurrency.</summary>
    /// <example><code>await suite.Restore_ExplicitRequest_PreservesCreationAndAdvancesVersion();</code></example>
    [Fact]
    public async Task Restore_ExplicitRequest_PreservesCreationAndAdvancesVersion()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = Options(connection);
        var deleted = await SeedDeletedAsync(options);
        var deletedVersion = deleted.ConcurrencyVersion;
        var created = deleted.AuditState.CreatedDate;
        deleted.AuditState.SetUndeleted();

        await using (var context = new RestoreContext(options, "tenant-a"))
        {
            var result = await deleted.UpdateAsync(Session(context, "restorer"));
            result.IsSuccess.ShouldBeTrue(result.ToString());
            result.Value.ConcurrencyVersion.ShouldNotBe(deletedVersion);
        }

        await using var reader = new RestoreContext(options, "tenant-a");
        var sut = await RestorableEntry.FindOneAsync(Session(reader), deleted.Id);
        sut.IsSuccess.ShouldBeTrue(sut.ToString());
        sut.Value.AuditState.CreatedBy.ShouldBe("creator");
        sut.Value.AuditState.CreatedDate.ShouldBe(created);
        sut.Value.AuditState.UpdatedBy.ShouldBe("restorer");
        sut.Value.AuditState.Deleted.ShouldBe(false);
        sut.Value.AuditState.DeletedBy.ShouldBeNull();
        sut.Value.AuditState.DeletedDate.ShouldBeNull();
        sut.Value.AuditState.DeletedReason.ShouldBeNull();
        sut.Value.Name.ShouldBe("Stored entry");
    }

    /// <summary>Keeps a deleted row hidden from ordinary updates and upserts that did not request restoration.</summary>
    /// <example><code>await suite.Update_DeletedRowWithoutRestore_ReturnsNotFound(false);</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Update_DeletedRowWithoutRestore_ReturnsNotFound(bool upsert)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = Options(connection);
        var deleted = await SeedDeletedAsync(options);
        var replacement = new RestorableEntry
        {
            Id = deleted.Id,
            TenantId = "tenant-a",
            Name = "Replacement",
            ConcurrencyVersion = deleted.ConcurrencyVersion
        };
        replacement.AuditState.Deleted.ShouldBeNull();

        await using (var context = new RestoreContext(options, "tenant-a"))
        {
            var sut = Session(context);
            var result = upsert ? (IResult)await replacement.UpsertAsync(sut) : (IResult)await replacement.UpdateAsync(sut);
            result.HasError<NotFoundError>().ShouldBeTrue(result.ToString());
        }

        await using var reader = new RestoreContext(options, "tenant-a");
        (await reader.Entries.SingleAsync()).AuditState.IsDeleted().ShouldBeTrue();
    }

    /// <summary>Rejects restoration when another administrator has restored and retired a newer version.</summary>
    /// <example><code>await suite.Restore_StaleVersion_PreservesNewerDeletion();</code></example>
    [Fact]
    public async Task Restore_StaleVersion_PreservesNewerDeletion()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = Options(connection);
        var stale = await SeedDeletedAsync(options);
        Guid winningVersion;
        await using (var context = new RestoreContext(options, "tenant-a"))
        {
            var latest = await context.Entries.SingleAsync();
            latest.AuditState.SetUndeleted();
            (await latest.UpdateAsync(Session(context, "operator"))).IsSuccess.ShouldBeTrue();
            (await latest.DeleteAsync(Session(context, "operator"))).IsSuccess.ShouldBeTrue();
            winningVersion = latest.ConcurrencyVersion;
        }

        stale.AuditState.SetUndeleted();
        await using (var context = new RestoreContext(options, "tenant-a"))
        {
            var result = await stale.UpdateAsync(Session(context));
            result.HasError<ConcurrencyError>().ShouldBeTrue(result.ToString());
        }

        await using var reader = new RestoreContext(options, "tenant-a");
        var sut = await reader.Entries.SingleAsync();
        sut.AuditState.IsDeleted().ShouldBeTrue();
        sut.AuditState.DeletedBy.ShouldBe("operator");
        sut.ConcurrencyVersion.ShouldBe(winningVersion);
    }

    /// <summary>Honors a tenant query filter when an explicit restoration request names a different tenant's row.</summary>
    /// <example><code>await suite.Restore_FilteredRow_ReturnsNotFound();</code></example>
    [Fact]
    public async Task Restore_FilteredRow_ReturnsNotFound()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = Options(connection);
        var deleted = await SeedDeletedAsync(options);
        deleted.AuditState.SetUndeleted();

        await using (var context = new RestoreContext(options, "tenant-b"))
        {
            var result = await deleted.UpdateAsync(Session(context));
            result.HasError<NotFoundError>().ShouldBeTrue(result.ToString());
        }

        await using var reader = new RestoreContext(options, "tenant-a");
        (await reader.Entries.SingleAsync()).AuditState.IsDeleted().ShouldBeTrue();
    }

    private static DbContextOptions<RestoreContext> Options(SqliteConnection connection) =>
        new DbContextOptionsBuilder<RestoreContext>().UseSqlite(connection).Options;

    private static ActiveEntityContext<RestorableEntry, Guid> Session(RestoreContext context, string actor = "operator") =>
        new(new EntityFrameworkActiveEntityProvider<RestorableEntry, Guid, RestoreContext>(context, options => options.GenericMergeStrategy()),
            [new ActiveEntityAuditStateBehavior<RestorableEntry>(new() { AuditUserIdentity = actor, SoftDeleteEnabled = true })]);

    private static async Task<RestorableEntry> SeedDeletedAsync(DbContextOptions<RestoreContext> options)
    {
        await using (var context = new RestoreContext(options, "tenant-a"))
        {
            await context.Database.EnsureCreatedAsync();
            var entity = new RestorableEntry { Id = Guid.NewGuid(), TenantId = "tenant-a", Name = "Stored entry" };
            (await entity.InsertAsync(Session(context, "creator"))).IsSuccess.ShouldBeTrue();
            (await entity.DeleteAsync(Session(context, "deleter"))).IsSuccess.ShouldBeTrue();
        }

        await using var reader = new RestoreContext(options, "tenant-a");
        return await reader.Entries.AsNoTracking().SingleAsync();
    }

    /// <summary>Provides an audit-backed soft-delete entity with a tenant and an optimistic version.</summary>
    /// <example><code>var entry = new RestorableEntry { Id = Guid.NewGuid(), TenantId = "tenant-a" };</code></example>
    public sealed class RestorableEntry : ActiveEntity<RestorableEntry, Guid>, IAuditable, IConcurrency
    {
        /// <summary>Gets or sets the tenant owning this row.</summary>
        /// <example><code>entry.TenantId = "tenant-a";</code></example>
        public string TenantId { get; set; }

        /// <summary>Gets or sets the payload preserved across deletion and restoration.</summary>
        /// <example><code>entry.Name = "Stored entry";</code></example>
        public string Name { get; set; }

        /// <summary>Gets or sets the retained audit metadata.</summary>
        /// <example><code>var created = entry.AuditState.CreatedDate;</code></example>
        public AuditState AuditState { get; set; } = new();

        /// <summary>Gets or sets the optimistic version.</summary>
        /// <example><code>var version = entry.ConcurrencyVersion;</code></example>
        public Guid ConcurrencyVersion { get; set; }

    }

    /// <summary>Maps the restore fixture with audit JSON and a tenant filter.</summary>
    /// <example><code>await using var context = new RestoreContext(options, "tenant-a");</code></example>
    public sealed class RestoreContext(DbContextOptions<RestoreContext> options, string tenantId) : DbContext(options)
    {
        /// <summary>Gets the tenant permitted in this scope.</summary>
        /// <example><code>var tenant = context.TenantId;</code></example>
        public string TenantId { get; } = tenantId;

        /// <summary>Gets retained entries through the configured tenant filter.</summary>
        /// <example><code>var retained = await context.Entries.SingleAsync();</code></example>
        public DbSet<RestorableEntry> Entries => this.Set<RestorableEntry>();

        /// <summary>Maps the audit-owned JSON, explicit version, and tenant boundary.</summary>
        /// <example><code>await context.Database.EnsureCreatedAsync();</code></example>
        protected override void OnModelCreating(ModelBuilder builder)
        {
            var entry = builder.Entity<RestorableEntry>();
            entry.HasKey(entity => entity.Id);
            entry.Property(entity => entity.Id).ValueGeneratedNever();
            entry.Property(entity => entity.ConcurrencyVersion).IsConcurrencyToken().ValueGeneratedNever();
            entry.OwnsOneAuditStateToJson();
            entry.Ignore(entity => entity.DomainEvents);
            entry.HasQueryFilter(entity => entity.TenantId == this.TenantId);
        }
    }
}
