// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.LiteDB.ActiveEntity;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Repositories;
using BridgingIT.DevKit.Infrastructure.LiteDb;
using global::LiteDB;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Verifies durable deletion and read visibility for the current ActiveEntity API.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~LiteDbActiveEntityDeletionTests</code></example>
[Collection(nameof(LiteDbActiveEntityTestCollection))]
[IntegrationTest("Infrastructure")]
public class LiteDbActiveEntityDeletionTests
{
    /// <summary>Checks an audited delete against the BSON document reopened from disk.</summary>
    /// <example><code>await new LiteDbActiveEntityDeletionTests().DeleteAsync_WithAuditAndSoftDeleteMarkers_RetainsMappedDocumentAfterReopen();</code></example>
    [Fact]
    public async Task DeleteAsync_WithAuditAndSoftDeleteMarkers_RetainsMappedDocumentAfterReopen()
    {
        var directory = Directory.CreateTempSubdirectory("bdk-litedb-soft-delete-");
        try
        {
            var file = Path.Combine(directory.FullName, "ledger.db");
            Guid id;
            Guid version;
            Guid referenceId;
            DateTimeOffset created;
            await using (var host = CreateHost(file))
            {
                var provider = host.Get<SoftLedgerEntry, Guid>();
                var audit = new ActiveEntityAuditStateBehavior<SoftLedgerEntry>(new() { AuditUserIdentity = "operator" });
                var sut = new ActiveEntityContext<SoftLedgerEntry, Guid>(provider, [audit]);
                var reference = (await host.Get<LedgerItem<Guid>, Guid>().InsertAsync(new LedgerItem<Guid>())).Value;
                referenceId = reference.Id;
                var entry = new SoftLedgerEntry { Name = "Original description", Reference = reference };
                (await entry.InsertAsync(sut)).IsSuccess.ShouldBeTrue();
                id = entry.Id;
                version = entry.ConcurrencyVersion;
                created = entry.AuditState.CreatedDate;

                entry.Name = "Unwritten description";
                entry.Reference = null;
                (await entry.DeleteAsync(sut)).IsSuccess.ShouldBeTrue();
            }

            using (var database = new LiteDatabase(file))
            {
                var stored = database.GetCollection("soft_ledger").FindById(id);
                stored.ShouldNotBeNull();
                stored["removed"].AsBoolean.ShouldBeTrue();
                stored[nameof(SoftLedgerEntry.Name)].AsString.ShouldBe("Original description");
                stored[nameof(SoftLedgerEntry.Reference)].AsDocument["$id"].AsGuid.ShouldBe(referenceId);
                stored[nameof(SoftLedgerEntry.ConcurrencyVersion)].AsGuid.ShouldNotBe(version);
                var auditState = stored[nameof(SoftLedgerEntry.AuditState)].AsDocument;
                auditState[nameof(AuditState.CreatedBy)].AsString.ShouldBe("operator");
                auditState[nameof(AuditState.DeletedBy)].AsString.ShouldBe("operator");
                var audit = database.Mapper.ToObject<AuditState>(auditState);
                audit.CreatedDate.ShouldBe(created, TimeSpan.FromMilliseconds(1));
                audit.DeletedDate.ShouldNotBeNull();
            }

            await using var reopened = CreateHost(file);
            var sutAfterReopen = reopened.Get<SoftLedgerEntry, Guid>();
            (await sutAfterReopen.FindOneAsync(id)).HasError<NotFoundError>().ShouldBeTrue();
            (await sutAfterReopen.ExistsAsync(id)).Value.ShouldBeFalse();
            (await sutAfterReopen.CountAsync()).Value.ShouldBe(0);
            (await sutAfterReopen.FindAllIdsPagedAsync()).Value.ShouldBeEmpty();
        }
        finally { directory.Delete(true); }
    }

    /// <summary>Checks visibility and set selection for each nullable deletion flag.</summary>
    /// <example><code>await new LiteDbActiveEntityDeletionTests().DeleteAsync_WithOnlySoftDeleteMarker_HidesTrueAndKeepsFalseAndNullVisible();</code></example>
    [Fact]
    public async Task DeleteAsync_WithOnlySoftDeleteMarker_HidesTrueAndKeepsFalseAndNullVisible()
    {
        await using var host = CreateHost();
        var provider = host.Get<SoftLedgerItem, Guid>();
        var sut = new ActiveEntityContext<SoftLedgerItem, Guid>(provider, []);
        var deleted = new SoftLedgerItem();
        var visible = new SoftLedgerItem();
        var explicitlyVisible = new SoftLedgerItem();
        explicitlyVisible.SetDeleted(false);
        foreach (var item in new[] { deleted, visible, explicitlyVisible })
        {
            (await item.InsertAsync(sut)).IsSuccess.ShouldBeTrue();
        }

        (await SoftLedgerItem.DeleteAsync(sut, deleted.Id)).IsSuccess.ShouldBeTrue();

        (await provider.FindAllIdsAsync()).Value.ShouldBe([visible.Id, explicitlyVisible.Id], ignoreOrder: true);
        (await provider.DeleteSetAsync(new Specification<SoftLedgerItem>(_ => true))).Value.ShouldBe(2);
        (await provider.CountAsync()).Value.ShouldBe(0);
    }

    /// <summary>Checks that rejected and rolled-back deletes preserve visibility.</summary>
    /// <example><code>await new LiteDbActiveEntityDeletionTests().DeleteAsync_WithStaleVersionOrCallbackVeto_KeepsRowVisible();</code></example>
    [Fact]
    public async Task DeleteAsync_WithStaleVersionOrCallbackVeto_KeepsRowVisible()
    {
        await using var host = CreateHost();
        var sut = host.Get<SoftLedgerEntry, Guid>();
        var entry = (await sut.InsertAsync(new SoftLedgerEntry())).Value;
        var stale = (await sut.FindOneAsync(entry.Id)).Value;
        (await sut.UpdateAsync(entry)).IsSuccess.ShouldBeTrue();

        (await sut.DeleteAsync(stale)).HasError<ConcurrencyError>().ShouldBeTrue();
        var result = await sut.DeleteAsync(entry, new ActiveEntityCallbackOptions<SoftLedgerEntry, Guid>
        {
            AfterDeleteAsync = (_, _) => Task.FromResult(Result.Failure(new ValidationError("Rejected")))
        });

        result.HasError<ValidationError>().ShouldBeTrue();
        var stored = (await sut.FindOneAsync(entry.Id)).Value;
        stored.Deleted.ShouldBeNull();
        stored.AuditState.DeletedDate.ShouldBeNull();
        stored.ConcurrencyVersion.ShouldBe(entry.ConcurrencyVersion);

        (await sut.BeginTransactionAsync()).IsSuccess.ShouldBeTrue();
        (await sut.DeleteAsync(entry)).IsSuccess.ShouldBeTrue();
        (await sut.CountAsync()).Value.ShouldBe(0);
        (await sut.RollbackAsync()).IsSuccess.ShouldBeTrue();
        (await sut.FindOneAsync(entry.Id)).Value.Deleted.ShouldBeNull();
        entry.ConcurrencyVersion.ShouldBe(stored.ConcurrencyVersion);
    }

    /// <summary>Checks that audit soft-delete intent cannot remove a document by accident.</summary>
    /// <example><code>await new LiteDbActiveEntityDeletionTests().DeleteAsync_AuditMarkerWithoutSoftDeleteContract_RequiresHardDeleteConfiguration();</code></example>
    [Fact]
    public async Task DeleteAsync_AuditMarkerWithoutSoftDeleteContract_RequiresHardDeleteConfiguration()
    {
        await using var host = new LiteDbActiveEntityTestHost();
        var sut = new ActiveEntityContext<LedgerEntry, Guid>(host.Provider, [new ActiveEntityAuditStateBehavior<LedgerEntry>()]);
        var entry = new LedgerEntry();
        (await entry.InsertAsync(sut)).IsSuccess.ShouldBeTrue();

        (await entry.DeleteAsync(sut)).HasError<InvalidOperationError>().ShouldBeTrue();
        var stored = (await host.Provider.FindOneAsync(entry.Id)).Value;
        stored.AuditState.DeletedDate.ShouldBeNull();

        var hardDelete = new ActiveEntityContext<LedgerEntry, Guid>(host.Provider,
            [new ActiveEntityAuditStateBehavior<LedgerEntry>(new() { SoftDeleteEnabled = false })]);
        (await stored.DeleteAsync(hardDelete)).IsSuccess.ShouldBeTrue();
        (await host.Provider.FindOneAsync(entry.Id)).HasError<NotFoundError>().ShouldBeTrue();
    }

    /// <summary>Checks stored creation metadata after an audited detached upsert.</summary>
    /// <example><code>await new LiteDbActiveEntityDeletionTests().UpsertAsync_WithDetachedAuditState_PreservesOriginalCreation();</code></example>
    [Fact]
    public async Task UpsertAsync_WithDetachedAuditState_PreservesOriginalCreation()
    {
        await using var host = new LiteDbActiveEntityTestHost();
        var sut = new ActiveEntityContext<LedgerEntry, Guid>(host.Provider,
            [new ActiveEntityAuditStateBehavior<LedgerEntry>(new() { AuditUserIdentity = "editor" })]);
        var original = new LedgerEntry();
        original.AuditState.SetCreated("creator", "Original creation");
        (await host.Provider.InsertAsync(original)).IsSuccess.ShouldBeTrue();
        var detached = new LedgerEntry { Id = original.Id, ConcurrencyVersion = original.ConcurrencyVersion };

        var result = await detached.UpsertAsync(sut);

        result.Value.action.ShouldBe(RepositoryActionResult.Updated);
        var stored = (await host.Provider.FindOneAsync(original.Id)).Value;
        stored.AuditState.CreatedBy.ShouldBe("creator");
        stored.AuditState.CreatedDescription.ShouldBe("Original creation");
        stored.AuditState.CreatedDate.ShouldBe(original.AuditState.CreatedDate, TimeSpan.FromMilliseconds(1));
        stored.AuditState.UpdatedBy.ShouldBe("editor");
    }

    private static LiteDbActiveEntityTestHost CreateHost(string file = null) => new(
        file: file,
        configureDatabase: options => options.ConfigureMapper = mapper => mapper.Entity<SoftLedgerEntry>()
            .Field(entry => entry.Deleted, "removed")
            .DbRef(entry => entry.Reference, "references"),
        configureServices: services => services.AddActiveEntity(configuration =>
        {
            configuration.For<SoftLedgerEntry, Guid>().UseLiteDbProvider(options => options.CollectionName = "soft_ledger");
            configuration.For<SoftLedgerItem, Guid>().UseLiteDbProvider();
        }));

    /// <summary>A named ledger document with audit metadata and an optimistic token.</summary>
    /// <example><code>var entry = new SoftLedgerEntry { Name = "Adjustment" };</code></example>
    public class SoftLedgerEntry : ActiveEntity<SoftLedgerEntry, Guid>, ISoftDeletable, IAuditable, IConcurrency
    {
        /// <summary>Gets or sets the entry description.</summary>
        /// <example><code>entry.Name = "Adjustment";</code></example>
        public string Name { get; set; }

        /// <summary>Gets or sets the mapped related ledger item.</summary>
        /// <example><code>entry.Reference = relatedItem;</code></example>
        public LedgerItem<Guid> Reference { get; set; }

        /// <inheritdoc />
        public AuditState AuditState { get; set; } = new();

        /// <inheritdoc />
        public Guid ConcurrencyVersion { get; set; }

        /// <inheritdoc />
        public bool? Deleted { get; private set; }

        /// <inheritdoc />
        public void SetDeleted(bool value = true) => this.Deleted = value;
    }

    /// <summary>A ledger document that uses the soft-delete marker alone.</summary>
    /// <example><code>var item = new SoftLedgerItem();</code></example>
    public class SoftLedgerItem : ActiveEntity<SoftLedgerItem, Guid>, ISoftDeletable
    {
        /// <inheritdoc />
        public bool? Deleted { get; private set; }

        /// <inheritdoc />
        public void SetDeleted(bool value = true) => this.Deleted = value;
    }
}
