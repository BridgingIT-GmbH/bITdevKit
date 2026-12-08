// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.ActiveEntity;

using BridgingIT.DevKit.Domain.Repositories;
using BridgingIT.DevKit.Infrastructure.EntityFramework;
using BridgingIT.DevKit.Infrastructure.EntityFramework.Repositories;
using Microsoft.EntityFrameworkCore;

public abstract partial class GenericEntityMergeStrategyTests
{
    /// <summary>Checks that new children with generated keys are staged independently of EF's automatic change detection.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MergeAsync_NewGeneratedChildren_StagesInsertions</code></example>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task MergeAsync_NewGeneratedChildren_StagesInsertions(bool assignedKey, bool autoDetectChanges)
    {
        var stored = new GeneratedStringRoot { Items = [new GeneratedStringItem { Name = "original" }] };
        await using var database = await this.CreateDatabaseAsync(stored);
        await using var writer = database.Open();
        writer.ChangeTracker.AutoDetectChangesEnabled = autoDetectChanges;
        var existingItem = stored.Items.Single();
        var incoming = new GeneratedStringRoot
        {
            Id = stored.Id,
            Items =
            [
                new GeneratedStringItem { Id = existingItem.Id, Name = "edited" },
                new GeneratedStringItem { Id = assignedKey ? "client-key" : null, Name = "first" },
                new GeneratedStringItem { Name = "second" }
            ]
        };

        var sut = await GenericEntityMergeStrategy.MergeAsync(writer, incoming);
        sut.ShouldBeSuccess();
        await writer.SaveChangesAsync();

        await using var reader = database.Open();
        var items = await reader.Set<GeneratedStringItem>().OrderBy(i => i.Name).ToListAsync();
        items.Select(i => i.Name).ShouldBe(["edited", "first", "second"]);
        items.Select(i => i.Id).Distinct().Count().ShouldBe(3);
        items.ShouldAllBe(i => i.RootId == stored.Id);
        if (assignedKey)
        {
            items.Single(i => i.Name == "first").Id.ShouldBe("client-key");
        }
    }

    /// <summary>Checks that a submitted child's parent reference cannot move it out of the collection being merged.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MergeAsync_ConflictingChildParent_KeepsCollectionMembership</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MergeAsync_ConflictingChildParent_KeepsCollectionMembership(bool newChild)
    {
        await using var database = await this.CreateDatabaseAsync(CreateGraph());
        await using (var seed = database.Open())
        {
            seed.Add(new Root { Id = 42, Name = "unrelated" });
            await seed.SaveChangesAsync();
        }

        await using var writer = database.Open();
        var incoming = CreateGraph();
        var child = incoming.Items.Single();
        child.RootId = 42;
        child.Root = new Root { Id = 42, Name = "unrelated" };
        if (newChild)
        {
            child.Id = 3;
            child.Lines.Clear();
        }

        var sut = await GenericEntityMergeStrategy.MergeAsync(writer, incoming);
        sut.ShouldBeSuccess();
        await writer.SaveChangesAsync();

        await using var reader = database.Open();
        var persisted = await reader.Set<Item>().SingleAsync();
        persisted.Id.ShouldBe(child.Id);
        persisted.RootId.ShouldBe(incoming.Id);
    }

    /// <summary>Checks that a tracked child edit invalidates that child's previous version without renewing untouched siblings.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MergeAsync_TrackedChildEdit_RejectsAnOlderChildVersion</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MergeAsync_TrackedChildEdit_RejectsAnOlderChildVersion(bool throughRepository)
    {
        var stored = CreateVersionedGraph();
        stored.Items.Add(new VersionedItem { Id = 3, VersionedRootId = 1, Name = "untouched", ConcurrencyVersion = SubmittedVersion });
        await using var database = await this.CreateDatabaseAsync(stored);
        Guid currentRootVersion;
        await using (var writer = database.Open())
        {
            var tracked = await writer.Set<VersionedRoot>().Include(r => r.Items).SingleAsync();
            tracked.Items.Single(i => i.Id == 2).Name = "tracked edit";
            if (throughRepository)
            {
                var sut = new EntityFrameworkGenericRepository<VersionedRoot>(b => b.DbContext(writer).GenericMergeStrategy());
                (await sut.UpdateResultAsync(tracked)).ShouldBeSuccess();
            }
            else
            {
                (await GenericEntityMergeStrategy.MergeAsync(writer, tracked)).ShouldBeSuccess();
                await writer.SaveChangesAsync();
            }

            currentRootVersion = tracked.ConcurrencyVersion;
        }

        await using (var competingWriter = database.Open())
        {
            var stale = CreateVersionedGraph();
            stale.ConcurrencyVersion = currentRootVersion;
            stale.Items.Single().Name = "stale edit";
            stale.Items.Add(new VersionedItem { Id = 3, VersionedRootId = 1, Name = "untouched", ConcurrencyVersion = SubmittedVersion });
            (await GenericEntityMergeStrategy.MergeAsync(competingWriter, stale)).ShouldBeSuccess();
            await Should.ThrowAsync<DbUpdateConcurrencyException>(() => competingWriter.SaveChangesAsync());
        }

        await using var reader = database.Open();
        var saved = await reader.Set<VersionedRoot>().Include(r => r.Items).SingleAsync();
        saved.ConcurrencyVersion.ShouldBe(currentRootVersion);
        saved.Items.Single(i => i.Id == 2).Name.ShouldBe("tracked edit");
        saved.Items.Single(i => i.Id == 3).ConcurrencyVersion.ShouldBe(SubmittedVersion);
    }

    /// <summary>Checks that merging a detached snapshot preserves a pending deletion of the same root.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MergeAsync_RootMarkedDeleted_PreservesTheDelete</code></example>
    [Fact]
    public async Task MergeAsync_RootMarkedDeleted_PreservesTheDelete()
    {
        await using var database = await this.CreateDatabaseAsync(CreateVersionedGraph());
        await using var writer = database.Open();
        var tracked = await writer.Set<VersionedRoot>().SingleAsync();
        writer.Remove(tracked);

        var result = await GenericEntityMergeStrategy.MergeAsync(writer, CreateVersionedGraph());

        result.IsFailure.ShouldBeTrue();
        result.HasError<NotFoundError>().ShouldBeTrue();
        writer.Entry(tracked).State.ShouldBe(EntityState.Deleted);
        await writer.SaveChangesAsync();
        await using var reader = database.Open();
        (await reader.Set<VersionedRoot>().AnyAsync()).ShouldBeFalse();
    }
}
