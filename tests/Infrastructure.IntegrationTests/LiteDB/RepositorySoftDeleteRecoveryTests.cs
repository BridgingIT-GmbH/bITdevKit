// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.LiteDB;

using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Repositories;
using BridgingIT.DevKit.Infrastructure.LiteDb;
using BridgingIT.DevKit.Infrastructure.LiteDb.Repositories;
using Microsoft.Extensions.Logging.Abstractions;
using MarkerEntry = BridgingIT.DevKit.Shared.Domain.AuditStatePersistenceContractTests.MarkerEntry;
using AuditEntry = BridgingIT.DevKit.Shared.Domain.AuditStatePersistenceContractTests.AuditEntry;

/// <summary>Runs deletion recovery and concurrency requirements on both native non-relational repositories.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~RepositorySoftDeleteRecoveryTests</code></example>
public sealed class RepositorySoftDeleteRecoveryTests
{
    /// <summary>A stale caller must not retire a newer version.</summary>
    /// <example><code>await suite.MarkerDelete_StaleVersion_RejectsDeletion(true);</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MarkerDelete_StaleVersion_RejectsDeletion(bool liteDb)
    {
        using var store = new Store(liteDb);
        var raw = store.Open<MarkerEntry>();
        var current = await raw.InsertAsync(new MarkerEntry { Id = Guid.NewGuid(), Name = "Original" });
        var stale = current.Clone();
        current.Name = "Newer edit";
        await raw.UpdateAsync(current);
        var version = current.ConcurrencyVersion;
        var sut = new RepositorySoftDeleteBehavior<MarkerEntry>(store.Open<MarkerEntry>());

        var error = await Record.ExceptionAsync(() => sut.DeleteAsync(stale));

        (error is ConcurrencyException || error is LiteDbProviderException failure && failure.Errors.Any(e => e is ConcurrencyError)).ShouldBeTrue(error?.ToString());
        var saved = await store.Open<MarkerEntry>().FindOneAsync(current.Id);
        saved.Deleted.ShouldBeNull();
        saved.Name.ShouldBe("Newer edit");
        saved.ConcurrencyVersion.ShouldBe(version);
        stale.Deleted.ShouldBeNull();
    }

    /// <summary>A rejected inner update must not mutate either caller state or the stored row.</summary>
    /// <example><code>await suite.MarkerDelete_FailedUpdate_NextInsertDoesNotDelete(true, false);</code></example>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task MarkerDelete_FailedUpdate_NextInsertDoesNotDelete(bool liteDb, bool byId)
    {
        using var store = new Store(liteDb);
        var raw = store.Open<MarkerEntry>();
        var entry = await raw.InsertAsync(new MarkerEntry { Id = Guid.NewGuid(), Name = "Retained" });
        var version = entry.ConcurrencyVersion;
        var failing = Substitute.For<IGenericRepository<MarkerEntry>>();
        failing.FindOneAsync(Arg.Any<object>(), Arg.Any<IFindOptions<MarkerEntry>>(), Arg.Any<CancellationToken>())
            .Returns(call => raw.FindOneAsync(call[0], call.Arg<IFindOptions<MarkerEntry>>(), call.Arg<CancellationToken>()));
        failing.UpdateAsync(Arg.Any<MarkerEntry>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<MarkerEntry>(new InvalidOperationException("Rejected write")));
        var sut = new RepositorySoftDeleteBehavior<MarkerEntry>(failing);

        await Should.ThrowAsync<InvalidOperationException>(() => byId ? sut.DeleteAsync(entry.Id) : sut.DeleteAsync(entry));
        await raw.InsertAsync(new MarkerEntry { Id = Guid.NewGuid(), Name = "Unrelated insert" });

        var retained = await store.Open<MarkerEntry>().FindOneAsync(entry.Id);
        retained.Deleted.ShouldBeNull();
        retained.ConcurrencyVersion.ShouldBe(version);
        entry.Deleted.ShouldBeNull();
        entry.ConcurrencyVersion.ShouldBe(version);
    }

    /// <summary>Neither deletion overload can create a missing audited entity.</summary>
    /// <example><code>await suite.AuditDelete_MissingRow_NeverInserts(true, true);</code></example>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AuditDelete_MissingRow_NeverInserts(bool liteDb, bool byId)
    {
        using var store = new Store(liteDb);
        var sut = new RepositoryAuditStateBehavior<AuditEntry>(store.Open<AuditEntry>());
        var entry = new AuditEntry { Id = Guid.NewGuid(), Name = "Missing" };

        (byId ? await sut.DeleteAsync(entry.Id) : await sut.DeleteAsync(entry)).ShouldBeOneOf(RepositoryActionResult.None, RepositoryActionResult.NotFound);

        (await store.Open<AuditEntry>().CountAsync()).ShouldBe(0);
        entry.AuditState.Deleted.ShouldBeNull();
    }

    /// <summary>Retains audited rows and creation metadata through both deletion overloads.</summary>
    /// <example><code>await suite.AuditDelete_ExistingRow_RetainsAuditAndData(true, false);</code></example>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AuditDelete_ExistingRow_RetainsAuditAndData(bool liteDb, bool byId)
    {
        using var store = new Store(liteDb);
        var sut = new RepositoryAuditStateBehavior<AuditEntry>(store.Open<AuditEntry>());
        var entry = await sut.InsertAsync(new AuditEntry { Id = Guid.NewGuid(), Name = "Audited row" });
        var created = (await store.Open<AuditEntry>().FindOneAsync(entry.Id)).AuditState.CreatedDate;

        (byId ? await sut.DeleteAsync(entry.Id) : await sut.DeleteAsync(entry)).ShouldBe(RepositoryActionResult.Deleted);

        var retained = await store.Open<AuditEntry>().FindOneAsync(entry.Id);
        retained.Name.ShouldBe("Audited row");
        retained.AuditState.Deleted.ShouldBe(true);
        retained.AuditState.DeletedDate.ShouldNotBeNull();
        retained.AuditState.CreatedDate.ShouldBe(created);
        (await sut.ExistsAsync(entry.Id)).ShouldBeFalse();
    }

    /// <summary>The native update path rejects a missing row instead of delegating to insertion.</summary>
    /// <example><code>await suite.Update_MissingRow_NeverInserts(true);</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Update_MissingRow_NeverInserts(bool liteDb)
    {
        using var store = new Store(liteDb);
        var sut = store.Open<MarkerEntry>();
        var error = await Record.ExceptionAsync(() => sut.UpdateAsync(new MarkerEntry { Id = Guid.NewGuid(), Name = "Missing" }));
        error.ShouldNotBeNull();
        (await store.Open<MarkerEntry>().CountAsync()).ShouldBe(0);
    }

    private sealed class Store : IDisposable
    {
        private readonly Dictionary<Type, object> tables = [];
        private readonly DirectoryInfo directory;
        private readonly LiteDbContext context;

        public Store(bool liteDb)
        {
            if (liteDb)
            {
                global::LiteDB.LiteDBPragmas.I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS();
                this.directory = Directory.CreateTempSubdirectory("bdk-soft-delete-recovery-");
                this.context = new LiteDbContext(Path.Combine(this.directory.FullName, "records.db"));
            }
        }

        public IGenericRepository<T> Open<T>() where T : class, IEntity
        {
            if (this.context is not null) return new LiteDbGenericRepository<T>(o => o.DbContext(this.context));
            if (!this.tables.TryGetValue(typeof(T), out var table)) this.tables.Add(typeof(T), table = new InMemoryContext<T>());
            return new InMemoryRepository<T>(NullLoggerFactory.Instance, (InMemoryContext<T>)table);
        }

        public void Dispose()
        {
            this.context?.Dispose();
            this.directory?.Delete(true);
        }
    }
}
