// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Domain.UnitTests.Repositories;

using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Repositories;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Locks the existing marker decorator constructors and undecorated in-memory deletion behavior.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~RepositorySoftDeleteBehaviorTests</code></example>
public sealed class RepositorySoftDeleteBehaviorTests
{
    /// <summary>All constructor variants retain deleted rows and honor their read visibility option.</summary>
    /// <example><code>await suite.Delete_Constructors_PreserveRetention(0, true);</code></example>
    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task Delete_Constructors_PreserveRetention(int constructor, bool byId)
    {
        var storage = new InMemoryContext<Entry>();
        var inner = Create(storage);
        var entry = await inner.InsertAsync(new Entry { Id = Guid.NewGuid() });
        var sut = Decorate(inner, constructor);

        var result = byId ? await sut.DeleteAsync(entry.Id) : await sut.DeleteAsync(entry);

        result.ShouldBe(RepositoryActionResult.Deleted);
        var fresh = Create(storage);
        (await fresh.FindOneAsync(entry.Id)).Deleted.ShouldBe(true);
        var reader = Decorate(fresh, constructor);
        (await reader.FindOneAsync(entry.Id) is not null).ShouldBe(constructor == 2);
        (await reader.ExistsAsync(entry.Id)).ShouldBe(constructor == 2);
    }

    /// <summary>An interface alone does not change the underlying repository's physical delete.</summary>
    /// <example><code>await suite.Delete_UndecoratedRepository_RemovesRow(true);</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_UndecoratedRepository_RemovesRow(bool byId)
    {
        var storage = new InMemoryContext<Entry>();
        var sut = Create(storage);
        var entry = await sut.InsertAsync(new Entry { Id = Guid.NewGuid() });

        (byId ? await sut.DeleteAsync(entry.Id) : await sut.DeleteAsync(entry)).ShouldBe(RepositoryActionResult.Deleted);

        (await Create(storage).FindOneAsync(entry.Id)).ShouldBeNull();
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
        var inner = Create(new());
        await inner.InsertAsync(new Entry { Id = Guid.NewGuid() });
        var selected = new Entry { Id = Guid.NewGuid() };
        if (deleted.HasValue) selected.SetDeleted(deleted.Value);
        await inner.InsertAsync(selected);
        var sut = new RepositorySoftDeleteBehavior<Entry>(inner, excludeDeleted);
        var specification = new Specification<Entry>(entry => entry.Id == selected.Id);
        var visible = !excludeDeleted || deleted != true;

        ((await sut.FindOneAsync(selected.Id))?.Id).ShouldBe(visible ? selected.Id : (Guid?)null);
        (await sut.ExistsAsync(selected.Id)).ShouldBe(visible);
        ((await sut.FindOneAsync(specification))?.Id).ShouldBe(visible ? selected.Id : (Guid?)null);
        ((await sut.FindOneAsync([specification]))?.Id).ShouldBe(visible ? selected.Id : (Guid?)null);
        (await sut.FindAllAsync(specification)).Count().ShouldBe(visible ? 1 : 0);
        (await sut.CountAsync(specification)).ShouldBe(visible ? 1 : 0);
        (await sut.ProjectAllAsync(specification, entry => entry.Id)).Count().ShouldBe(visible ? 1 : 0);
        (await sut.CountAsync()).ShouldBe(visible ? 2 : 1);
        var missing = Guid.NewGuid();
        (await sut.FindOneAsync(missing)).ShouldBeNull();
        (await sut.ExistsAsync(missing)).ShouldBeFalse();
        (await sut.FindOneAsync(new Specification<Entry>(entry => entry.Id == missing))).ShouldBeNull();
    }

    private static InMemoryRepository<Entry> Create(InMemoryContext<Entry> context) => new(NullLoggerFactory.Instance, context);

    private static IGenericRepository<Entry> Decorate(IGenericRepository<Entry> inner, int constructor) => constructor switch
    {
        0 => new RepositorySoftDeleteBehavior<Entry>(inner),
        1 => new RepositorySoftDeleteBehavior<Entry>(inner, true),
        _ => new RepositorySoftDeleteBehavior<Entry>(inner, false)
    };

    /// <summary>Supplies a marker-only model for compatibility checks.</summary>
    /// <example><code>var entry = new Entry();</code></example>
    public sealed class Entry : Entity<Guid>, ISoftDeletable
    {
        /// <inheritdoc />
        public bool? Deleted { get; private set; }

        /// <inheritdoc />
        public void SetDeleted(bool value = true) => this.Deleted = value;
    }
}
