// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Shared.Domain;

using System.Text.Json;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Repositories;
using BridgingIT.DevKit.Infrastructure.EntityFramework;
using BridgingIT.DevKit.Infrastructure.EntityFramework.Repositories;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

/// <summary>Defines audit persistence and failure recovery requirements shared by relational provider suites.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~AuditState</code></example>
public abstract class AuditStatePersistenceContractTests
{
    /// <summary>Creates an isolated database for the current scenario.</summary>
    /// <example><code>var options = this.CreateOptions();</code></example>
    protected abstract DbContextOptions<AuditContext> CreateOptions();

    /// <summary>Records the creator when an upsert inserts a new generated-key entity.</summary>
    /// <example><code>await suite.Upsert_NewEntity_RecordsCreator(false);</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Upsert_NewEntity_RecordsCreator(bool active)
    {
        var options = this.CreateOptions();
        var entry = new AuditEntry { Name = "New" };
        await using (var context = new AuditContext(options))
        {
            await context.Database.EnsureCreatedAsync();
            await UpsertAsync(context, entry, active, "creator", RepositoryActionResult.Inserted);
        }

        await using var reader = new AuditContext(options);
        var sut = await reader.Entries.SingleAsync();
        sut.Id.ShouldNotBe(Guid.Empty);
        sut.AuditState.CreatedBy.ShouldBe("creator");
        sut.AuditState.CreatedDate.ShouldNotBe(default);
        sut.AuditState.UpdatedBy.ShouldBeNull();
        sut.AuditState.UpdatedDate.ShouldBe(sut.AuditState.CreatedDate);
    }

    /// <summary>Preserves stored creation metadata and records the editor of a detached upsert.</summary>
    /// <example><code>await suite.Upsert_DetachedEntity_PreservesCreationAndRecordsEditor(true);</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Upsert_DetachedEntity_PreservesCreationAndRecordsEditor(bool active)
    {
        var options = this.CreateOptions();
        var source = await SeedAsync(options, active);
        var created = source.AuditState.CreatedDate;
        var replacement = new AuditEntry { Id = source.Id, Name = "Replacement", ConcurrencyVersion = source.ConcurrencyVersion };
        await using (var context = new AuditContext(options))
        {
            await UpsertAsync(context, replacement, active, "editor", RepositoryActionResult.Updated);
        }

        await using var reader = new AuditContext(options);
        var sut = await reader.Entries.SingleAsync();
        sut.Name.ShouldBe("Replacement");
        sut.AuditState.CreatedBy.ShouldBe("creator");
        sut.AuditState.CreatedDate.ShouldBe(created);
        sut.AuditState.UpdatedBy.ShouldBe("editor");
        sut.AuditState.UpdatedDate.ShouldNotBeNull();
        sut.AuditState.UpdatedDate.Value.ShouldBeGreaterThanOrEqualTo(created);
    }

    /// <summary>Rejects set deletion before it can physically remove an audited soft-delete row.</summary>
    /// <example><code>await suite.DeleteSet_SoftDeletionEnabled_RejectsWithoutWriting(false);</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeleteSet_SoftDeletionEnabled_RejectsWithoutWriting(bool active)
    {
        var options = this.CreateOptions();
        var source = await SeedAsync(options, active);
        var before = Json(source.AuditState);
        await using (var context = new AuditContext(options))
        {
            var specification = new Specification<AuditEntry>(e => e.Id == source.Id);
            if (active)
            {
                var result = await AuditEntry.DeleteSetAsync(Session(context), specification);
                result.HasError<InvalidOperationError>().ShouldBeTrue(result.ToString());
            }
            else
            {
                await Should.ThrowAsync<NotSupportedException>(() => Repo(context).DeleteSetAsync(specification));
            }
        }

        await using var reader = new AuditContext(options);
        var sut = await reader.Entries.SingleAsync();
        Json(sut.AuditState).ShouldBe(before);
        sut.ConcurrencyVersion.ShouldBe(source.ConcurrencyVersion);
    }

    /// <summary>Rejects set updates instead of modifying visible or deleted rows without auditing.</summary>
    /// <example><code>await suite.UpdateSet_AuditingEnabled_RejectsWithoutWriting(true);</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdateSet_AuditingEnabled_RejectsWithoutWriting(bool active)
    {
        var options = this.CreateOptions();
        var source = await SeedAsync(options, active);
        await using (var context = new AuditContext(options))
        {
            var retired = new AuditEntry { Name = "Retired" };
            await InsertAsync(context, retired, active);
            await DeleteAsync(context, retired, active);
        }

        await using (var context = new AuditContext(options))
        {
            if (active)
            {
                var result = await AuditEntry.UpdateSetAsync(Session(context), new Specification<AuditEntry>(e => true),
                    set => set.Set(e => e.Name, "Changed"));
                result.HasError<InvalidOperationError>().ShouldBeTrue(result.ToString());
            }
            else
            {
                await Should.ThrowAsync<NotSupportedException>(() => Repo(context).UpdateSetAsync(set => set.Set(e => e.Name, "Changed")));
            }
        }

        await using var reader = new AuditContext(options);
        var rows = await reader.Entries.ToListAsync();
        rows.Count.ShouldBe(2);
        rows.Single(e => e.Id == source.Id).Name.ShouldBe("Stored");
        rows.Single(e => e.Name == "Retired").AuditState.IsDeleted().ShouldBeTrue();
    }

    /// <summary>Restores the caller's audit reference and metadata after a stale soft-delete fails.</summary>
    /// <example><code>await suite.Delete_StaleVersion_RestoresAuditAndRetainsWinningRow(false);</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_StaleVersion_RestoresAuditAndRetainsWinningRow(bool active)
    {
        var options = this.CreateOptions();
        var stale = await SeedAsync(options, active);
        var originalAudit = stale.AuditState;
        var before = Json(originalAudit);
        Guid winningVersion;
        await using (var context = new AuditContext(options))
        {
            var winner = await context.Entries.SingleAsync();
            winner.Name = "Winner";
            if (active) (await winner.UpdateAsync(Session(context, "editor"))).IsSuccess.ShouldBeTrue();
            else await Repo(context, "editor").UpdateAsync(winner);
            winningVersion = winner.ConcurrencyVersion;
        }

        await using (var context = new AuditContext(options))
        {
            if (active)
            {
                var result = await stale.DeleteAsync(Session(context, "loser"));
                result.HasError<ConcurrencyError>().ShouldBeTrue(result.ToString());
            }
            else
            {
                await Should.ThrowAsync<DbUpdateConcurrencyException>(() => Repo(context, "loser").DeleteAsync(stale));
            }
        }

        stale.AuditState.ShouldBeSameAs(originalAudit);
        Json(stale.AuditState).ShouldBe(before);
        await using var reader = new AuditContext(options);
        var sut = await reader.Entries.SingleAsync();
        sut.Name.ShouldBe("Winner");
        sut.ConcurrencyVersion.ShouldBe(winningVersion);
        sut.AuditState.IsDeleted().ShouldBeFalse();
    }

    /// <summary>Prevents an audit mutation rejected by validation from being flushed by another operation.</summary>
    /// <example><code>await suite.Delete_ValidationFailure_DoesNotLeakIntoNextSave(true);</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_ValidationFailure_DoesNotLeakIntoNextSave(bool byId)
    {
        var options = this.CreateOptions();
        var entry = await SeedAsync(options, true);
        await using (var context = new AuditContext(options))
        {
            var tracked = await context.Entries.SingleAsync();
            var originalAudit = tracked.AuditState;
            var before = Json(originalAudit);
            var validator = new InlineValidator<AuditEntry>();
            validator.RuleFor(e => e.Name).NotEqual("Stored");
            using var services = new ServiceCollection()
                .AddSingleton(new ValidatorRegistration<AuditEntry>(validator, ApplyOn.Delete))
                .BuildServiceProvider();
            var normal = Session(context, "deleter");
            var sut = new ActiveEntityContext<AuditEntry, Guid>(normal.Provider,
                [.. normal.Behaviors, new ActiveEntityValidationBehavior<AuditEntry, Guid>(services)]);
            var rejected = byId ? await AuditEntry.DeleteAsync(sut, entry.Id) : await tracked.DeleteAsync(sut);
            rejected.IsFailure.ShouldBeTrue();
            tracked.AuditState.ShouldBeSameAs(originalAudit);
            Json(tracked.AuditState).ShouldBe(before);
            (await new AuditEntry { Name = "Unrelated" }.InsertAsync(Session(context))).IsSuccess.ShouldBeTrue();
        }

        await using var reader = new AuditContext(options);
        var retained = await reader.Entries.SingleAsync(e => e.Id == entry.Id);
        retained.AuditState.IsDeleted().ShouldBeFalse();
        retained.AuditState.DeletedBy.ShouldBeNull();
    }

    /// <summary>Restores audit values after a lifecycle callback rejects an update and allows the context to be reused.</summary>
    /// <example><code>await suite.Update_LifecycleFailure_RestoresAuditBeforeNextSave();</code></example>
    [Fact]
    public async Task Update_LifecycleFailure_RestoresAuditBeforeNextSave()
    {
        var options = this.CreateOptions();
        var entry = await SeedAsync(options, true);
        await using (var context = new AuditContext(options))
        {
            var tracked = await context.Entries.SingleAsync();
            var before = Json(tracked.AuditState);
            tracked.RejectUpdate = true;
            var result = await tracked.UpdateAsync(Session(context, "rejected-editor"));
            result.IsFailure.ShouldBeTrue();
            Json(tracked.AuditState).ShouldBe(before);
            (await new AuditEntry { Name = "Unrelated" }.InsertAsync(Session(context))).IsSuccess.ShouldBeTrue();
        }

        await using var reader = new AuditContext(options);
        var retained = await reader.Entries.SingleAsync(e => e.Id == entry.Id);
        retained.AuditState.UpdatedBy.ShouldBeNull();
        retained.AuditState.CreatedBy.ShouldBe("creator");
    }

    /// <summary>Restores audit values from before the behaviors when an explicit transaction rolls back.</summary>
    /// <example><code>await suite.Update_TransactionRollback_RestoresOriginalAudit();</code></example>
    [Fact]
    public async Task Update_TransactionRollback_RestoresOriginalAudit()
    {
        var options = this.CreateOptions();
        var entry = await SeedAsync(options, true);
        var originalAudit = entry.AuditState;
        var before = Json(originalAudit);
        await using (var context = new AuditContext(options))
        {
            var sut = Session(context, "rolled-back-editor");
            var result = await AuditEntry.WithTransactionAsync(sut, async session =>
            {
                (await entry.UpdateAsync(session)).IsSuccess.ShouldBeTrue();
                return Result.Failure(new ValidationError("Reject the transaction."));
            });
            result.IsFailure.ShouldBeTrue();
            entry.AuditState.ShouldBeSameAs(originalAudit);
            Json(entry.AuditState).ShouldBe(before);
        }

        await using var reader = new AuditContext(options);
        Json((await reader.Entries.SingleAsync()).AuditState).ShouldBe(before);
    }

    /// <summary>Allows explicit physical set deletion when audit soft deletion has been disabled.</summary>
    /// <example><code>await suite.DeleteSet_SoftDeletionDisabled_AllowsPhysicalDeletion(false);</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeleteSet_SoftDeletionDisabled_AllowsPhysicalDeletion(bool active)
    {
        var options = this.CreateOptions();
        var entry = await SeedAsync(options, active);
        await using (var context = new AuditContext(options))
        {
            var specification = new Specification<AuditEntry>(e => e.Id == entry.Id);
            if (active)
            {
                var result = await AuditEntry.DeleteSetAsync(Session(context, softDelete: false), specification);
                result.IsSuccess.ShouldBeTrue(result.ToString());
                result.Value.ShouldBe(1);
            }
            else
            {
                (await Repo(context, softDelete: false).DeleteSetAsync(specification)).ShouldBe(1);
            }
        }

        await using var reader = new AuditContext(options);
        (await reader.Entries.CountAsync()).ShouldBe(0);
    }

    /// <summary>Locks default, explicit enabled, and explicit disabled repository auditing outcomes.</summary>
    /// <example><code>await suite.RepositoryDeletion_ExistingOptions_PreserveOutcome(false, null);</code></example>
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task RepositoryDeletion_ExistingOptions_PreserveOutcome(bool byId, bool? enabled)
    {
        var options = this.CreateOptions();
        var entry = await SeedAsync(options, false);
        await using (var context = new AuditContext(options))
        {
            var sut = Repo(context, softDelete: enabled);
            var result = byId ? await sut.DeleteAsync(entry.Id) : await sut.DeleteAsync(entry);
            result.ShouldBe(RepositoryActionResult.Deleted);
        }

        await using var reader = new AuditContext(options);
        var stored = await reader.Entries.SingleOrDefaultAsync();
        if (enabled != false)
        {
            stored.ShouldNotBeNull();
            stored.AuditState.IsDeleted().ShouldBeTrue();
            stored.AuditState.DeletedBy.ShouldBe("operator");
            (await Repo(reader).ExistsAsync(entry.Id)).ShouldBeFalse();
        }
        else stored.ShouldBeNull();
    }

    /// <summary>Verifies standalone marker retention, visibility, and restoration through both persistence APIs.</summary>
    /// <example><code>await suite.MarkerOnly_DeleteAndRestore_PreservesRow(true, false);</code></example>
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    public async Task MarkerOnly_DeleteAndRestore_PreservesRow(bool active, bool byId, bool excludeDeleted = true)
    {
        var options = this.CreateOptions();
        var entry = new MarkerEntry { Name = "Marker row" };
        await using (var context = new AuditContext(options))
        {
            await context.Database.EnsureCreatedAsync();
            if (active) (await entry.InsertAsync(MarkerSession(context))).IsSuccess.ShouldBeTrue();
            else await MarkerRepo(context, excludeDeleted).InsertAsync(entry);
        }

        await using (var context = new AuditContext(options))
        {
            if (active)
            {
                var result = byId ? await MarkerEntry.DeleteAsync(MarkerSession(context), entry.Id) : await entry.DeleteAsync(MarkerSession(context));
                result.IsSuccess.ShouldBeTrue(result.ToString());
            }
            else
            {
                var sut = MarkerRepo(context, excludeDeleted);
                (byId ? await sut.DeleteAsync(entry.Id) : await sut.DeleteAsync(entry)).ShouldBe(RepositoryActionResult.Deleted);
            }
        }

        MarkerEntry retained;
        await using (var context = new AuditContext(options))
        {
            retained = await context.Markers.AsNoTracking().SingleAsync();
            retained.Deleted.ShouldBe(true);
            retained.Name.ShouldBe("Marker row");
            if (active)
            {
                var sut = MarkerSession(context);
                (await MarkerEntry.CountAsync(sut)).Value.ShouldBe(0);
                (await MarkerEntry.ExistsAsync(sut, entry.Id)).Value.ShouldBeFalse();
                (await MarkerEntry.DeleteSetAsync(sut, new Specification<MarkerEntry>(e => true))).HasError<InvalidOperationError>().ShouldBeTrue();
            }
            else (await MarkerRepo(context, excludeDeleted).CountAsync()).ShouldBe(excludeDeleted ? 0 : 1);
        }

        retained.SetDeleted(false);
        await using (var context = new AuditContext(options))
        {
            if (active) (await retained.UpdateAsync(MarkerSession(context))).IsSuccess.ShouldBeTrue();
            else await MarkerRepo(context, excludeDeleted).UpdateAsync(retained);
        }

        await using var reader = new AuditContext(options);
        (await reader.Markers.SingleAsync()).Deleted.ShouldBe(false);
        if (active) (await MarkerEntry.ExistsAsync(MarkerSession(reader), entry.Id)).Value.ShouldBeTrue();
        else (await MarkerRepo(reader).ExistsAsync(entry.Id)).ShouldBeTrue();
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
        var options = this.CreateOptions();
        await using var context = new AuditContext(options);
        await context.Database.EnsureCreatedAsync();
        var inner = MarkerRepo(context, excludeDeleted: false);
        await inner.InsertAsync(new MarkerEntry { Id = Guid.NewGuid(), Name = "Marker row" });
        var selected = new MarkerEntry { Id = Guid.NewGuid(), Name = "Marker row" };
        if (deleted.HasValue) selected.SetDeleted(deleted.Value);
        await inner.InsertAsync(selected);
        context.ChangeTracker.Clear();
        var sut = MarkerRepo(context, excludeDeleted);
        var specification = new Specification<MarkerEntry>(entry => entry.Id == selected.Id);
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
        (await sut.FindOneAsync(new Specification<MarkerEntry>(entry => entry.Id == missing))).ShouldBeNull();
    }

    /// <summary>Keeps standalone marker input and stored state intact after transaction rollback.</summary>
    /// <example><code>await suite.MarkerOnly_TransactionRollback_DoesNotLeaveDeletion();</code></example>
    [Fact]
    public async Task MarkerOnly_TransactionRollback_DoesNotLeaveDeletion()
    {
        var options = this.CreateOptions();
        var entry = new MarkerEntry { Name = "Retained" };
        await using (var context = new AuditContext(options))
        {
            await context.Database.EnsureCreatedAsync();
            (await entry.InsertAsync(MarkerSession(context))).IsSuccess.ShouldBeTrue();
        }

        var before = entry.ConcurrencyVersion;
        await using (var context = new AuditContext(options))
        {
            var result = await MarkerEntry.WithTransactionAsync(MarkerSession(context), async session =>
            {
                (await entry.DeleteAsync(session)).IsSuccess.ShouldBeTrue();
                return Result.Failure(new ValidationError("Reject transaction"));
            });
            result.IsFailure.ShouldBeTrue();
            entry.Deleted.ShouldBeNull();
            entry.ConcurrencyVersion.ShouldBe(before);
        }

        await using var reader = new AuditContext(options);
        (await reader.Markers.SingleAsync()).Deleted.ShouldBeNull();
    }

    /// <summary>Verifies safe repository deletion and recovery against the current persistence provider.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~AuditState</code></example>
    [Fact]
    public async Task MarkerDelete_StaleEntity_ShouldPreserveNewerRow()
    {
        var options = this.CreateOptions();
        MarkerEntry stale;
        await using (var seed = new AuditContext(options))
        {
            await seed.Database.EnsureCreatedAsync();
            await RawMarker(seed).InsertAsync(new MarkerEntry { Id = Guid.NewGuid(), Name = "Original" });
            stale = await seed.Markers.AsNoTracking().SingleAsync();
        }

        await using (var editor = new AuditContext(options))
        {
            var latest = await editor.Markers.SingleAsync();
            latest.Name = "Newer edit";
            await RawMarker(editor).UpdateAsync(latest);
            latest.ConcurrencyVersion.ShouldNotBe(stale.ConcurrencyVersion);
        }

        await using (var writer = new AuditContext(options))
        {
            var sut = new RepositorySoftDeleteBehavior<MarkerEntry>(RawMarker(writer));
            var error = await Record.ExceptionAsync(() => sut.DeleteAsync(stale));
            (error is DbUpdateConcurrencyException or ResultException).ShouldBeTrue(error?.ToString());
        }

        await using var reader = new AuditContext(options);
        var stored = await reader.Markers.SingleAsync();
        stored.Name.ShouldBe("Newer edit");
        stored.Deleted.ShouldNotBe(true, "a stale entity delete must not retire the newer version");
    }

    /// <summary>Verifies safe repository deletion and recovery against the current persistence provider.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~AuditState</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MarkerDelete_FailedSave_ShouldNotPersistDeletionOnNextWrite(bool tracked)
    {
        var options = this.CreateOptions();
        var id = Guid.NewGuid();
        await using (var seed = new AuditContext(options))
        {
            await seed.Database.EnsureCreatedAsync();
            await RawMarker(seed).InsertAsync(new MarkerEntry { Id = id, Name = "Original" });
        }

        var interceptor = new FailOneSave();
        var failingOptions = new DbContextOptionsBuilder<AuditContext>(options).AddInterceptors(interceptor).Options;
        await using (var writer = new AuditContext(failingOptions))
        {
            var inner = RawMarker(writer);
            var sut = new RepositorySoftDeleteBehavior<MarkerEntry>(inner);
            var caller = tracked ? await writer.Markers.SingleAsync() : null;
            await Should.ThrowAsync<DbUpdateException>(() => tracked ? sut.DeleteAsync(caller) : sut.DeleteAsync(id));
            caller?.Deleted.ShouldBeNull();
            await inner.InsertAsync(new MarkerEntry { Id = Guid.NewGuid(), Name = "Unrelated insert" });
        }

        await using var reader = new AuditContext(options);
        var stored = await reader.Markers.SingleAsync(entry => entry.Id == id);
        stored.Deleted.ShouldNotBe(true, "the rejected deletion must not be saved with an unrelated insert");
    }

    /// <summary>Verifies safe repository deletion and recovery against the current persistence provider.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~AuditState</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AuditDelete_MissingEntity_ShouldNotInsertTombstone(bool byId)
    {
        var options = this.CreateOptions();
        await using (var writer = new AuditContext(options))
        {
            await writer.Database.EnsureCreatedAsync();
            var inner = new EntityFrameworkGenericRepository<AuditEntry>(o => o.DbContext(writer).LoggerFactory(NullLoggerFactory.Instance));
            var sut = new RepositoryAuditStateBehavior<AuditEntry>(inner);
            var entry = new AuditEntry { Id = Guid.NewGuid(), Name = "Previously removed" };
            (byId ? await sut.DeleteAsync(entry.Id) : await sut.DeleteAsync(entry)).ShouldBeOneOf(RepositoryActionResult.None, RepositoryActionResult.NotFound);
            entry.AuditState.Deleted.ShouldBeNull();
        }

        await using var reader = new AuditContext(options);
        (await reader.Entries.CountAsync()).ShouldBe(0, "DeleteAsync must not insert a missing entity");
    }

    /// <summary>Rejects missing-row updates rather than upserting a tombstone.</summary>
    /// <example><code>await suite.RepositoryUpdate_MissingRow_NeverInserts();</code></example>
    [Fact]
    public async Task RepositoryUpdate_MissingRow_NeverInserts()
    {
        var options = this.CreateOptions();
        await using var context = new AuditContext(options);
        await context.Database.EnsureCreatedAsync();
        await Should.ThrowAsync<ResultException>(() => RawMarker(context).UpdateAsync(new MarkerEntry { Id = Guid.NewGuid(), Name = "Missing" }));
        (await context.Markers.CountAsync()).ShouldBe(0);
    }

    private static IGenericRepository<MarkerEntry> RawMarker(AuditContext context) =>
        new EntityFrameworkGenericRepository<MarkerEntry>(o => o.DbContext(context).LoggerFactory(NullLoggerFactory.Instance));

    /// <summary>Rejects one database save to verify recovery before a subsequent write.</summary>
    /// <example><code>builder.AddInterceptors(new FailOneSave());</code></example>
    public sealed class FailOneSave : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        private bool failed;

        /// <inheritdoc />
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!this.failed)
            {
                this.failed = true;
                throw new DbUpdateException("Injected persistence failure");
            }

            return ValueTask.FromResult(result);
        }
    }

    private static string Json(AuditState state) => JsonSerializer.Serialize(state, BridgingIT.DevKit.Common.DefaultJsonSerializerOptions.Create());

    private static async Task<AuditEntry> SeedAsync(DbContextOptions<AuditContext> options, bool active)
    {
        await using var context = new AuditContext(options);
        await context.Database.EnsureCreatedAsync();
        var entry = new AuditEntry { Name = "Stored" };
        await InsertAsync(context, entry, active, "creator");
        // Compare persisted metadata rather than the provider's pre-save timestamp precision.
        context.ChangeTracker.Clear();
        return await context.Entries.AsNoTracking().SingleAsync(e => e.Id == entry.Id);
    }

    private static async Task InsertAsync(AuditContext context, AuditEntry entry, bool active, string actor = "operator")
    {
        if (active) (await entry.InsertAsync(Session(context, actor))).IsSuccess.ShouldBeTrue();
        else await Repo(context, actor).InsertAsync(entry);
    }

    private static async Task UpsertAsync(AuditContext context, AuditEntry entry, bool active, string actor, RepositoryActionResult expected)
    {
        if (active)
        {
            var result = await entry.UpsertAsync(Session(context, actor));
            result.IsSuccess.ShouldBeTrue(result.ToString());
            result.Value.action.ShouldBe(expected);
        }
        else (await Repo(context, actor).UpsertAsync(entry)).action.ShouldBe(expected);
    }

    private static async Task DeleteAsync(AuditContext context, AuditEntry entry, bool active)
    {
        if (active) (await entry.DeleteAsync(Session(context))).IsSuccess.ShouldBeTrue();
        else (await Repo(context).DeleteAsync(entry)).ShouldBe(RepositoryActionResult.Deleted);
    }

    private static IGenericRepository<AuditEntry> Repo(AuditContext context, string actor = "operator", bool? softDelete = true)
    {
        var user = Substitute.For<ICurrentUserAccessor>();
        user.UserName.Returns(actor);
        return new RepositoryAuditStateBehavior<AuditEntry>(NullLoggerFactory.Instance,
            new EntityFrameworkGenericRepository<AuditEntry>(options => options.DbContext(context).LoggerFactory(NullLoggerFactory.Instance).GenericMergeStrategy()),
            softDelete.HasValue ? new() { SoftDeleteEnabled = softDelete.Value } : null, user);
    }

    private static IGenericRepository<MarkerEntry> MarkerRepo(AuditContext context, bool excludeDeleted = true) =>
        new RepositorySoftDeleteBehavior<MarkerEntry>(new EntityFrameworkGenericRepository<MarkerEntry>(
            options => options.DbContext(context).LoggerFactory(NullLoggerFactory.Instance).GenericMergeStrategy()), excludeDeleted);

    private static ActiveEntityContext<MarkerEntry, Guid> MarkerSession(AuditContext context) =>
        new(new EntityFrameworkActiveEntityProvider<MarkerEntry, Guid, AuditContext>(context, options => options.GenericMergeStrategy()),
            [new ActiveEntitySoftDeleteBehavior<MarkerEntry>()]);

    private static ActiveEntityContext<AuditEntry, Guid> Session(AuditContext context, string actor = "operator", bool softDelete = true) =>
        new(new EntityFrameworkActiveEntityProvider<AuditEntry, Guid, AuditContext>(context, options => options.GenericMergeStrategy()),
            [new ActiveEntityAuditStateBehavior<AuditEntry>(new() { AuditUserIdentity = actor, SoftDeleteEnabled = softDelete })]);

    /// <summary>Exercises generated keys, owned audit JSON, soft deletion, and optimistic concurrency.</summary>
    /// <example><code>var entry = new AuditEntry { Name = "Stored" };</code></example>
    public sealed class AuditEntry : ActiveEntity<AuditEntry, Guid>, IAuditable, IConcurrency
    {
        /// <summary>Gets or sets the persisted business value.</summary>
        /// <example><code>entry.Name = "Stored";</code></example>
        public string Name { get; set; }

        /// <summary>Gets or sets the audit state persisted as an owned JSON object.</summary>
        /// <example><code>var created = entry.AuditState.CreatedDate;</code></example>
        public AuditState AuditState { get; set; } = new();

        /// <summary>Gets or sets the optimistic concurrency version.</summary>
        /// <example><code>var expected = entry.ConcurrencyVersion;</code></example>
        public Guid ConcurrencyVersion { get; set; }

        /// <summary>Gets or sets whether the lifecycle callback rejects an update.</summary>
        /// <example><code>entry.RejectUpdate = true;</code></example>
        public bool RejectUpdate { get; set; }

        /// <inheritdoc />
        protected override Task<Result> OnAfterUpdateAsync(IActiveEntityEntityProvider<AuditEntry, Guid> provider, CancellationToken ct) =>
            Task.FromResult(this.RejectUpdate ? Result.Failure(new ValidationError("Rejected update.")) : Result.Success());
    }

    /// <summary>Provides standalone soft deletion without audit metadata.</summary>
    /// <example><code>var entry = new MarkerEntry { Name = "Marker row" };</code></example>
    public sealed class MarkerEntry : ActiveEntity<MarkerEntry, Guid>, ISoftDeletable, IConcurrency
    {
        /// <summary>Gets or sets the persisted business value.</summary>
        /// <example><code>entry.Name = "Stored";</code></example>
        public string Name { get; set; }

        /// <inheritdoc />
        public bool? Deleted { get; private set; }

        /// <inheritdoc />
        public Guid ConcurrencyVersion { get; set; }

        /// <inheritdoc />
        public void SetDeleted(bool value = true) => this.Deleted = value;
    }

    /// <summary>Uses the same audit JSON and concurrency mappings across every relational provider.</summary>
    /// <example><code>await using var context = new AuditContext(options);</code></example>
    public sealed class AuditContext(DbContextOptions<AuditContext> options) : DbContext(options)
    {
        /// <summary>Gets the raw persisted rows, including soft-deleted entries.</summary>
        /// <example><code>var retained = await context.Entries.SingleAsync();</code></example>
        public DbSet<AuditEntry> Entries => this.Set<AuditEntry>();

        /// <summary>Gets the raw standalone-marker rows, including deleted entries.</summary>
        /// <example><code>var retained = await context.Markers.SingleAsync();</code></example>
        public DbSet<MarkerEntry> Markers => this.Set<MarkerEntry>();

        /// <inheritdoc />
        protected override void OnModelCreating(ModelBuilder builder)
        {
            var entry = builder.Entity<AuditEntry>();
            entry.HasKey(entity => entity.Id);
            entry.Property(entity => entity.Id).ValueGeneratedOnAdd();
            entry.Property(entity => entity.ConcurrencyVersion).IsConcurrencyToken().ValueGeneratedNever();
            entry.OwnsOneAuditStateToJson();
            entry.Ignore(entity => entity.RejectUpdate);
            entry.Ignore(entity => entity.DomainEvents);
            var marker = builder.Entity<MarkerEntry>();
            marker.HasKey(entity => entity.Id);
            marker.Property(entity => entity.Id).ValueGeneratedOnAdd();
            marker.Property(entity => entity.ConcurrencyVersion).IsConcurrencyToken().ValueGeneratedNever();
            marker.Ignore(entity => entity.DomainEvents);
        }
    }
}
