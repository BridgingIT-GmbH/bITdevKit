// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.ChangeHistory;

using BridgingIT.DevKit.Application.Entities;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Repositories;
using BridgingIT.DevKit.Infrastructure.EntityFramework;
using BridgingIT.DevKit.Infrastructure.EntityFramework.Repositories;
using BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.DomainModel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Exercises EF ActiveEntity writes and the history application service without a repository.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ActiveEntityChangeHistory</code></example>
[IntegrationTest("Infrastructure")]
public abstract class ActiveEntityChangeHistoryIntegrationTests(
    DomainModelProvider engine, DomainModelPersistenceFixture fixture = null) : IAsyncLifetime
{
    private ServiceProvider container;
    private AsyncServiceScope scope;
    private Store db;
    private ActiveEntityContext<Item, int> sut;
    private ChangeHistoryOptions options;

    /// <summary>Creates a scoped ActiveEntity provider backed by a fresh database.</summary>
    /// <example><code>await tests.InitializeAsync();</code></example>
    public async Task InitializeAsync()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var databaseOptions = engine == DomainModelProvider.Sqlite
            ? new DbContextOptionsBuilder<Store>().UseSqlite("Data Source=:memory:").Options
            : fixture.CreateOptions<Store>(engine);
        services.AddSingleton(databaseOptions);
        services.AddScoped<Store>();
        services.AddSingleton<IEntityBulkInsertProvider, SqliteEntityBulkInsertProvider>();
        services.AddSingleton<IEntityBulkInsertProvider, SqlServerEntityBulkInsertProvider>();
        services.AddSingleton<IEntityBulkInsertProvider, PostgresEntityBulkInsertProvider>();
        services.AddEntityFrameworkBulkInserter<Item, Store>()
            .WithBehavior<EntityBulkInserterChangeHistoryBehavior<Item, Store>>();
        services.AddActiveEntity(config => config.For<Item, int>()
            .UseEntityFrameworkProvider<Store>()
            .AddChangeHistoryBehavior<Store>());
        services.AddChangeHistory(history => history.Track<Item>().CaptureChanges()
            .AllowRestore(item => item.Name).UseValidatedSetter());
        this.container = services.BuildServiceProvider(validateScopes: true);
        this.scope = this.container.CreateAsyncScope();
        var provider = this.scope.ServiceProvider;
        this.options = provider.GetRequiredService<ChangeHistoryOptions>();
        this.sut = new(provider.GetRequiredService<IActiveEntityEntityProvider<Item, int>>(),
            provider.GetServices<IActiveEntityBehavior<Item>>());
        this.db = provider.GetRequiredService<Store>();
        if (engine == DomainModelProvider.Sqlite)
        {
            await this.db.Database.OpenConnectionAsync();
        }

        await this.db.Database.EnsureCreatedAsync();
        var seed = new Item { Name = "old" };
        this.db.Add(seed);
        await this.db.SaveChangesAsync();
        seed.Id.ShouldBe(1);
        this.db.ChangeTracker.Clear();
    }

    /// <summary>Disposes the test scope. The fixture owns the isolated server databases.</summary>
    /// <example><code>await tests.DisposeAsync();</code></example>
    public async Task DisposeAsync()
    {
        await this.scope.DisposeAsync();
        await this.container.DisposeAsync();
    }

    /// <summary>Verifies explicit and direct edits share one write without duplicating sensitive data.</summary>
    /// <example><code>dotnet test --filter UpdateAsync_MixedChanges</code></example>
    [Fact]
    public async Task UpdateAsync_MixedChanges_CapturesEachPropertyOnce()
    {
        var item = Change();
        var changeSetId = EntityChangeHistoryAccessor.GetPendingChangeSets(item).Single().ChangeSetId;
        item.ApiKey = "sample-value";

        var result = await item.UpdateAsync(this.sut);

        result.IsSuccess.ShouldBeTrue(result.ToString());
        EntityChangeHistoryAccessor.GetPendingChangeSets(item).ShouldBeEmpty();
        var rows = await this.db.ChangeHistory.AsNoTracking().ToListAsync();
        rows.Count.ShouldBe(2);
        var name = rows.Single(row => row.PropertyName == nameof(Item.Name));
        name.ChangeSetId.ShouldBe(changeSetId);
        name.CaptureSource.ShouldBe("EntityChange");
        name.OldValue.ShouldBe("\"old\"");
        name.NewValue.ShouldBe("\"new\"");
        var key = rows.Single(row => row.PropertyName == nameof(Item.ApiKey));
        key.CaptureSource.ShouldBe("RepositorySnapshot");
        key.NewValue.ShouldBeNull();
        key.IsRestoreable.ShouldBeFalse();
    }

    /// <summary>Checks that queries and both restore modes work without an IGenericRepository.</summary>
    /// <example><code>dotnet test --filter RestoreAsync_ActiveEntityOnly</code></example>
    [Theory]
    [InlineData(ChangeHistoryRestoreMode.ChangeSet)]
    [InlineData(ChangeHistoryRestoreMode.PointInTime)]
    public async Task RestoreAsync_ActiveEntityOnly_RecordsOnlyRestoreHistory(ChangeHistoryRestoreMode mode)
    {
        var provider = this.scope.ServiceProvider;
        provider.GetService<IGenericRepository<Item>>().ShouldBeNull();
        var service = provider.GetRequiredService<IChangeHistoryService<Item, Store>>();
        (await Change().UpdateAsync(this.sut)).IsSuccess.ShouldBeTrue();
        this.db.ChangeTracker.Clear();
        var query = new ChangeHistoryFindAllQuery { EntityId = "1", EntityType = nameof(Item), IncludeValues = true };
        var rows = await service.FindAllAsync(query);
        rows.IsSuccess.ShouldBeTrue(rows.ToString());
        var id = rows.Value.Values.Single().ChangeSetId;
        var groups = await service.FindAllChangeSetsAsync(query);
        groups.Value.Values.Single().Rows.Single().ChangeSetId.ShouldBe(id);

        var result = await service.RestoreAsync(new(1, id, "Undo", RestoreMode: mode));

        result.IsSuccess.ShouldBeTrue(result.ToString());
        (await this.db.Set<Item>().AsNoTracking().SingleAsync()).Name.ShouldBe("old");
        (await this.db.ChangeHistory.CountAsync()).ShouldBe(2);
        var restore = await this.db.ChangeHistory.AsNoTracking().SingleAsync(row => row.ChangeSetId != id);
        restore.Operation.ShouldBe("Restore");
        restore.NewValue.ShouldBe("\"old\"");
    }

    /// <summary>Checks transactional deduplication and acknowledgement of only the flushed changes.</summary>
    /// <example><code>dotnet test --filter UpdateAsync_MultipleWrites</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateAsync_MultipleWrites_AcknowledgesOnlyAfterCommit(bool commit)
    {
        var item = Change();
        (await this.sut.Provider.BeginTransactionAsync()).IsSuccess.ShouldBeTrue();
        (await item.UpdateAsync(this.sut)).IsSuccess.ShouldBeTrue();
        item.Change().Set(e => e.Name, "next").Apply().IsSuccess.ShouldBeTrue();
        (await item.UpdateAsync(this.sut)).IsSuccess.ShouldBeTrue();
        EntityChangeHistoryAccessor.GetPendingChangeSets(item).Count.ShouldBe(2);
        (await this.db.ChangeHistory.CountAsync()).ShouldBe(2);

        var result = commit ? await this.sut.Provider.CommitTransactionAsync() : await this.sut.Provider.RollbackAsync();

        result.IsSuccess.ShouldBeTrue(result.ToString());
        EntityChangeHistoryAccessor.GetPendingChangeSets(item).Count.ShouldBe(commit ? 0 : 2);
        (await this.db.ChangeHistory.CountAsync()).ShouldBe(commit ? 2 : 0);
        (await this.db.Set<Item>().AsNoTracking().SingleAsync()).Name.ShouldBe(commit ? "next" : "old");
    }

    /// <summary>Forces the database to reject history rows, then retries the same changes.</summary>
    /// <example><code>dotnet test --filter WriteAsync_HistoryFails</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriteAsync_HistoryFails_RollsBackAndPermitsRetry(bool insert)
    {
        var item = Change();
        if (insert) { item.Id = 0; }

        await this.RejectHistoryAsync();

        var failed = insert ? await item.InsertAsync(this.sut) : await item.UpdateAsync(this.sut);

        failed.IsFailure.ShouldBeTrue();
        item.Id.ShouldBe(insert ? 0 : 1);
        this.db.ChangeHistory.Local.ShouldBeEmpty();
        EntityChangeHistoryAccessor.GetPendingChangeSets(item).Count.ShouldBe(1);
        (await this.db.Set<Item>().AsNoTracking().SingleAsync()).Name.ShouldBe("old");
        (await this.db.ChangeHistory.CountAsync()).ShouldBe(0);
        await this.AllowHistoryAsync();
        var retry = insert ? await item.InsertAsync(this.sut) : await item.UpdateAsync(this.sut);
        retry.IsSuccess.ShouldBeTrue(retry.ToString());
        EntityChangeHistoryAccessor.GetPendingChangeSets(item).ShouldBeEmpty();
        var rows = await this.db.ChangeHistory.AsNoTracking().ToListAsync();
        rows.ShouldNotBeEmpty();
        rows.ShouldAllBe(row => row.EntityId == item.Id.ToString());
    }

    /// <summary>Verifies generated keys and both upsert outcomes.</summary>
    /// <example><code>dotnet test --filter UpsertAsync_KnownOrGenerated</code></example>
    [Theory]
    [InlineData(0, "Create")]
    [InlineData(2, "Create")]
    [InlineData(1, "Update")]
    public async Task UpsertAsync_KnownOrGeneratedKey_RecordsActualOperation(int key, string expected)
    {
        var item = new Item { Id = key, Name = "changed" };
        if (engine == DomainModelProvider.SqlServer && key == 2)
        {
            // SQL Server requires an explicit opt-in for a caller-assigned identity on this connection.
            await this.db.Database.OpenConnectionAsync();
            await this.db.Database.ExecuteSqlRawAsync("SET IDENTITY_INSERT [Items] ON");
        }

        var outcome = await item.UpsertAsync(this.sut);

        outcome.IsSuccess.ShouldBeTrue(outcome.ToString());
        item.Id.ShouldBeGreaterThan(0);
        var row = await this.db.ChangeHistory.AsNoTracking().SingleAsync();
        row.Operation.ShouldBe(expected);
        row.EntityId.ShouldBe(item.Id.ToString());
        row.OldValue.ShouldBe(key == 1 ? "\"old\"" : null);
        row.NewValue.ShouldBe("\"changed\"");
    }

    /// <summary>Requires real originals for tracker capture and records best-effort diagnostics.</summary>
    /// <example><code>dotnet test --filter UpdateAsync_Tracker</code></example>
    [Theory]
    [InlineData(true, ChangeHistoryCaptureMode.Required)]
    [InlineData(false, ChangeHistoryCaptureMode.Required)]
    [InlineData(false, ChangeHistoryCaptureMode.BestEffort)]
    public async Task UpdateAsync_Tracker_HonorsCaptureMode(bool tracked, ChangeHistoryCaptureMode mode)
    {
        this.options.Track<Item>().CaptureDirectMutations(ChangeHistoryCaptureStrategy.EfChangeTracker, mode);
        var item = tracked ? await this.db.Set<Item>().SingleAsync() : new Item { Id = 1 };
        item.Name = "changed";

        var result = await item.UpdateAsync(this.sut);

        var succeeds = tracked || mode == ChangeHistoryCaptureMode.BestEffort;
        result.IsSuccess.ShouldBe(succeeds);
        (await this.db.Set<Item>().AsNoTracking().SingleAsync()).Name.ShouldBe(succeeds ? "changed" : "old");
        if (succeeds)
        {
            var row = await this.db.ChangeHistory.SingleAsync();
            row.CaptureSource.ShouldBe("EfChangeTracker");
            row.CaptureStatus.ShouldBe(tracked ? "Captured" : "Failed");
        }
        else
        {
            (await this.db.ChangeHistory.AnyAsync()).ShouldBeFalse();
        }
    }

    /// <summary>Uses the merged target for snapshots and explicit values.</summary>
    /// <example><code>dotnet test --filter UpdateAsync_CustomMerge</code></example>
    [Theory]
    [InlineData(true, ChangeHistoryCaptureStrategy.RepositorySnapshot)]
    [InlineData(false, ChangeHistoryCaptureStrategy.RepositorySnapshot)]
    [InlineData(false, ChangeHistoryCaptureStrategy.EfChangeTracker)]
    public async Task UpdateAsync_CustomMerge_RecordsStoredValue(bool fluent, ChangeHistoryCaptureStrategy strategy)
    {
        this.options.Track<Item>().CaptureDirectMutations(strategy, ChangeHistoryCaptureMode.Required);
        var settings = new EntityFrameworkActiveEntityProviderOptions<Store, Item>
        {
            MergeStrategy = async (context, item, ct) =>
            {
                var target = await context.Set<Item>().SingleAsync(ct);
                target.Name = item.Name.ToUpperInvariant();
                return Result<Item>.Success(target);
            }
        };
        var sut = new ActiveEntityContext<Item, int>(new EntityFrameworkActiveEntityProvider<Item, int, Store>(this.db, settings), this.sut.Behaviors);
        var item = fluent ? Change() : new Item { Id = 1, Name = "new" };

        var result = await item.UpdateAsync(sut);

        result.IsSuccess.ShouldBeTrue(result.ToString());
        (await this.db.ChangeHistory.AsNoTracking().SingleAsync()).NewValue.ShouldBe("\"NEW\"");
        EntityChangeHistoryAccessor.GetPendingChangeSets(item).ShouldBeEmpty();
    }

    /// <summary>Captures a configured owned path from the persisted snapshot.</summary>
    /// <example><code>dotnet test --filter UpdateAsync_OwnedPath</code></example>
    [Fact]
    public async Task UpdateAsync_OwnedPath_RecordsPreviousAndCurrentValues()
    {
        this.options.Track<Item>().CaptureOwned(item => item.Location);
        var item = await this.db.Set<Item>().SingleAsync();
        item.Location = new Address { City = "London" };
        await this.db.SaveChangesAsync();
        item.Location.City = "Paris";

        var result = await item.UpdateAsync(this.sut);

        result.IsSuccess.ShouldBeTrue(result.ToString());
        var row = await this.db.ChangeHistory.AsNoTracking().SingleAsync();
        row.PropertyPath.ShouldBe("Location.City");
        row.OldValue.ShouldBe("\"London\"");
        row.NewValue.ShouldBe("\"Paris\"");
    }

    /// <summary>Loads related rows for snapshot comparison and for restore in a fresh tracker.</summary>
    /// <example><code>dotnet test --filter RestoreAsync_RelatedValues</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestoreAsync_RelatedValues_ReplaysCapturedChanges(bool graph)
    {
        if (graph)
        {
            this.options.Track<Item>().CaptureGraph(nameof(Item.Tags));
        }
        else
        {
            this.options.Track<Item>().CaptureCollection(e => e.Tags, tag => tag.Id);
        }

        var item = await this.db.Set<Item>().SingleAsync();
        var tag = new Tag { Id = Guid.NewGuid(), Label = "previous" };
        item.Tags.Add(tag);
        this.db.Add(tag);
        await this.db.SaveChangesAsync();
        tag.Label = "revised";
        var update = await item.UpdateAsync(this.sut);
        update.IsSuccess.ShouldBeTrue(update.ToString());
        var row = await this.db.ChangeHistory.AsNoTracking().SingleAsync();
        row.PropertyPath.ShouldBe($"Tags[{tag.Id}].Label");
        row.OldValue.ShouldBe("\"previous\"");
        row.NewValue.ShouldBe("\"revised\"");
        this.db.ChangeTracker.Clear();
        var service = this.scope.ServiceProvider.GetRequiredService<IChangeHistoryService<Item, Store>>();

        var result = await service.RestoreAsync(new(1, row.ChangeSetId));

        result.IsSuccess.ShouldBeTrue(result.ToString());
        (await this.db.Set<Tag>().AsNoTracking().SingleAsync()).Label.ShouldBe("previous");
        (await this.db.ChangeHistory.CountAsync()).ShouldBe(2);
    }

    /// <summary>Captures a computed assignment even when it changes the filter column.</summary>
    /// <example><code>dotnet test --filter UpdateSetAsync_Computed</code></example>
    [Fact]
    public async Task UpdateSetAsync_ComputedAssignment_RecordsActualValues()
    {
        var result = await Item.UpdateSetAsync(this.sut, e => e.Name == "old", set => set.Set(e => e.Name, e => e.Name + "!"));

        result.IsSuccess.ShouldBeTrue(result.ToString());
        result.Value.ShouldBe(1);
        var row = await this.db.ChangeHistory.AsNoTracking().SingleAsync();
        row.CaptureSource.ShouldBe("UpdateSet");
        row.BulkOperationId.ShouldNotBeNull();
        row.OldValue.ShouldBe("\"old\"");
        row.NewValue.ShouldBe("\"old!\"");
    }

    /// <summary>Checks required limits, best-effort summaries, and disabled set capture.</summary>
    /// <example><code>dotnet test --filter UpdateSetAsync_AboveLimit</code></example>
    [Theory]
    [InlineData(ChangeHistoryCaptureMode.Required)]
    [InlineData(ChangeHistoryCaptureMode.BestEffort)]
    [InlineData(ChangeHistoryCaptureMode.Disabled)]
    public async Task UpdateSetAsync_AboveLimit_AppliesConfiguredMode(ChangeHistoryCaptureMode mode)
    {
        this.options.Track<Item>().CaptureUpdateSet(mode, 1);
        this.db.Add(new Item { Name = "old" });
        await this.db.SaveChangesAsync();
        this.db.ChangeTracker.Clear();

        var result = await Item.UpdateSetAsync(this.sut, new[] { new Specification<Item>(e => e.Name == "old") },
            set => set.Set(e => e.Name, "changed"));

        var required = mode == ChangeHistoryCaptureMode.Required;
        result.IsFailure.ShouldBe(required);
        (await this.db.Set<Item>().CountAsync(e => e.Name == "changed")).ShouldBe(required ? 0 : 2);
        if (mode == ChangeHistoryCaptureMode.BestEffort)
        {
            var row = await this.db.ChangeHistory.SingleAsync();
            row.CaptureStatus.ShouldBe("Summary");
            row.AffectedEntityCount.ShouldBe(2);
            row.IsRestoreable.ShouldBeFalse();
        }
        else
        {
            (await this.db.ChangeHistory.AnyAsync()).ShouldBeFalse();
        }
    }

    /// <summary>Checks that a failed SQL history insert rolls back the set mutation.</summary>
    /// <example><code>dotnet test --filter UpdateSetAsync_HistoryRejected</code></example>
    [Fact]
    public async Task UpdateSetAsync_HistoryRejected_RollsBackUpdate()
    {
        await this.RejectHistoryAsync();

        var result = await Item.UpdateSetAsync(this.sut, e => e.Id == 1, set => set.Set(e => e.Name, "changed"));

        result.IsFailure.ShouldBeTrue();
        (await this.db.Set<Item>().AsNoTracking().SingleAsync()).Name.ShouldBe("old");
        this.db.ChangeHistory.Local.ShouldBeEmpty();
    }

    /// <summary>Checks that native bulk writes retain their separate summary policy without duplicate creates.</summary>
    /// <example><code>dotnet test --filter BulkInsertAsync_Native</code></example>
    [Fact]
    public async Task BulkInsertAsync_Native_WritesOneSummary()
    {
        this.options.Track<Item>().CaptureBulkInserts();

        var result = await Item.BulkInsertAsync(this.sut, [new Item { Name = "first" }, new Item { Name = "second" }]);

        result.IsSuccess.ShouldBeTrue(result.ToString());
        (await this.db.Set<Item>().CountAsync()).ShouldBe(3);
        var row = await this.db.ChangeHistory.SingleAsync();
        row.Operation.ShouldBe("BulkInsert");
        row.AffectedEntityCount.ShouldBe(2);
    }

    /// <summary>Checks that a failed insert rolls back to its savepoint without losing a successful earlier write.</summary>
    /// <example><code>dotnet test --filter InsertAsync_OwnedTransaction</code></example>
    [Fact]
    public async Task InsertAsync_OwnedTransaction_PreservesEarlierWritesOnHistoryFailure()
    {
        (await this.sut.Provider.BeginTransactionAsync()).IsSuccess.ShouldBeTrue();
        var first = Change();
        (await first.UpdateAsync(this.sut)).IsSuccess.ShouldBeTrue();
        await this.RejectHistoryAsync();
        var item = new Item { Name = "rejected" };

        var result = await item.InsertAsync(this.sut);

        result.IsFailure.ShouldBeTrue();
        item.Id.ShouldBe(0);
        (await this.sut.Provider.CommitTransactionAsync()).IsSuccess.ShouldBeTrue();
        (await this.db.Set<Item>().AsNoTracking().SingleAsync()).Name.ShouldBe("new");
        (await this.db.ChangeHistory.CountAsync()).ShouldBe(1);
        EntityChangeHistoryAccessor.GetPendingChangeSets(first).ShouldBeEmpty();
    }

    /// <summary>Checks that an explicit rollback also removes staged restore rows from the context.</summary>
    /// <example><code>dotnet test --filter RestoreAsync_Rollback</code></example>
    [Fact]
    public async Task RestoreAsync_Rollback_RevertsEntityAndRestoreRows()
    {
        (await Change().UpdateAsync(this.sut)).IsSuccess.ShouldBeTrue();
        this.db.ChangeTracker.Clear();
        var id = (await this.db.ChangeHistory.AsNoTracking().SingleAsync()).ChangeSetId;
        var service = this.scope.ServiceProvider.GetRequiredService<IChangeHistoryService<Item, Store>>();
        (await this.sut.Provider.BeginTransactionAsync()).IsSuccess.ShouldBeTrue();
        var restored = await service.RestoreAsync(new(1, id));
        restored.IsSuccess.ShouldBeTrue(restored.ToString());

        (await this.sut.Provider.RollbackAsync()).IsSuccess.ShouldBeTrue();

        await this.db.SaveChangesAsync();
        (await this.db.Set<Item>().AsNoTracking().SingleAsync()).Name.ShouldBe("new");
        (await this.db.ChangeHistory.CountAsync()).ShouldBe(1);
    }

    /// <summary>Checks that a rejected restore leaves no writes for the next save.</summary>
    /// <example><code>dotnet test --filter RestoreAsync_HistoryFails</code></example>
    [Fact]
    public async Task RestoreAsync_HistoryFails_DoesNotLeaveStagedChanges()
    {
        (await Change().UpdateAsync(this.sut)).IsSuccess.ShouldBeTrue();
        this.db.ChangeTracker.Clear();
        var id = (await this.db.ChangeHistory.AsNoTracking().SingleAsync()).ChangeSetId;
        var service = this.scope.ServiceProvider.GetRequiredService<IChangeHistoryService<Item, Store>>();
        await this.RejectHistoryAsync();

        var result = await service.RestoreAsync(new(1, id));

        result.IsFailure.ShouldBeTrue();
        this.db.ChangeTracker.HasChanges().ShouldBeFalse();
        (await this.db.Set<Item>().AsNoTracking().SingleAsync()).Name.ShouldBe("new");
        (await this.db.ChangeHistory.CountAsync()).ShouldBe(1);
    }

    /// <summary>Verifies that discarding a write in a lifecycle hook leaves its change sets available for retry.</summary>
    /// <example><code>dotnet test --filter UpdateAsync_RejectedCallback</code></example>
    [Fact]
    public async Task UpdateAsync_RejectedCallback_PreservesPendingChanges()
    {
        var item = Change();
        item.RejectUpdate = true;

        var result = await item.UpdateAsync(this.sut);

        result.IsFailure.ShouldBeTrue();
        EntityChangeHistoryAccessor.GetPendingChangeSets(item).Count.ShouldBe(1);
        (await this.db.Set<Item>().AsNoTracking().SingleAsync()).Name.ShouldBe("old");
        (await this.db.ChangeHistory.AnyAsync()).ShouldBeFalse();
    }

    /// <summary>Verifies that the suppression scope covers both tracked and SQL updates.</summary>
    /// <example><code>dotnet test --filter Suppress_Writes</code></example>
    [Fact]
    public async Task Suppress_Writes_SavesWithoutHistory()
    {
        using (ChangeHistoryCaptureScope.Suppress())
        {
            (await new Item { Id = 1, Name = "changed" }.UpdateAsync(this.sut)).IsSuccess.ShouldBeTrue();
            (await Item.UpdateSetAsync(this.sut, e => e.Id == 1, set => set.Set(e => e.Name, "final"))).IsSuccess.ShouldBeTrue();
        }

        (await this.db.Set<Item>().AsNoTracking().SingleAsync()).Name.ShouldBe("final");
        (await this.db.ChangeHistory.AnyAsync()).ShouldBeFalse();
    }

    private static Item Change()
    {
        var item = new Item { Id = 1, Name = "old" };
        item.Change().Set(e => e.Name, "new").Apply().IsSuccess.ShouldBeTrue();
        return item;
    }

    // Reject new rows only, so a failed second write can roll back without losing earlier history.
    private Task RejectHistoryAsync() => engine switch
    {
        DomainModelProvider.SqlServer => this.db.Database.ExecuteSqlRawAsync(
            "ALTER TABLE [__ChangeHistory_Entries] WITH NOCHECK ADD CONSTRAINT reject_history CHECK (1 = 0)"),
        DomainModelProvider.PostgreSql => this.db.Database.ExecuteSqlRawAsync(
            """ALTER TABLE "__ChangeHistory_Entries" ADD CONSTRAINT reject_history CHECK (false) NOT VALID"""),
        _ => this.db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER reject_history BEFORE INSERT ON __ChangeHistory_Entries BEGIN SELECT RAISE(ABORT,'history rejected'); END")
    };

    private Task AllowHistoryAsync() => engine switch
    {
        DomainModelProvider.SqlServer => this.db.Database.ExecuteSqlRawAsync(
            "ALTER TABLE [__ChangeHistory_Entries] DROP CONSTRAINT reject_history"),
        DomainModelProvider.PostgreSql => this.db.Database.ExecuteSqlRawAsync(
            """ALTER TABLE "__ChangeHistory_Entries" DROP CONSTRAINT reject_history"""),
        _ => this.db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_history")
    };

    /// <summary>Test ActiveEntity with a database-generated key.</summary>
    /// <example><code>var item = new Item { Name = "Sample" };</code></example>
    public sealed class Item : ActiveEntity<Item, int>
    {
        /// <summary>Gets or sets the item name.</summary>
        /// <example><code>item.Name = "Sample";</code></example>
        public string Name { get; set; }

        /// <summary>Gets or sets the sensitive sample property.</summary>
        /// <example><code>item.ApiKey = "sample-value";</code></example>
        public string ApiKey { get; set; }

        /// <summary>Gets or sets the owned location.</summary>
        /// <example><code>item.Location = new Address { City = "London" };</code></example>
        public Address Location { get; set; }

        /// <summary>Gets or sets related tags whose changes can be restored by identity.</summary>
        /// <example><code>item.Tags.Add(new Tag { Label = "Sample" });</code></example>
        public List<Tag> Tags { get; set; } = [];

        /// <summary>Gets or sets whether to reject the update in its lifecycle callback.</summary>
        /// <example><code>item.RejectUpdate = true;</code></example>
        public bool? RejectUpdate { get; set; }

        /// <inheritdoc />
        protected override Task<Result> OnAfterUpdateAsync(IActiveEntityEntityProvider<Item, int> provider, CancellationToken ct) =>
            Task.FromResult(this.RejectUpdate == true ? Result.Failure("Rejected by item") : Result.Success());
    }

    /// <summary>Identifiable related entity for collection and graph history.</summary>
    /// <example><code>var tag = new Tag { Label = "Sample" };</code></example>
    public sealed class Tag
    {
        /// <summary>Gets or sets the persistent tag identifier.</summary>
        /// <example><code>tag.Id = Guid.NewGuid();</code></example>
        public Guid Id { get; set; }

        /// <summary>Gets or sets the editable label.</summary>
        /// <example><code>tag.Label = "Sample";</code></example>
        public string Label { get; set; }
    }

    /// <summary>Owned value for snapshot capture.</summary>
    /// <example><code>var address = new Address { City = "London" };</code></example>
    public sealed class Address
    {
        /// <summary>Gets or sets the city.</summary>
        /// <example><code>address.City = "London";</code></example>
        public string City { get; set; }
    }

    /// <summary>Relational context for the ActiveEntity and its history rows.</summary>
    /// <example><code>services.AddDbContext&lt;Store&gt;();</code></example>
    public sealed class Store(DbContextOptions<Store> options) : DbContext(options), IChangeHistoryContext
    {
        /// <summary>Gets or sets the mapped history rows.</summary>
        /// <example><code>var count = await store.ChangeHistory.CountAsync();</code></example>
        public DbSet<ChangeHistoryEntry> ChangeHistory { get; set; }

        /// <inheritdoc />
        protected override void OnModelCreating(ModelBuilder builder)
        {
            builder.Entity<Item>().ToTable("Items").Ignore(e => e.DomainEvents).Ignore(e => e.RejectUpdate);
            builder.Entity<Item>().OwnsOne(e => e.Location);
            builder.Entity<Item>().HasMany(e => e.Tags).WithOne().HasForeignKey("ItemId").IsRequired();
        }
    }
}

/// <summary>Runs the history contract on an in-memory SQLite database without Docker.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ActiveEntityChangeHistorySqliteIntegrationTests</code></example>
public sealed class ActiveEntityChangeHistorySqliteIntegrationTests()
    : ActiveEntityChangeHistoryIntegrationTests(DomainModelProvider.Sqlite);

/// <summary>Runs the history contract on SQL Server in Testcontainers.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ActiveEntityChangeHistorySqlServerIntegrationTests</code></example>
[Collection(nameof(DomainModelPersistenceCollection))]
public sealed class ActiveEntityChangeHistorySqlServerIntegrationTests(DomainModelPersistenceFixture fixture)
    : ActiveEntityChangeHistoryIntegrationTests(DomainModelProvider.SqlServer, fixture);

/// <summary>Runs the history contract on PostgreSQL in Testcontainers.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ActiveEntityChangeHistoryPostgreSqlIntegrationTests</code></example>
[Collection(nameof(DomainModelPersistenceCollection))]
public sealed class ActiveEntityChangeHistoryPostgreSqlIntegrationTests(DomainModelPersistenceFixture fixture)
    : ActiveEntityChangeHistoryIntegrationTests(DomainModelProvider.PostgreSql, fixture);
