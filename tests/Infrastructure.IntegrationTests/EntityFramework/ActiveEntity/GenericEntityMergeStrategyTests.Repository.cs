// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.ActiveEntity;

using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Repositories;
using BridgingIT.DevKit.Infrastructure.EntityFramework.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

public abstract partial class GenericEntityMergeStrategyTests
{
    /// <summary>Checks that the decorated repository persists child additions, edits and removals.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~RepositoryUpdate_DetachedGraph_ReconcilesChildren</code></example>
    [Fact]
    public async Task RepositoryUpdate_DetachedGraph_ReconcilesChildren()
    {
        var original = CreateVersionedGraph();
        original.Items.Add(new VersionedItem { Id = 3, VersionedRootId = 1, Name = "removed" });
        await using var database = await this.CreateDatabaseAsync(original);
        var services = CreateRepositoryServices(database);
        services.AddEntityFrameworkRepository<VersionedRoot, MergeContext>()
            .WithGenericMergeStrategy(o => o.MaxDepth = 1)
            .WithBehavior<RepositoryLoggingBehavior<VersionedRoot>>();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = provider.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<IGenericRepository<VersionedRoot>>();
        var incoming = CreateVersionedGraph();
        incoming.Items.Single().Name = "updated";
        incoming.Items.Add(new VersionedItem { Id = 4, VersionedRootId = 1, Name = "added" });

        var result = await sut.UpdateResultAsync(incoming);

        sut.ShouldBeOfType<RepositoryLoggingBehavior<VersionedRoot>>();
        result.ShouldBeSuccess();
        result.Value.ConcurrencyVersion.ShouldNotBe(SubmittedVersion);
        result.Value.Items.Single(i => i.Id == 2).ConcurrencyVersion.ShouldNotBe(SubmittedVersion);
        await using var reader = database.Open();
        var saved = await reader.Set<VersionedRoot>().Include(r => r.Items).SingleAsync();
        saved.ConcurrencyVersion.ShouldBe(result.Value.ConcurrencyVersion);
        saved.Items.OrderBy(i => i.Id).Select(i => (i.Id, i.Name)).ShouldBe([(2, "updated"), (4, "added")]);
    }

    /// <summary>Checks that update cannot insert a new row for a missing or unset identity.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~RepositoryUpdate_MissingKey_RejectsTheWrite</code></example>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 42)]
    [InlineData(true, 0)]
    [InlineData(true, 42)]
    public async Task RepositoryUpdate_MissingKey_RejectsTheWrite(bool enableMerge, int id)
    {
        await using var database = await this.CreateDatabaseAsync(CreateGraph());
        await using var writer = database.Open();
        var sut = new EntityFrameworkGenericRepository<GeneratedRoot>(b =>
            enableMerge ? b.DbContext(writer).GenericMergeStrategy() : b.DbContext(writer));

        var result = await sut.UpdateResultAsync(new GeneratedRoot { Id = id });

        result.IsFailure.ShouldBeTrue();
        result.HasError<NotFoundError>().ShouldBeTrue();
        writer.ChangeTracker.Entries().ShouldBeEmpty();
        (await writer.Set<GeneratedRoot>().AnyAsync()).ShouldBeFalse();
    }

    /// <summary>Checks that merge-enabled upsert inserts a generated key and rejects a missing assigned key.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~RepositoryUpsert_GeneratedKey_InsertsOnlyForUnsetKey</code></example>
    [Fact]
    public async Task RepositoryUpsert_GeneratedKey_InsertsOnlyForUnsetKey()
    {
        await using var database = await this.CreateDatabaseAsync(CreateGraph());
        await using var writer = database.Open();
        var sut = new EntityFrameworkGenericRepository<GeneratedRoot>(b => b.DbContext(writer).GenericMergeStrategy());
        var incoming = new GeneratedRoot { Items = [new GeneratedItem()] };

        var inserted = await sut.UpsertResultAsync(incoming);
        var missing = await sut.UpsertResultAsync(new GeneratedRoot { Id = 42 });

        inserted.ShouldBeSuccess();
        inserted.Value.action.ShouldBe(RepositoryActionResult.Inserted);
        inserted.Value.entity.Id.ShouldBeGreaterThan(0);
        inserted.Value.entity.ConcurrencyVersion.ShouldNotBe(Guid.Empty);
        missing.IsFailure.ShouldBeTrue();
        missing.HasError<NotFoundError>().ShouldBeTrue();
        await using var reader = database.Open();
        var saved = await reader.Set<GeneratedRoot>().Include(r => r.Items).SingleAsync();
        saved.Items.ShouldHaveSingleItem().GeneratedRootId.ShouldBe(saved.Id);
    }

    /// <summary>Checks that explicit inserts accept application-assigned keys with generic merge enabled.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~RepositoryInsert_AssignedKey_PersistsNewRoot</code></example>
    [Fact]
    public async Task RepositoryInsert_AssignedKey_PersistsNewRoot()
    {
        await using var database = await this.CreateDatabaseAsync(CreateGraph());
        await using var writer = database.Open();
        var sut = new EntityFrameworkGenericRepository<VersionedRoot>(b => b.DbContext(writer).GenericMergeStrategy());

        var result = await sut.InsertResultAsync(new VersionedRoot { Id = 42, Name = "new" });

        result.ShouldBeSuccess();
        result.Value.ConcurrencyVersion.ShouldNotBe(Guid.Empty);
        await using var reader = database.Open();
        (await reader.Set<VersionedRoot>().SingleAsync()).Id.ShouldBe(42);
    }

    /// <summary>Checks that a stale root or child version rejects the entire repository write.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~RepositoryUpdate_StaleToken_RejectsTheAggregate</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepositoryUpdate_StaleToken_RejectsTheAggregate(bool staleChild)
    {
        await using var database = await this.CreateDatabaseAsync(CreateVersionedGraph());
        await using (var competingWriter = database.Open())
        {
            var stored = await competingWriter.Set<VersionedRoot>().Include(r => r.Items).SingleAsync();
            IConcurrency changed = staleChild ? stored.Items.Single() : stored;
            changed.ConcurrencyVersion = CompetingVersion;
            await competingWriter.SaveChangesAsync();
        }

        await using var writer = database.Open();
        var sut = new EntityFrameworkGenericRepository<VersionedRoot>(b => b.DbContext(writer).GenericMergeStrategy());
        var incoming = CreateVersionedGraph();
        incoming.Name = "rejected";
        incoming.Items.Single().Name = "rejected";

        var result = await sut.UpdateResultAsync(incoming);

        result.IsFailure.ShouldBeTrue();
        result.HasError<ConcurrencyError>().ShouldBeTrue();
        await using var reader = database.Open();
        var saved = await reader.Set<VersionedRoot>().Include(r => r.Items).SingleAsync();
        saved.Name.ShouldBe("original order");
        saved.Items.ShouldHaveSingleItem().Name.ShouldBe("original item");
    }

    /// <summary>Checks that repeated tracked writes retain the database version until the caller saves.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~RepositoryUpdate_AutosaveDisabled_StagesTrackedEdits</code></example>
    [Fact]
    public async Task RepositoryUpdate_AutosaveDisabled_StagesTrackedEdits()
    {
        await using var database = await this.CreateDatabaseAsync(CreateVersionedGraph());
        await using var writer = database.Open();
        var versions = new Queue<Guid>([Guid.NewGuid(), Guid.NewGuid()]);
        var sut = new EntityFrameworkGenericRepository<VersionedRoot>(b =>
            b.DbContext(writer).GenericMergeStrategy().Autosave(false).VersionGenerator(versions.Dequeue));
        var order = await writer.Set<VersionedRoot>().SingleAsync();

        order.Name = "first edit";
        (await sut.UpdateResultAsync(order)).ShouldBeSuccess();
        order.Name = "second edit";
        (await sut.UpdateResultAsync(order)).ShouldBeSuccess();

        versions.ShouldBeEmpty();
        writer.Entry(order).Property(r => r.ConcurrencyVersion).OriginalValue.ShouldBe(SubmittedVersion);
        await using var reader = database.Open(QueryTrackingBehavior.NoTracking);
        (await reader.Set<VersionedRoot>().SingleAsync()).Name.ShouldBe("original order");
        await writer.SaveChangesAsync();
        var saved = await reader.Set<VersionedRoot>().SingleAsync();
        saved.Name.ShouldBe("second edit");
        saved.ConcurrencyVersion.ShouldBe(order.ConcurrencyVersion);
    }

    /// <summary>Checks that a repository transaction can roll back merged root and collection changes.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~RepositoryUpdate_TransactionRollback_RestoresRows</code></example>
    [Fact]
    public async Task RepositoryUpdate_TransactionRollback_RestoresRows()
    {
        await using var database = await this.CreateDatabaseAsync(CreateVersionedGraph());
        var services = CreateRepositoryServices(database);
        services.AddEntityFrameworkRepository<VersionedRoot, MergeContext>()
            .WithGenericMergeStrategy()
            .WithTransactions();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using (var scope = provider.CreateAsyncScope())
        {
            var sut = scope.ServiceProvider.GetRequiredService<IGenericRepository<VersionedRoot>>();
            var transactions = scope.ServiceProvider.GetRequiredService<IRepositoryTransaction<VersionedRoot>>();
            var transaction = await transactions.BeginAsync();
            var incoming = CreateVersionedGraph();
            incoming.Name = "rolled back";
            incoming.Items.Clear();

            (await sut.UpdateResultAsync(incoming)).ShouldBeSuccess();
            await transaction.RollbackAsync();
        }

        await using var reader = database.Open();
        var saved = await reader.Set<VersionedRoot>().Include(r => r.Items).SingleAsync();
        saved.Name.ShouldBe("original order");
        saved.ConcurrencyVersion.ShouldBe(SubmittedVersion);
        saved.Items.ShouldHaveSingleItem();
    }

    private static ServiceCollection CreateRepositoryServices(MergeDatabase database)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => database.Open());

        return services;
    }
}
