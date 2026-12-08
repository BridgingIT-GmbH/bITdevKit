// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.ActiveEntity;

using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Infrastructure.EntityFramework;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ValueGeneration;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Exercises the generic graph merge against a relational database.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~GenericEntityMergeStrategyTests</code></example>
[IntegrationTest("Infrastructure")]
public abstract partial class GenericEntityMergeStrategyTests(TestEnvironmentFixture fixture, string provider)
{
    private static readonly Guid SubmittedVersion = Guid.NewGuid();
    private static readonly Guid CompetingVersion = Guid.NewGuid();

    /// <summary>Checks that a stale root cannot change scalar values or replace a loaded collection.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MergeAsync_StaleRootVersion_RejectsTheWrite</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MergeAsync_StaleRootVersion_RejectsTheWrite(bool removeChild)
    {
        await using var database = await this.CreateDatabaseAsync(CreateVersionedGraph());
        await using var writer = database.Open(QueryTrackingBehavior.NoTracking);
        var incoming = await writer.Set<VersionedRoot>().Include(r => r.Items).SingleAsync();
        var winningName = removeChild ? incoming.Name : "competing order";
        await AdvanceRootVersionAsync(database, winningName);
        if (removeChild)
        {
            incoming.Items.Clear();
        }
        else
        {
            incoming.Name = "stale order";
        }

        var sut = await GenericEntityMergeStrategy.MergeAsync(writer, incoming);
        sut.ShouldBeSuccess();
        writer.Entry(sut.Value).Property(r => r.ConcurrencyVersion).OriginalValue.ShouldBe(SubmittedVersion);
        await Should.ThrowAsync<DbUpdateConcurrencyException>(() => writer.SaveChangesAsync());

        await using var reader = database.Open();
        var saved = await reader.Set<VersionedRoot>().Include(r => r.Items).SingleAsync();
        saved.Name.ShouldBe(winningName);
        saved.ConcurrencyVersion.ShouldBe(CompetingVersion);
        saved.Items.ShouldHaveSingleItem().Name.ShouldBe("original item");
    }

    /// <summary>Checks persisted token renewal on a root and matching child after a child-only edit.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MergeAsync_CurrentVersions_AdvanceRootAndChildTokens</code></example>
    [Fact]
    public async Task MergeAsync_CurrentVersions_AdvanceRootAndChildTokens()
    {
        await using var database = await this.CreateDatabaseAsync(CreateVersionedGraph());
        await using var writer = database.Open();
        var incoming = CreateVersionedGraph();
        incoming.Items.Single().Name = "edited item";

        var sut = await GenericEntityMergeStrategy.MergeAsync(writer, incoming);
        sut.ShouldBeSuccess();
        await writer.SaveChangesAsync();

        await using var reader = database.Open();
        var saved = await reader.Set<VersionedRoot>().Include(r => r.Items).SingleAsync();
        saved.Name.ShouldBe("original order");
        saved.ConcurrencyVersion.ShouldBe(sut.Value.ConcurrencyVersion);
        saved.ConcurrencyVersion.ShouldNotBe(SubmittedVersion);
        var child = saved.Items.ShouldHaveSingleItem();
        child.Name.ShouldBe("edited item");
        child.ConcurrencyVersion.ShouldBe(sut.Value.Items.Single().ConcurrencyVersion);
        child.ConcurrencyVersion.ShouldNotBe(SubmittedVersion);
        incoming.ConcurrencyVersion.ShouldBe(SubmittedVersion);
        incoming.Items.Single().ConcurrencyVersion.ShouldBe(SubmittedVersion);
    }

    /// <summary>Checks that ActiveEntity returns the saved versions for a subsequent disconnected write.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GenericMergeStrategy_CurrentVersions_ReturnsReusableAggregate</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GenericMergeStrategy_CurrentVersions_ReturnsReusableAggregate(bool upsert)
    {
        await using var database = await this.CreateDatabaseAsync(CreateVersionedGraph());
        var incoming = CreateVersionedGraph();
        incoming.Items.Single().Name = "edited item";

        await using (var writer = database.Open())
        {
            var sut = new EntityFrameworkActiveEntityProvider<VersionedRoot, int, MergeContext>(writer, b => b.GenericMergeStrategy());
            var result = upsert
                ? (await sut.UpsertAsync(incoming)).Map(v => v.entity)
                : await sut.UpdateAsync(incoming);

            result.IsSuccess.ShouldBeTrue(result.ToString());
            incoming = result.Value;
        }

        incoming.ConcurrencyVersion.ShouldNotBe(SubmittedVersion);
        var child = incoming.Items.ShouldHaveSingleItem();
        child.Name.ShouldBe("edited item");
        child.ConcurrencyVersion.ShouldNotBe(SubmittedVersion);
        var previousChildVersion = child.ConcurrencyVersion;
        child.Name = "edited again";

        await using var nextWriter = database.Open();
        var next = new EntityFrameworkActiveEntityProvider<VersionedRoot, int, MergeContext>(nextWriter, b => b.GenericMergeStrategy());
        var saved = await next.UpdateAsync(incoming);
        saved.IsSuccess.ShouldBeTrue(saved.ToString());

        await using var reader = database.Open();
        var persisted = await reader.Set<VersionedItem>().SingleAsync();
        persisted.Name.ShouldBe("edited again");
        persisted.ConcurrencyVersion.ShouldNotBe(previousChildVersion);
        persisted.ConcurrencyVersion.ShouldBe(saved.Value.Items.Single().ConcurrencyVersion);
    }

    /// <summary>Checks that a stale independently versioned child aborts the aggregate write.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MergeAsync_StaleChildVersion_RejectsTheAggregateWrite</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MergeAsync_StaleChildVersion_RejectsTheAggregateWrite(bool throughActiveEntityProvider)
    {
        await using var database = await this.CreateDatabaseAsync(CreateVersionedGraph());
        await using (var competingWriter = database.Open())
        {
            var item = await competingWriter.Set<VersionedItem>().SingleAsync();
            item.Name = "competing item";
            item.ConcurrencyVersion = CompetingVersion;
            await competingWriter.SaveChangesAsync();
        }

        await using var writer = database.Open();
        var incoming = CreateVersionedGraph();
        incoming.Name = "client order";
        incoming.Items.Single().Name = "stale item";
        if (throughActiveEntityProvider)
        {
            var sut = new EntityFrameworkActiveEntityProvider<VersionedRoot, int, MergeContext>(writer, b => b.GenericMergeStrategy());
            (await sut.UpdateAsync(incoming)).HasError<ConcurrencyError>().ShouldBeTrue();
            incoming.ConcurrencyVersion.ShouldBe(SubmittedVersion);
        }
        else
        {
            var sut = await GenericEntityMergeStrategy.MergeAsync(writer, incoming);
            sut.ShouldBeSuccess();
            writer.Entry(sut.Value.Items.Single()).Property(i => i.ConcurrencyVersion).OriginalValue.ShouldBe(SubmittedVersion);
            await Should.ThrowAsync<DbUpdateConcurrencyException>(() => writer.SaveChangesAsync());
        }

        await using var reader = database.Open();
        var saved = await reader.Set<VersionedRoot>().Include(r => r.Items).SingleAsync();
        saved.Name.ShouldBe("original order");
        saved.ConcurrencyVersion.ShouldBe(SubmittedVersion);
        var child = saved.Items.ShouldHaveSingleItem();
        child.Name.ShouldBe("competing item");
        child.ConcurrencyVersion.ShouldBe(CompetingVersion);
    }

    /// <summary>Checks that a concurrent save after the tracking query still wins.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MergeAsync_CompetingWriteAfterLoad_RejectsTheSave</code></example>
    [Fact]
    public async Task MergeAsync_CompetingWriteAfterLoad_RejectsTheSave()
    {
        await using var database = await this.CreateDatabaseAsync(CreateVersionedGraph());
        await using var writer = database.Open();
        var incoming = CreateVersionedGraph();
        incoming.Name = "late update";

        (await GenericEntityMergeStrategy.MergeAsync(writer, incoming)).ShouldBeSuccess();
        await AdvanceRootVersionAsync(database);
        await Should.ThrowAsync<DbUpdateConcurrencyException>(() => writer.SaveChangesAsync());

        await using var reader = database.Open();
        var saved = await reader.Set<VersionedRoot>().SingleAsync();
        saved.Name.ShouldBe("competing order");
        saved.ConcurrencyVersion.ShouldBe(CompetingVersion);
    }

    /// <summary>Checks addition, modification, and removal of an optional owned reference.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MergeAsync_OwnedReference_PersistsRequestedValue</code></example>
    [Theory]
    [InlineData(null, "added")]
    [InlineData("original", "changed")]
    [InlineData("original", null)]
    public async Task MergeAsync_OwnedReference_PersistsRequestedValue(string before, string after)
    {
        await using var database = await this.CreateDatabaseAsync(new Root { Id = 1, Profile = ProfileFor(before) });
        await using var writer = database.Open();
        var sut = await GenericEntityMergeStrategy.MergeAsync(writer, new Root { Id = 1, Profile = ProfileFor(after) });
        sut.ShouldBeSuccess();
        (sut.Value.Profile?.Text).ShouldBe(after);
        await writer.SaveChangesAsync();

        await using var reader = database.Open();
        ((await reader.Set<Root>().SingleAsync()).Profile?.Text).ShouldBe(after);
    }

    /// <summary>Checks that configured exclusions preserve owned values, references, and collections.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MergeAsync_IgnoredNavigations_PreserveStoredValues</code></example>
    [Fact]
    public async Task MergeAsync_IgnoredNavigations_PreserveStoredValues()
    {
        var original = CreateGraph();
        original.Catalog = new CatalogItem { Id = 3, Name = "catalog" };
        await using var database = await this.CreateDatabaseAsync(original);
        await using var writer = database.Open(QueryTrackingBehavior.NoTracking);
        var sut = new Root { Id = 1, Name = "changed", Profile = new Profile("incoming"), CatalogId = null, Items = [] };
        var merged = await GenericEntityMergeStrategy.MergeAsync(writer, sut, new GenericEntityMergeStrategy.Options
        {
            IgnoredNavigations = [nameof(Root.Profile), nameof(Root.Catalog), nameof(Root.Items)]
        });
        merged.ShouldBeSuccess();
        await writer.SaveChangesAsync();

        await using var reader = database.Open();
        var saved = await reader.Set<Root>().Include(root => root.Items).SingleAsync();
        saved.Name.ShouldBe("changed");
        saved.Profile.Text.ShouldBe("profile");
        saved.CatalogId.ShouldBe(3);
        saved.Items.ShouldHaveSingleItem().Id.ShouldBe(2);
    }

    /// <summary>Checks that each additional depth permits one more level of changes.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MergeAsync_MaxDepth_LimitsChanges</code></example>
    [Theory]
    [InlineData(0, "item", 1)]
    [InlineData(1, "changed", 1)]
    [InlineData(2, "changed", 9)]
    public async Task MergeAsync_MaxDepth_LimitsChanges(int depth, string itemName, int quantity)
    {
        await using var database = await this.CreateDatabaseAsync(CreateGraph());
        await using var writer = database.Open();
        var sut = CreateGraph();
        sut.Name = "changed";
        sut.Items.Single().Name = "changed";
        sut.Items.Single().Lines.Single().Quantity = 9;
        (await GenericEntityMergeStrategy.MergeAsync(writer, sut, new GenericEntityMergeStrategy.Options { MaxDepth = depth })).ShouldBeSuccess();
        await writer.SaveChangesAsync();

        await using var reader = database.Open();
        var saved = await reader.Set<Root>().Include(root => root.Items).SingleAsync();
        saved.Name.ShouldBe("changed");
        var item = saved.Items.ShouldHaveSingleItem();
        item.Name.ShouldBe(itemName);
        item.Lines.ShouldHaveSingleItem().Quantity.ShouldBe(quantity);
    }

    /// <summary>Applies depth and navigation options to a detached update through the registered provider.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~UseEntityFrameworkProvider_WithGenericMergeStrategy_AppliesMergeOptions</code></example>
    [Theory]
    [InlineData(0, "item")]
    [InlineData(1, "changed")]
    public async Task UseEntityFrameworkProvider_WithGenericMergeStrategy_AppliesMergeOptions(int depth, string itemName)
    {
        await using var database = await this.CreateDatabaseAsync(CreateGraph());
        var services = new ServiceCollection().AddLogging();
        services.AddScoped(_ => database.Open(QueryTrackingBehavior.NoTracking));
        var entity = services.AddActiveEntity<Root, int>();
        entity.Configurator.UseEntityFrameworkProvider<MergeContext>(p => p.WithGenericMergeStrategy(o =>
        {
            o.MaxDepth = depth;
            o.IgnoredNavigations.Add(nameof(Root.Profile));
        }));
        entity.Build();
        await using var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = root.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<IActiveEntityEntityProvider<Root, int>>();
        var incoming = CreateGraph();
        incoming.Name = "changed";
        incoming.Profile = new Profile("incoming");
        incoming.Items.Single().Name = "changed";

        var result = await sut.UpdateAsync(incoming);

        result.IsSuccess.ShouldBeTrue(result.ToString());
        await using var reader = database.Open();
        var saved = await reader.Set<Root>().Include(r => r.Items).SingleAsync();
        saved.Name.ShouldBe("changed");
        saved.Profile.Text.ShouldBe("profile");
        saved.Items.ShouldHaveSingleItem().Name.ShouldBe(itemName);
    }

    /// <summary>Checks an assigned composite-key collection through simultaneous add, update, and removal.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MergeAsync_CompositeKeyCollection_ReconcilesStoredRows</code></example>
    [Fact]
    public async Task MergeAsync_CompositeKeyCollection_ReconcilesStoredRows()
    {
        var original = CreateGraph();
        original.Items.Single().Lines.Add(new Line { ItemId = 2, Number = 2, Quantity = 5 });
        await using var database = await this.CreateDatabaseAsync(original);
        await using var writer = database.Open();
        var sut = CreateGraph();
        sut.Items.Single().Lines =
        [
            new Line { ItemId = 2, Number = 1, Quantity = 9 },
            new Line { ItemId = 2, Number = 3, Quantity = 7 }
        ];
        (await GenericEntityMergeStrategy.MergeAsync(writer, sut)).ShouldBeSuccess();
        await writer.SaveChangesAsync();

        await using var reader = database.Open();
        var lines = await reader.Set<Line>().OrderBy(line => line.Number).ToListAsync();
        lines.Select(line => (line.ItemId, line.Number, line.Quantity)).ShouldBe([(2, 1, 9), (2, 3, 7)]);
    }

    /// <summary>Checks that a back-reference cannot overwrite a root already being merged.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MergeAsync_BackReference_PreservesRootChanges</code></example>
    [Fact]
    public async Task MergeAsync_BackReference_PreservesRootChanges()
    {
        await using var database = await this.CreateDatabaseAsync(CreateGraph());
        await using var writer = database.Open();
        var sut = CreateGraph();
        sut.Name = "requested";
        sut.Items.Single().Root = new Root { Id = sut.Id, Name = "stale back-reference", Items = sut.Items };
        (await GenericEntityMergeStrategy.MergeAsync(writer, sut)).ShouldBeSuccess();
        await writer.SaveChangesAsync();

        await using var reader = database.Open();
        (await reader.Set<Root>().SingleAsync()).Name.ShouldBe("requested");
    }

    /// <summary>Checks that a null collection leaves its saved rows in place.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MergeAsync_OmittedCollection_PreservesChildren</code></example>
    [Fact]
    public async Task MergeAsync_OmittedCollection_PreservesChildren()
    {
        await using var database = await this.CreateDatabaseAsync(CreateGraph());
        await using var writer = database.Open();
        var sut = new Root { Id = 1, Items = null };
        (await GenericEntityMergeStrategy.MergeAsync(writer, sut)).ShouldBeSuccess();
        await writer.SaveChangesAsync();

        await using var reader = database.Open();
        (await reader.Set<Item>().CountAsync()).ShouldBe(1);
        (await reader.Set<Line>().CountAsync()).ShouldBe(1);
    }

    /// <summary>Checks updates, reassignment, and removal for optional references to existing rows.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MergeAsync_OptionalReference_ReconcilesRelationship</code></example>
    [Theory]
    [InlineData(3, true, "changed")]
    [InlineData(4, true, "replacement")]
    [InlineData(4, false, "replacement")]
    [InlineData(null, false, null)]
    public async Task MergeAsync_OptionalReference_ReconcilesRelationship(int? catalogId, bool includeReference, string catalogName)
    {
        var root = new Root { Id = 1, Catalog = new CatalogItem { Id = 3, Name = "original" } };
        await using var database = await this.CreateDatabaseAsync(root, new CatalogItem { Id = 4, Name = "replacement" });
        await using var writer = database.Open();
        _ = await writer.Set<CatalogItem>().SingleAsync(item => item.Id == 4);
        var sut = new Root
        {
            Id = 1,
            CatalogId = catalogId,
            Catalog = includeReference ? new CatalogItem { Id = catalogId.Value, Name = "changed" } : null
        };
        (await GenericEntityMergeStrategy.MergeAsync(writer, sut)).ShouldBeSuccess();
        await writer.SaveChangesAsync();

        await using var reader = database.Open();
        var saved = await reader.Set<Root>().Include(entry => entry.Catalog).SingleAsync();
        saved.CatalogId.ShouldBe(catalogId);
        (saved.Catalog?.Name).ShouldBe(catalogName);
        (await reader.Set<CatalogItem>().CountAsync()).ShouldBe(2);
    }

    /// <summary>Checks that fixup of one child leaves a partially loaded inverse collection alone.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MergeAsync_PartiallyLoadedInverse_PreservesSiblings</code></example>
    [Fact]
    public async Task MergeAsync_PartiallyLoadedInverse_PreservesSiblings()
    {
        var root = CreateGraph();
        root.Items.Add(new Item { Id = 3, RootId = 1, Name = "sibling" });
        await using var database = await this.CreateDatabaseAsync(root);
        await using var writer = database.Open();
        var sut = new Item { Id = 2, RootId = 1, Name = "changed", Root = new Root { Id = 1, Name = "root" }, Lines = null };
        (await GenericEntityMergeStrategy.MergeAsync(writer, sut)).ShouldBeSuccess();
        await writer.SaveChangesAsync();

        await using var reader = database.Open();
        (await reader.Set<Item>().OrderBy(item => item.Id).Select(item => item.Name).ToListAsync()).ShouldBe(["changed", "sibling"]);
    }

    /// <summary>Checks that unknown assigned keys produce a typed failure without tracking the input.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MergeAsync_MissingRoot_ReturnsNotFound</code></example>
    [Theory]
    [InlineData(0)]
    [InlineData(42)]
    public async Task MergeAsync_MissingRoot_ReturnsNotFound(int id)
    {
        await using var database = await this.CreateDatabaseAsync(CreateGraph());
        await using var writer = database.Open();
        var sut = new Root { Id = id };
        var result = await GenericEntityMergeStrategy.MergeAsync(writer, sut);

        result.IsFailure.ShouldBeTrue();
        result.HasError<NotFoundError>().ShouldBeTrue();
        result.Value.ShouldBeNull();
        writer.ChangeTracker.Entries().ShouldBeEmpty();
    }

    /// <summary>Checks that an unset generated root key stages the new aggregate and its children for one save.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MergeAsync_UnsetGeneratedKey_StagesNewAggregate</code></example>
    [Fact]
    public async Task MergeAsync_UnsetGeneratedKey_StagesNewAggregate()
    {
        await using var database = await this.CreateDatabaseAsync(CreateGraph());
        await using var writer = database.Open();
        var incoming = new GeneratedRoot { Items = [new GeneratedItem()] };

        var result = await GenericEntityMergeStrategy.MergeAsync(writer, incoming);

        result.ShouldBeSuccess();
        result.Value.ShouldBeSameAs(incoming);
        writer.Entry(incoming).State.ShouldBe(EntityState.Added);
        writer.Entry(incoming.Items.Single()).State.ShouldBe(EntityState.Added);
        incoming.ConcurrencyVersion.ShouldNotBe(Guid.Empty);
        (await writer.Set<GeneratedRoot>().AnyAsync()).ShouldBeFalse();
        await writer.SaveChangesAsync();

        await using var reader = database.Open();
        var saved = await reader.Set<GeneratedRoot>().Include(r => r.Items).SingleAsync();
        saved.Id.ShouldBeGreaterThan(0);
        saved.Id.ShouldBe(incoming.Id);
        saved.ConcurrencyVersion.ShouldBe(incoming.ConcurrencyVersion);
        saved.Items.ShouldHaveSingleItem().GeneratedRootId.ShouldBe(saved.Id);
    }

    /// <summary>Checks that a null generated key is accepted and a repeated merge reuses the pending insert.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MergeAsync_NullGeneratedKey_ReusesPendingInsert</code></example>
    [Fact]
    public async Task MergeAsync_NullGeneratedKey_ReusesPendingInsert()
    {
        await using var database = await this.CreateDatabaseAsync(CreateGraph());
        await using var writer = database.Open();
        var incoming = new GeneratedStringRoot();
        incoming.Id.ShouldBeNull();

        var result = await GenericEntityMergeStrategy.MergeAsync(writer, incoming);
        result.ShouldBeSuccess();
        var repeated = await GenericEntityMergeStrategy.MergeAsync(writer, incoming);

        repeated.ShouldBeSuccess();
        repeated.Value.ShouldBeSameAs(result.Value);
        incoming.Id.ShouldNotBeNullOrEmpty();
        await writer.SaveChangesAsync();

        await using var reader = database.Open();
        (await reader.Set<GeneratedStringRoot>().SingleAsync()).Id.ShouldBe(incoming.Id);
    }

    /// <summary>Checks that invalid arguments and an unmapped root return distinct error types.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MergeAsync_InvalidArgumentsAndMapping_ReturnTypedErrors</code></example>
    [Fact]
    public async Task MergeAsync_InvalidArgumentsAndMapping_ReturnTypedErrors()
    {
        await using var database = await this.CreateDatabaseAsync(CreateGraph());
        await using var writer = database.Open();

        (await GenericEntityMergeStrategy.MergeAsync<Root>(writer, null)).HasError<InvalidInputError>().ShouldBeTrue();
        (await GenericEntityMergeStrategy.MergeAsync(writer, new UnmappedRoot { Id = "unmapped" })).HasError<InvalidOperationError>().ShouldBeTrue();
        writer.ChangeTracker.Entries().ShouldBeEmpty();
    }

    /// <summary>Checks that an already-cancelled merge propagates cancellation without tracking entities.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MergeAsync_Cancelled_PropagatesCancellation</code></example>
    [Fact]
    public async Task MergeAsync_Cancelled_PropagatesCancellation()
    {
        await using var database = await this.CreateDatabaseAsync(CreateGraph());
        await using var writer = database.Open();
        var sut = CreateGraph();

        await Should.ThrowAsync<OperationCanceledException>(() => GenericEntityMergeStrategy.MergeAsync(writer, sut, new CancellationToken(true)));
        writer.ChangeTracker.Entries().ShouldBeEmpty();
    }

    /// <summary>Checks that update and upsert propagate a custom failure and discard the strategy's changes.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~CustomMergeStrategy_Failure_PreservesDetailsAndDiscardsChanges</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CustomMergeStrategy_Failure_PreservesDetailsAndDiscardsChanges(bool upsert)
    {
        await using var database = await this.CreateDatabaseAsync(CreateGraph());
        await using var writer = database.Open();
        var incoming = new Root { Id = 1, Name = "rejected change" };
        var error = new ConflictError("The strategy rejected the change.");
        var sut = new EntityFrameworkActiveEntityProvider<Root, int, MergeContext>(writer, b => b.MergeStrategy(async (db, root, ct) =>
        {
            var tracked = await db.Set<Root>().SingleAsync(ct);
            tracked.Name = root.Name;
            return Result<Root>.Failure(error).WithMessage("Update the submitted aggregate.");
        }));

        var result = upsert ? (await sut.UpsertAsync(incoming)).Map(v => v.entity) : await sut.UpdateAsync(incoming);

        result.IsFailure.ShouldBeTrue();
        result.Errors.ShouldHaveSingleItem().ShouldBeSameAs(error);
        result.Messages.ShouldBe(["Update the submitted aggregate."]);
        writer.ChangeTracker.Entries().ShouldBeEmpty();
        await using var reader = database.Open();
        (await reader.Set<Root>().SingleAsync()).Name.ShouldBe("root");
    }

    /// <summary>Checks that update saves the graph returned by a successful custom strategy and passes its message through.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~CustomMergeStrategy_Success_SavesGraphAndPreservesMessage</code></example>
    [Fact]
    public async Task CustomMergeStrategy_Success_SavesGraphAndPreservesMessage()
    {
        await using var database = await this.CreateDatabaseAsync(CreateGraph());
        await using var writer = database.Open();
        var incoming = CreateGraph();
        incoming.Name = "merged";
        var sut = new EntityFrameworkActiveEntityProvider<Root, int, MergeContext>(writer, b => b.MergeStrategy(async (db, root, ct) =>
            (await GenericEntityMergeStrategy.MergeAsync(db, root, ct)).WithMessage("Merged order.")));

        var result = await sut.UpdateAsync(incoming);

        result.ShouldBeSuccess();
        result.Value.Name.ShouldBe("merged");
        result.Messages.ShouldBe(["Merged order."]);
        await using var reader = database.Open();
        (await reader.Set<Root>().SingleAsync()).Name.ShouldBe("merged");
    }

    private sealed class UnmappedRoot : Entity<string>;

    private static Profile ProfileFor(string text) => text is null ? null : new Profile(text);

    private static Root CreateGraph() => new()
    {
        Id = 1,
        Name = "root",
        Profile = new Profile("profile"),
        Items = [new Item { Id = 2, RootId = 1, Name = "item", Lines = [new Line { ItemId = 2, Number = 1, Quantity = 1 }] }]
    };

    private static VersionedRoot CreateVersionedGraph() => new()
    {
        Id = 1,
        Name = "original order",
        ConcurrencyVersion = SubmittedVersion,
        Items = [new VersionedItem { Id = 2, VersionedRootId = 1, Name = "original item", ConcurrencyVersion = SubmittedVersion }]
    };

    private static async Task AdvanceRootVersionAsync(MergeDatabase database, string name = "competing order")
    {
        await using var writer = database.Open();
        var root = await writer.Set<VersionedRoot>().SingleAsync();
        root.Name = name;
        root.ConcurrencyVersion = CompetingVersion;
        await writer.SaveChangesAsync();
    }

    private async Task<MergeDatabase> CreateDatabaseAsync(IEntity root, params CatalogItem[] catalog)
    {
        var name = $"ActiveEntityMerge_{Guid.NewGuid():N}";
        var options = new DbContextOptionsBuilder<MergeContext>();
        SqliteConnection connection = null;
        switch (provider)
        {
            case "SqlServer":
                options.UseSqlServer(fixture.CreateSqlConnectionString(name));
                break;
            case "PostgreSql":
                options.UseNpgsql(fixture.CreatePostgresConnectionString(name));
                break;
            case "Sqlite":
                connection = new SqliteConnection("Data Source=:memory:");
                options.UseSqlite(connection);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(provider), provider, "Unknown EF Core test provider.");
        }

        var database = new MergeDatabase(options.Options, connection);
        try
        {
            if (connection is not null)
            {
                await connection.OpenAsync();
            }

            await using var context = database.Open();
            await context.Database.EnsureCreatedAsync();
            context.Add(root);
            context.AddRange(catalog);
            await context.SaveChangesAsync();
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    private sealed class MergeDatabase(DbContextOptions<MergeContext> options, SqliteConnection connection) : IAsyncDisposable
    {
        public MergeContext Open(QueryTrackingBehavior tracking = QueryTrackingBehavior.TrackAll)
        {
            var context = new MergeContext(options);
            context.ChangeTracker.QueryTrackingBehavior = tracking;
            return context;
        }

        public async ValueTask DisposeAsync()
        {
            if (connection is not null)
            {
                await connection.DisposeAsync();
                return;
            }

            await using var context = this.Open();
            await context.Database.EnsureDeletedAsync();
        }
    }

    /// <summary>Maps a small graph with an owned reference and composite-key descendants.</summary>
    /// <example><code>var context = new MergeContext(options);</code></example>
    public sealed class MergeContext(DbContextOptions<MergeContext> options) : DbContext(options)
    {
        /// <inheritdoc />
        protected override void OnModelCreating(ModelBuilder builder)
        {
            builder.Entity<Root>().Property(root => root.Id).ValueGeneratedNever();
            builder.Entity<Item>().Property(item => item.Id).ValueGeneratedNever();
            builder.Entity<CatalogItem>().Property(item => item.Id).ValueGeneratedNever();
            builder.Entity<Root>().OwnsOne(root => root.Profile, profile => profile.Property(value => value.Text).IsRequired());
            builder.Entity<Root>().HasOne(root => root.Catalog).WithMany().HasForeignKey(root => root.CatalogId);
            builder.Entity<Root>().HasMany(root => root.Items).WithOne(item => item.Root).HasForeignKey(item => item.RootId);
            builder.Entity<Item>().HasMany(item => item.Lines).WithOne().HasForeignKey(line => line.ItemId);
            builder.Entity<Item>().Navigation(item => item.Lines).AutoInclude();
            builder.Entity<Line>().HasKey(line => new { line.ItemId, line.Number });
            builder.Entity<VersionedRoot>().Property(r => r.Id).ValueGeneratedNever();
            builder.Entity<VersionedItem>().Property(i => i.Id).ValueGeneratedNever();
            builder.Entity<VersionedRoot>().Property(r => r.ConcurrencyVersion).IsConcurrencyToken();
            builder.Entity<VersionedRoot>().HasMany(r => r.Items).WithOne().HasForeignKey(i => i.VersionedRootId);
            builder.Entity<VersionedItem>().Property(i => i.ConcurrencyVersion).IsConcurrencyToken();
            builder.Entity<GeneratedRoot>().Property(r => r.Id).ValueGeneratedOnAdd();
            builder.Entity<GeneratedRoot>().Property(r => r.ConcurrencyVersion).IsConcurrencyToken();
            builder.Entity<GeneratedRoot>().HasMany(r => r.Items).WithOne().HasForeignKey(i => i.GeneratedRootId);
            builder.Entity<GeneratedStringRoot>().Property(r => r.Id).ValueGeneratedOnAdd().HasValueGenerator<StringValueGenerator>();
            builder.Entity<GeneratedStringRoot>().HasMany(r => r.Items).WithOne().HasForeignKey(i => i.RootId);
            builder.Entity<GeneratedStringItem>().Property(i => i.Id).ValueGeneratedOnAdd().HasValueGenerator<StringValueGenerator>();
        }
    }

    private sealed class GeneratedRoot : Entity<int>, IConcurrency
    {
        public Guid ConcurrencyVersion { get; set; }

        public ICollection<GeneratedItem> Items { get; set; } = [];
    }

    private sealed class GeneratedItem : Entity<int>
    {
        public int GeneratedRootId { get; set; }
    }

    private sealed class GeneratedStringRoot : Entity<string>
    {
        public ICollection<GeneratedStringItem> Items { get; set; } = [];
    }

    private sealed class GeneratedStringItem : Entity<string>
    {
        public string RootId { get; set; }

        public string Name { get; set; }
    }

    private sealed class VersionedRoot : Entity<int>, IConcurrency
    {
        public string Name { get; set; }

        public Guid ConcurrencyVersion { get; set; }

        public ICollection<VersionedItem> Items { get; set; } = [];
    }

    private sealed class VersionedItem : Entity<int>, IConcurrency
    {
        public int VersionedRootId { get; set; }

        public string Name { get; set; }

        public Guid ConcurrencyVersion { get; set; }
    }

    /// <summary>Represents the aggregate root used by merge tests.</summary>
    /// <example><code>var root = new Root { Id = 1 };</code></example>
    public sealed class Root : Entity<int>
    {
        /// <summary>Gets or sets the root's scalar name.</summary>
        /// <example><code>root.Name = "root";</code></example>
        public string Name { get; set; }

        /// <summary>Gets or sets the optional owned profile.</summary>
        /// <example><code>root.Profile = new Profile("profile");</code></example>
        public Profile Profile { get; set; }

        /// <summary>Gets or sets the optional reference's foreign key.</summary>
        /// <example><code>root.CatalogId = 3;</code></example>
        public int? CatalogId { get; set; }

        /// <summary>Gets or sets the referenced catalog item.</summary>
        /// <example><code>root.Catalog = new CatalogItem { Id = 3 };</code></example>
        public CatalogItem Catalog { get; set; }

        /// <summary>Gets or sets the aggregate's children.</summary>
        /// <example><code>root.Items.Add(new Item { Id = 2 });</code></example>
        public ICollection<Item> Items { get; set; } = [];
    }

    /// <summary>Represents an optional owned value.</summary>
    /// <example><code>var profile = new Profile("original");</code></example>
    public sealed class Profile(string text)
    {
        /// <summary>The stored profile value.</summary>
        /// <example><code>var text = profile.Text;</code></example>
        public string Text { get; private set; } = text;
    }

    /// <summary>Represents a shared reference outside the aggregate.</summary>
    /// <example><code>var catalog = new CatalogItem { Id = 3 };</code></example>
    public sealed class CatalogItem : Entity<int>
    {
        /// <summary>Gets or sets the name of the referenced item.</summary>
        /// <example><code>catalog.Name = "catalog";</code></example>
        public string Name { get; set; }
    }

    /// <summary>Represents a child with a collection of composite-key lines.</summary>
    /// <example><code>var item = new Item { Id = 2, RootId = 1 };</code></example>
    public sealed class Item : Entity<int>
    {
        /// <summary>Gets or sets the child name.</summary>
        /// <example><code>item.Name = "item";</code></example>
        public string Name { get; set; }

        /// <summary>Gets or sets the parent key.</summary>
        /// <example><code>item.RootId = 1;</code></example>
        public int RootId { get; set; }

        /// <summary>Gets or sets the parent reference.</summary>
        /// <example><code>item.Root = root;</code></example>
        public Root Root { get; set; }

        /// <summary>Gets or sets the child's lines.</summary>
        /// <example><code>item.Lines.Add(new Line { ItemId = 2, Number = 1 });</code></example>
        public ICollection<Line> Lines { get; set; } = [];
    }

    /// <summary>Represents an item line identified by its parent key and line number.</summary>
    /// <example><code>var line = new Line { ItemId = 2, Number = 1 };</code></example>
    public sealed class Line
    {
        /// <summary>Gets or sets the parent key.</summary>
        /// <example><code>line.ItemId = 2;</code></example>
        public int ItemId { get; set; }

        /// <summary>Gets or sets the number of the line within its parent.</summary>
        /// <example><code>line.Number = 1;</code></example>
        public int Number { get; set; }

        /// <summary>Gets or sets the stored quantity.</summary>
        /// <example><code>line.Quantity = 9;</code></example>
        public int Quantity { get; set; }
    }
}

/// <summary>Runs the direct merge contract on SQL Server.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~SqlServerGenericEntityMergeStrategyTests</code></example>
[Collection(nameof(ActiveEntityTestEnvironmentCollection))]
public sealed class SqlServerGenericEntityMergeStrategyTests(TestEnvironmentFixture fixture)
    : GenericEntityMergeStrategyTests(fixture, "SqlServer");

/// <summary>Runs the direct merge contract on PostgreSQL.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~PostgreSqlGenericEntityMergeStrategyTests</code></example>
[Collection(nameof(ActiveEntityTestEnvironmentCollection))]
public sealed class PostgreSqlGenericEntityMergeStrategyTests(TestEnvironmentFixture fixture)
    : GenericEntityMergeStrategyTests(fixture, "PostgreSql");

/// <summary>Runs the direct merge contract on SQLite.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~SqliteGenericEntityMergeStrategyTests</code></example>
public sealed class SqliteGenericEntityMergeStrategyTests()
    : GenericEntityMergeStrategyTests(null, "Sqlite");
