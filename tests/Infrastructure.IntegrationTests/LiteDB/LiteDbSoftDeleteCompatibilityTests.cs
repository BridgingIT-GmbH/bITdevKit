// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.LiteDB;

using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Repositories;
using BridgingIT.DevKit.Infrastructure.LiteDb.Repositories;

/// <summary>Verifies the existing repository deletion contract against a reopened LiteDB database.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~LiteDbSoftDeleteCompatibilityTests</code></example>
public sealed class LiteDbSoftDeleteCompatibilityTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("bdk-marker-compatibility-");

    /// <summary>Preserves both marker constructors and the visibility-only Boolean argument.</summary>
    /// <example><code>await suite.Delete_MarkerConstructors_RetainStoredRow(0, true);</code></example>
    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task Delete_MarkerConstructors_RetainStoredRow(int constructor, bool byId)
    {
        global::LiteDB.LiteDBPragmas.I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS();
        var file = Path.Combine(this.directory.FullName, "records.db");
        var id = Guid.NewGuid();
        using (var context = new LiteDbContext(file))
        {
            var inner = new LiteDbGenericRepository<Entry>(o => o.DbContext(context));
            var entry = await inner.InsertAsync(new Entry { Id = id });
            var sut = Decorate(inner, constructor);

            (byId ? await sut.DeleteAsync(id) : await sut.DeleteAsync(entry)).ShouldBe(RepositoryActionResult.Deleted);
        }

        using var reopened = new LiteDbContext(file);
        var raw = new LiteDbGenericRepository<Entry>(o => o.DbContext(reopened));
        (await raw.FindOneAsync(id)).Deleted.ShouldBe(true);
        var sutReader = Decorate(raw, constructor);
        (await sutReader.FindOneAsync(id) is not null).ShouldBe(constructor == 2);
        (await sutReader.ExistsAsync(id)).ShouldBe(constructor == 2);
    }

    /// <summary>Leaves undecorated marker repositories with their existing physical deletion behavior.</summary>
    /// <example><code>await suite.Delete_UndecoratedMarker_RemovesStoredRow(true);</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_UndecoratedMarker_RemovesStoredRow(bool byId)
    {
        global::LiteDB.LiteDBPragmas.I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS();
        var file = Path.Combine(this.directory.FullName, "records.db");
        var id = Guid.NewGuid();
        using (var context = new LiteDbContext(file))
        {
            var sut = new LiteDbGenericRepository<Entry>(o => o.DbContext(context));
            var entry = await sut.InsertAsync(new Entry { Id = id });
            (byId ? await sut.DeleteAsync(id) : await sut.DeleteAsync(entry)).ShouldBe(RepositoryActionResult.Deleted);
        }

        using var reopened = new LiteDbContext(file);
        (await new LiteDbGenericRepository<Entry>(o => o.DbContext(reopened)).FindOneAsync(id)).ShouldBeNull();
    }

    /// <summary>Applies the selected visibility mode to each read path while preserving caller criteria.</summary>
    /// <example><code>await suite.Reads_VisibilityOption_PreservesSelection(false, true);</code></example>
    [Theory]
    [InlineData(true, null)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, null)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Reads_VisibilityOption_PreservesSelection(bool excludeDeleted, bool? deleted)
    {
        global::LiteDB.LiteDBPragmas.I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS();
        var file = Path.Combine(this.directory.FullName, "reads.db");
        Guid selectedId;
        using (var context = new LiteDbContext(file))
        {
            var inner = new LiteDbGenericRepository<Entry>(o => o.DbContext(context));
            await inner.InsertAsync(new Entry { Id = Guid.NewGuid() });
            var selected = new Entry { Id = Guid.NewGuid() };
            if (deleted.HasValue) selected.SetDeleted(deleted.Value);
            await inner.InsertAsync(selected);
            selectedId = selected.Id;
        }

        using var reopened = new LiteDbContext(file);
        var raw = new LiteDbGenericRepository<Entry>(o => o.DbContext(reopened));
        var sut = new RepositorySoftDeleteBehavior<Entry>(raw, excludeDeleted);
        var specification = new Specification<Entry>(entry => entry.Id == selectedId);
        var visible = !excludeDeleted || deleted != true;

        ((await sut.FindOneAsync(selectedId))?.Id).ShouldBe(visible ? selectedId : (Guid?)null);
        (await sut.ExistsAsync(selectedId)).ShouldBe(visible);
        ((await sut.FindOneAsync(specification))?.Id).ShouldBe(visible ? selectedId : (Guid?)null);
        ((await sut.FindOneAsync([specification]))?.Id).ShouldBe(visible ? selectedId : (Guid?)null);
        (await sut.FindAllAsync(specification)).Count().ShouldBe(visible ? 1 : 0);
        (await sut.CountAsync(specification)).ShouldBe(visible ? 1 : 0);
        (await sut.ProjectAllAsync(specification, entry => entry.Id)).Count().ShouldBe(visible ? 1 : 0);
        (await sut.CountAsync()).ShouldBe(visible ? 2 : 1);
        var missing = Guid.NewGuid();
        (await sut.FindOneAsync(missing)).ShouldBeNull();
        (await sut.ExistsAsync(missing)).ShouldBeFalse();
        (await sut.FindOneAsync(new Specification<Entry>(entry => entry.Id == missing))).ShouldBeNull();
    }

    private static IGenericRepository<Entry> Decorate(IGenericRepository<Entry> inner, int constructor) => constructor switch
    {
        0 => new RepositorySoftDeleteBehavior<Entry>(inner),
        1 => new RepositorySoftDeleteBehavior<Entry>(inner, true),
        _ => new RepositorySoftDeleteBehavior<Entry>(inner, false)
    };

    /// <summary>Removes the owned files after all sessions have closed.</summary>
    /// <example><code>suite.Dispose();</code></example>
    public void Dispose() => this.directory.Delete(true);

    /// <summary>Represents a marker-only repository entity.</summary>
    /// <example><code>var entry = new Entry();</code></example>
    public sealed class Entry : Entity<Guid>, ISoftDeletable
    {
        /// <inheritdoc />
        public bool? Deleted { get; private set; }

        /// <inheritdoc />
        public void SetDeleted(bool value = true) => this.Deleted = value;
    }
}
