// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.UnitTests.EntityFramework.ActiveEntity;

using System.Data.Common;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Outbox;
using BridgingIT.DevKit.Domain.Repositories;
using BridgingIT.DevKit.Infrastructure.EntityFramework;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

/// <summary>Verifies ActiveEntity persistence results against SQLite stored state.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ActiveEntityPersistenceRegressionTests</code></example>
[UnitTest("Infrastructure")]
public class ActiveEntityPersistenceRegressionTests(ITestOutputHelper output)
{
    /// <summary>Verifies that shorthand and explicit registration resolve the same scoped EF Core context.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~UseEntityFrameworkProvider_Shorthand_UsesRegisteredScopedContext</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UseEntityFrameworkProvider_Shorthand_UsesRegisteredScopedContext(bool inferId)
    {
        await using var database = await CreateDatabaseAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => new LedgerContext(database));
        services.AddActiveEntity(c =>
        {
            if (inferId)
            {
                c.For<LedgerEntry>()
                    .AddBehaviorType(typeof(ActiveEntityLoggingBehavior<LedgerEntry>))
                    .UseEntityFrameworkProvider<LedgerContext>();
            }
            else
            {
                c.For<LedgerEntry, int>()
                    .AddLoggingBehavior()
                    .UseEntityFrameworkProvider<LedgerContext>();
            }

            c.For<AuditEntry, int>()
                .UseEntityFrameworkProvider<AuditEntry, int, LedgerContext>();
        });
        await using var serviceProvider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = serviceProvider.CreateAsyncScope();

        var sut = scope.ServiceProvider.GetRequiredService<IActiveEntityEntityProvider<LedgerEntry, int>>();
        var result = await sut.FindOneAsync(1);

        result.IsSuccess.ShouldBeTrue(result.ToString());
        result.Value.Name.ShouldBe("original");
        sut.ShouldBeOfType<EntityFrameworkActiveEntityProvider<LedgerEntry, int, LedgerContext>>();
        var explicitProvider = scope.ServiceProvider.GetRequiredService<IActiveEntityEntityProvider<AuditEntry, int>>();
        sut.TransactionIdentity.ShouldBeSameAs(explicitProvider.TransactionIdentity);
        var logging = scope.ServiceProvider.GetServices<IActiveEntityBehavior<LedgerEntry>>().ShouldHaveSingleItem();
        logging.ShouldBeOfType<ActiveEntityLoggingBehavior<LedgerEntry>>();
    }

    /// <summary>Reads entity identifiers when the EF model maps the key through a different CLR property.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~FindAllIdsAsync_AliasedKey_ReturnsEntityIdentifiers</code></example>
    [Fact]
    public async Task FindAllIdsAsync_AliasedKey_ReturnsEntityIdentifiers()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var context = new AliasedKeyContext(connection);
        await context.Database.EnsureCreatedAsync();
        context.AddRange(new AliasedKeyEntry { Id = 7 }, new AliasedKeyEntry { Id = 9 });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        var sut = new EntityFrameworkActiveEntityProvider<AliasedKeyEntry, int, AliasedKeyContext>(context);
        var options = new FindOptions<AliasedKeyEntry>(orderExpression: e => e.DatabaseKey);
        var pageOptions = new FindOptions<AliasedKeyEntry>(skip: 1, take: 1, orderExpression: e => e.DatabaseKey);

        var found = await sut.FindOneAsync(7);
        var ids = await sut.FindAllIdsAsync(options);
        var page = await sut.FindAllIdsPagedAsync(pageOptions);

        found.IsSuccess.ShouldBeTrue(found.ToString());
        found.Value.Id.ShouldBe(7);
        ids.IsSuccess.ShouldBeTrue(ids.ToString());
        ids.Value.ShouldBe([7, 9]);
        page.IsSuccess.ShouldBeTrue(page.ToString());
        page.Value.ShouldBe([9]);
        page.TotalCount.ShouldBe(2);
        page.CurrentPage.ShouldBe(2);
    }

    /// <summary>Verifies insert async duplicate id preserves existing row.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~InsertAsync_DuplicateId_PreservesExistingRow</code></example>
    [Fact]
    public async Task InsertAsync_DuplicateId_PreservesExistingRow()
    {
        await using var database = await CreateDatabaseAsync();
        await using var context = new LedgerContext(database);
        var sut = CreateContext(context);
        var result = await new LedgerEntry { Id = 1, Name = "duplicate" }.InsertAsync(sut);

        result.HasError<ConflictError>().ShouldBeTrue();
        await using var verification = new LedgerContext(database);
        (await verification.Entries.SingleAsync()).Name.ShouldBe("original");
    }

    /// <summary>Verifies update async missing id does not insert.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~UpdateAsync_MissingId_DoesNotInsert</code></example>
    [Theory]
    [InlineData(0)]
    [InlineData(42)]
    public async Task UpdateAsync_MissingId_DoesNotInsert(int id)
    {
        await using var database = await CreateDatabaseAsync();
        await using var context = new LedgerContext(database);
        var result = await new LedgerEntry { Id = id, Name = "missing" }.UpdateAsync(CreateContext(context));

        result.HasError<NotFoundError>().ShouldBeTrue();
        await using var verification = new LedgerContext(database);
        (await verification.Entries.CountAsync()).ShouldBe(1);
    }

    /// <summary>Verifies commit transaction async no owned transaction does not flush pending insert.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~CommitTransactionAsync_NoOwnedTransaction_DoesNotFlushPendingInsert</code></example>
    [Fact]
    public async Task CommitTransactionAsync_NoOwnedTransaction_DoesNotFlushPendingInsert()
    {
        await using var database = await CreateDatabaseAsync();
        await using var context = new LedgerContext(database);
        var pending = context.Entries.Add(new LedgerEntry { Name = "pending" });
        var result = await CreateContext(context).Provider.CommitTransactionAsync();

        result.IsFailure.ShouldBeTrue();
        pending.State.ShouldBe(EntityState.Added);
        await using var verification = new LedgerContext(database);
        (await verification.Entries.CountAsync()).ShouldBe(1);
    }

    /// <summary>Verifies commit transaction async different provider instance cannot commit.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~CommitTransactionAsync_DifferentProviderInstance_CannotCommit</code></example>
    [Fact]
    public async Task CommitTransactionAsync_DifferentProviderInstance_CannotCommit()
    {
        await using var database = await CreateDatabaseAsync();
        await using var context = new LedgerContext(database);
        var owner = CreateContext(context).Provider;
        var other = CreateContext(context).Provider;
        (await owner.BeginTransactionAsync()).IsSuccess.ShouldBeTrue();
        context.Entries.Add(new LedgerEntry { Name = "pending" });

        (await other.CommitTransactionAsync()).IsFailure.ShouldBeTrue();
        (await owner.RollbackAsync()).IsSuccess.ShouldBeTrue();
        await using var verification = new LedgerContext(database);
        (await verification.Entries.CountAsync()).ShouldBe(1);
    }

    /// <summary>Verifies insert async after callback veto leaves context reusable.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~InsertAsync_AfterCallbackVeto_LeavesContextReusable</code></example>
    [Fact]
    public async Task InsertAsync_AfterCallbackVeto_LeavesContextReusable()
    {
        await using var database = await CreateDatabaseAsync();
        await using var context = new LedgerContext(database);
        var sut = CreateContext(context);
        var unrelated = context.Entries.Add(new LedgerEntry { Name = "caller-owned" });
        var rejected = new LedgerEntry { Name = "rejected", Veto = true };

        (await rejected.InsertAsync(sut)).HasError<ValidationError>().ShouldBeTrue();
        rejected.Id.ShouldBe(0);
        context.Entry(rejected).State.ShouldBe(EntityState.Detached);
        unrelated.State.ShouldBe(EntityState.Added);
        (await new LedgerEntry { Name = "accepted" }.InsertAsync(sut)).IsSuccess.ShouldBeTrue();
        await using var verification = new LedgerContext(database);
        (await verification.Entries.Select(row => row.Name).OrderBy(name => name).ToArrayAsync())
            .ShouldBe(["accepted", "caller-owned", "original"]);
    }

    /// <summary>Verifies delete async after callback veto preserves row.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~DeleteAsync_AfterCallbackVeto_PreservesRow</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeleteAsync_AfterCallbackVeto_PreservesRow(bool byId)
    {
        await using var database = await CreateDatabaseAsync();
        await using var context = new LedgerContext(database);
        var provider = new EntityFrameworkActiveEntityProvider<LedgerEntry, int, LedgerContext>(context);
        var callbacks = new ActiveEntityCallbackOptions<LedgerEntry, int>
        {
            AfterDeleteAsync = (_, _) => Task.FromResult(Result.Failure(new ValidationError("Rejected")))
        };

        if (byId)
        {
            (await provider.DeleteAsync(1, callbacks)).HasError<ValidationError>().ShouldBeTrue();
        }
        else
        {
            (await provider.DeleteAsync(await context.Entries.SingleAsync(), callbacks))
                .HasError<ValidationError>().ShouldBeTrue();
        }

        await using var verification = new LedgerContext(database);
        (await verification.Entries.SingleAsync()).Name.ShouldBe("original");
    }

    /// <summary>Verifies exists async malformed id preserves provider failure.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ExistsAsync_MalformedId_PreservesProviderFailure</code></example>
    [Fact]
    public async Task ExistsAsync_MalformedId_PreservesProviderFailure()
    {
        await using var database = await CreateDatabaseAsync();
        await using var context = new LedgerContext(database);
        var sut = CreateContext(context);

        (await LedgerEntry.ExistsAsync(sut, "invalid-integer")).IsFailure.ShouldBeTrue();
        (await LedgerEntry.ExistsAsync(sut, 52)).Value.ShouldBeFalse();
    }

    /// <summary>Verifies that each EF ActiveEntity operation taking an ID reports null input before querying.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~FindExistsAndDelete_NullId_ReturnsInvalidInputErrorWithoutQuerying</code></example>
    [Fact]
    public async Task FindExistsAndDelete_NullId_ReturnsInvalidInputErrorWithoutQuerying()
    {
        await using var database = await CreateDatabaseAsync();
        var commands = new RecordCommands();
        await using var context = new LedgerContext(database, commands);
        var sut = new EntityFrameworkActiveEntityProvider<LedgerEntry, int, LedgerContext>(context);

        IResult[] results = [await sut.FindOneAsync(id: null), await sut.ExistsAsync(id: null), await sut.DeleteAsync(id: null)];

        foreach (var result in results)
        {
            result.IsFailure.ShouldBeTrue();
            result.Messages.ShouldContain("Id cannot be null.");
            var error = result.Errors.ShouldHaveSingleItem().ShouldBeOfType<InvalidInputError>();
            error.FieldName.ShouldBe("id");
            error.Message.ShouldBe("Id cannot be null.");
        }

        commands.Shapes.ShouldBeEmpty();
    }

    /// <summary>Verifies delete async soft delete marker retains row and audit.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~DeleteAsync_SoftDeleteMarker_RetainsRowAndAudit</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeleteAsync_SoftDeleteMarker_RetainsRowAndAudit(bool byId)
    {
        await using var database = await CreateDatabaseAsync();
        await using var context = new LedgerContext(database);
        var sut = new ActiveEntityContext<AuditEntry, int>(
            new EntityFrameworkActiveEntityProvider<AuditEntry, int, LedgerContext>(context),
            [new ActiveEntityAuditStateBehavior<AuditEntry>(new() { AuditUserIdentity = "operator" })]);
        var entry = await context.Audited.SingleAsync();
        var result = byId ? await AuditEntry.DeleteAsync(sut, entry.Id) : await entry.DeleteAsync(sut);

        result.IsSuccess.ShouldBeTrue(result.ToString());
        (await AuditEntry.ExistsAsync(sut, entry.Id)).Value.ShouldBeFalse();
        await using var verification = new LedgerContext(database);
        var persisted = await verification.Audited.IgnoreQueryFilters().SingleAsync();
        persisted.Deleted.ShouldBe(true);
        persisted.AuditState.DeletedBy.ShouldBe("operator");
        persisted.AuditState.CreatedBy.ShouldBe("creator");
    }

    /// <summary>Verifies update async different tracked instance returns conflict.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~UpdateAsync_DifferentTrackedInstance_ReturnsConflict</code></example>
    [Fact]
    public async Task UpdateAsync_DifferentTrackedInstance_ReturnsConflict()
    {
        await using var database = await CreateDatabaseAsync();
        await using var context = new LedgerContext(database);
        var tracked = await context.Entries.SingleAsync();
        var result = await new LedgerEntry { Id = tracked.Id, Name = "detached" }.UpdateAsync(CreateContext(context));

        result.HasError<ConflictError>().ShouldBeTrue();
        await using var verification = new LedgerContext(database);
        (await verification.Entries.SingleAsync()).Name.ShouldBe("original");
    }

    /// <summary>Verifies that outbox options do not change the entity commit boundary.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~InsertAsync_WithOutbox_CommitsEntityAndEventTogether</code></example>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task InsertAsync_WithOutbox_CommitsEntityAndEventTogether(bool before, bool autoSave)
    {
        await using var database = await CreateDatabaseAsync();
        var fault = new RejectSave();
        await using var context = new LedgerContext(database, fault);
        var queue = Substitute.For<IOutboxDomainEventQueue>();
        var behavior = new ActiveEntityDomainEventOutboxPublishingBehavior<LedgerEntry, int, LedgerContext>(context,
            eventQueue: queue, outboxOptions: new() { AutoSave = autoSave, ProcessingMode = OutboxDomainEventProcessMode.Immediate },
            options: new() { PublishBefore = before });
        var provider = new EntityFrameworkActiveEntityProvider<LedgerEntry, int, LedgerContext>(context);
        var sut = new ActiveEntityContext<LedgerEntry, int>(provider, [behavior]);
        var entry = new LedgerEntry { Name = "outbox", Veto = true };
        var domainEvent = new LedgerRecorded();
        entry.RegisterDomainEvent(domainEvent);

        (await entry.InsertAsync(sut)).HasError<ValidationError>().ShouldBeTrue();
        entry.HasDomainEvents().ShouldBeTrue();
        queue.DidNotReceive().Enqueue(Arg.Any<string>());
        await using (var verification = new LedgerContext(database))
        {
            (await verification.Entries.CountAsync()).ShouldBe(1);
            (await verification.OutboxDomainEvents.CountAsync()).ShouldBe(0);
        }

        entry.Veto = false;
        fault.Reject = true;
        (await entry.InsertAsync(sut)).HasError<ExceptionError>().ShouldBeTrue();
        entry.HasDomainEvents().ShouldBeTrue();
        entry.Id.ShouldBe(0);
        queue.DidNotReceive().Enqueue(Arg.Any<string>());
        await using (var verification = new LedgerContext(database))
        {
            (await verification.Entries.CountAsync()).ShouldBe(1);
            (await verification.OutboxDomainEvents.CountAsync()).ShouldBe(0);
        }

        fault.Reject = false;
        (await provider.BeginTransactionAsync()).IsSuccess.ShouldBeTrue();
        (await entry.InsertAsync(sut)).IsSuccess.ShouldBeTrue();
        queue.DidNotReceive().Enqueue(Arg.Any<string>());
        (await provider.RollbackAsync()).IsSuccess.ShouldBeTrue();
        entry.Id.ShouldBe(0);
        entry.HasDomainEvents().ShouldBeTrue();

        (await entry.InsertAsync(sut)).IsSuccess.ShouldBeTrue();
        entry.RegisterDomainEvent(domainEvent);
        (await entry.UpdateAsync(sut)).IsSuccess.ShouldBeTrue();
        queue.Received(1).Enqueue(domainEvent.EventId.ToString());
        entry.HasDomainEvents().ShouldBeFalse();
        await using var persisted = new LedgerContext(database);
        (await persisted.Entries.CountAsync()).ShouldBe(2);
        (await persisted.OutboxDomainEvents.SingleAsync()).EventId.ShouldBe(domainEvent.EventId.ToString());
    }

    /// <summary>Verifies that a queue failure after commit preserves the durable entity and event.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~InsertAsync_QueueNotificationFails_ReportsCommittedWrite</code></example>
    [Fact]
    public async Task InsertAsync_QueueNotificationFails_ReportsCommittedWrite()
    {
        await using var database = await CreateDatabaseAsync();
        await using var context = new LedgerContext(database);
        var queue = Substitute.For<IOutboxDomainEventQueue>();
        queue.When(value => value.Enqueue(Arg.Any<string>())).Do(_ => throw new InvalidOperationException("Queue unavailable."));
        var behavior = new ActiveEntityDomainEventOutboxPublishingBehavior<LedgerEntry, int, LedgerContext>(context,
            eventQueue: queue, outboxOptions: new() { ProcessingMode = OutboxDomainEventProcessMode.Immediate });
        var provider = new EntityFrameworkActiveEntityProvider<LedgerEntry, int, LedgerContext>(context);
        var sut = new ActiveEntityContext<LedgerEntry, int>(provider, [behavior]);
        var entry = new LedgerEntry { Name = "queue-failure" };
        var domainEvent = new LedgerRecorded();
        entry.RegisterDomainEvent(domainEvent);

        var outcome = await entry.InsertAsync(sut);

        outcome.HasError<ActiveEntityPostCommitError>().ShouldBeTrue();
        outcome.HasError<ActiveEntityCommitOutcomeUnknownError>().ShouldBeFalse();
        entry.HasDomainEvents().ShouldBeFalse();
        await using var verification = new LedgerContext(database);
        (await verification.Entries.AnyAsync(row => row.Id == entry.Id)).ShouldBeTrue();
        (await verification.OutboxDomainEvents.SingleAsync()).EventId.ShouldBe(domainEvent.EventId.ToString());
    }

    /// <summary>Verifies that failed serialization leaves both the stored entity and outbox unchanged.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~InsertAsync_EventSerializationFails_RetainsPendingEvent</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InsertAsync_EventSerializationFails_RetainsPendingEvent(bool before)
    {
        await using var database = await CreateDatabaseAsync();
        await using var context = new LedgerContext(database);
        var behavior = new ActiveEntityDomainEventOutboxPublishingBehavior<LedgerEntry, int, LedgerContext>(context,
            options: new() { PublishBefore = before });
        var provider = new EntityFrameworkActiveEntityProvider<LedgerEntry, int, LedgerContext>(context);
        var sut = new ActiveEntityContext<LedgerEntry, int>(provider, [behavior]);
        var entry = new LedgerEntry { Name = "cannot serialize" };
        entry.RegisterDomainEvent(new InvalidLedgerEvent());

        (await entry.InsertAsync(sut)).IsFailure.ShouldBeTrue();
        entry.HasDomainEvents().ShouldBeTrue();
        entry.Id.ShouldBe(0);
        await using var verification = new LedgerContext(database);
        (await verification.Entries.CountAsync()).ShouldBe(1);
        (await verification.OutboxDomainEvents.CountAsync()).ShouldBe(0);
    }

    /// <summary>Verifies that a rollback fault keeps the original validation failure and reports cleanup errors.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~WithTransactionAsync_RollbackFailure_PreservesValidationFailure</code></example>
    [Fact]
    public async Task WithTransactionAsync_RollbackFailure_PreservesValidationFailure()
    {
        await using var database = await CreateDatabaseAsync();
        await using var context = new LedgerContext(database, new RejectRollbackAcknowledgement());
        var sut = CreateContext(context);

        var result = await LedgerEntry.WithTransactionAsync<int>(sut, async scoped =>
        {
            (await new LedgerEntry { Name = "rejected" }.InsertAsync(scoped)).IsSuccess.ShouldBeTrue();
            return Result<int>.Failure(new ValidationError("Rejected work."));
        });

        result.HasError<ValidationError>().ShouldBeTrue();
        result.HasError<ExceptionError>().ShouldBeTrue();
        EntityFrameworkActiveEntityTransaction.RequiresDisposal(context).ShouldBeTrue();
        await using var verification = new LedgerContext(database);
        (await verification.Entries.AnyAsync(row => row.Name == "rejected")).ShouldBeFalse();
    }

    /// <summary>Verifies that cancellation before commit restores a generated identity.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~CommitTransactionAsync_Cancelled_RollsBackWrite</code></example>
    [Fact]
    public async Task CommitTransactionAsync_Cancelled_RollsBackWrite()
    {
        await using var database = await CreateDatabaseAsync();
        await using var context = new LedgerContext(database);
        var sut = CreateContext(context);
        var entity = new LedgerEntry { Name = "canceled" };
        (await sut.Provider.BeginTransactionAsync()).IsSuccess.ShouldBeTrue();
        (await entity.InsertAsync(sut)).IsSuccess.ShouldBeTrue();

        (await sut.Provider.CommitTransactionAsync(new CancellationToken(true))).IsFailure.ShouldBeTrue();

        entity.Id.ShouldBe(0);
        await using var verification = new LedgerContext(database);
        (await verification.Entries.CountAsync()).ShouldBe(1);
    }

    /// <summary>Verifies that store failures leave unrelated pending work and the caller's ID intact.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~InsertAsync_SaveFailure_DoesNotLeakIntoNextSave</code></example>
    [Fact]
    public async Task InsertAsync_SaveFailure_DoesNotLeakIntoNextSave()
    {
        await using var database = await CreateDatabaseAsync();
        var fault = new RejectSave();
        await using var context = new LedgerContext(database, fault);
        var sut = CreateContext(context);
        var pending = context.Entries.Add(new LedgerEntry { Name = "pending" });
        var rejected = new LedgerEntry { Name = "rejected" };
        fault.Reject = true;

        (await rejected.InsertAsync(sut)).IsFailure.ShouldBeTrue();
        rejected.Id.ShouldBe(0);
        pending.State.ShouldBe(EntityState.Added);

        fault.Reject = false;
        (await new LedgerEntry { Name = "accepted" }.InsertAsync(sut)).IsSuccess.ShouldBeTrue();
        await using var verification = new LedgerContext(database);
        (await verification.Entries.Select(row => row.Name).OrderBy(name => name).ToArrayAsync())
            .ShouldBe(["accepted", "original", "pending"]);
    }

    /// <summary>Verifies that a failure reported after native commit produces an uncertain outcome.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~CommitTransactionAsync_FaultAfterCommit_ReportsUnknownOutcome</code></example>
    [Fact]
    public async Task CommitTransactionAsync_FaultAfterCommit_ReportsUnknownOutcome()
    {
        await using var database = await CreateDatabaseAsync();
        await using var context = new LedgerContext(database, new RejectCommitAcknowledgement());
        var sut = CreateContext(context);
        var invocations = 0;
        var outcome = await LedgerEntry.WithTransactionAsync<LedgerEntry>(sut, scoped =>
        {
            invocations++;
            return new LedgerEntry { Name = "committed" }.InsertAsync(scoped);
        });
        outcome.HasError<ActiveEntityCommitOutcomeUnknownError>().ShouldBeTrue();
        invocations.ShouldBe(1);
        (await new LedgerEntry { Name = "retry" }.InsertAsync(CreateContext(context))).IsFailure.ShouldBeTrue();

        await using var verification = new LedgerContext(database);
        (await verification.Entries.CountAsync(row => row.Name == "committed")).ShouldBe(1);
    }

    /// <summary>Protects the mapped primary key when its name is supplied through an EF property selector.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~UpdateSetAsync_AliasedKey_RejectsPropertyAssignment</code></example>
    [Fact]
    public async Task UpdateSetAsync_AliasedKey_RejectsPropertyAssignment()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var database = new AliasedKeyContext(connection);
        await database.Database.EnsureCreatedAsync();
        database.Add(new AliasedKeyEntry { Id = 7 });
        await database.SaveChangesAsync();
        var sut = new EntityFrameworkActiveEntityProvider<AliasedKeyEntry, int, AliasedKeyContext>(database);
        var keyName = nameof(AliasedKeyEntry.DatabaseKey);

        var result = await sut.UpdateSetAsync(new Specification<AliasedKeyEntry>(e => e.DatabaseKey == 7),
            set => set.Set(e => EF.Property<int>(e, keyName), 9));

        result.HasError<InvalidInputError>().ShouldBeTrue(result.ToString());
        (await database.Set<AliasedKeyEntry>().Select(e => e.DatabaseKey).ToArrayAsync()).ShouldBe([7]);
    }

    /// <summary>Verifies that a callback can read but cannot flush or complete an active EF row write.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~InsertAsync_CallbackVeto_RejectsReentrantWrites</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InsertAsync_CallbackVeto_RejectsReentrantWrites(bool explicitTransaction)
    {
        await using var database = await CreateDatabaseAsync();
        await using var context = new LedgerContext(database);
        var sut = CreateContext(context).Provider;
        var anotherProvider = CreateContext(context).Provider;
        if (explicitTransaction)
        {
            (await sut.BeginTransactionAsync()).IsSuccess.ShouldBeTrue();
        }

        var entry = new LedgerEntry { Name = "vetoed" };
        var rejected = await sut.InsertAsync(entry, new ActiveEntityCallbackOptions<LedgerEntry, int>
        {
            AfterInsertAsync = async (provider, ct) =>
            {
                (await provider.CountAsync(ct)).Value.ShouldBe(1);
                (await provider.InsertAsync(new LedgerEntry { Name = "nested" }, cancellationToken: ct))
                    .HasError<InvalidOperationError>().ShouldBeTrue();
                (await anotherProvider.DeleteSetAsync(new Specification<LedgerEntry>(_ => true), cancellationToken: ct))
                    .HasError<InvalidOperationError>().ShouldBeTrue();
                (await provider.CommitTransactionAsync(ct)).HasError<InvalidOperationError>().ShouldBeTrue();
                (await provider.RollbackAsync(ct)).HasError<InvalidOperationError>().ShouldBeTrue();
                return Result.Failure(new ValidationError("Rejected after checking the related row."));
            }
        });

        rejected.HasError<ValidationError>().ShouldBeTrue();
        entry.Id.ShouldBe(0);
        (await sut.InsertAsync(new LedgerEntry { Name = "accepted" })).IsSuccess.ShouldBeTrue();
        if (explicitTransaction)
        {
            (await sut.CommitTransactionAsync()).IsSuccess.ShouldBeTrue();
        }

        await using var verification = new LedgerContext(database);
        (await verification.Entries.Select(row => row.Name).OrderBy(name => name).ToArrayAsync())
            .ShouldBe(["accepted", "original"]);
    }

    /// <summary>Verifies that a known pre-commit failure undoes the staged insert.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~WithTransactionAsync_SaveFaultBeforeCommit_RollsBack</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithTransactionAsync_SaveFaultBeforeCommit_RollsBack(bool transient)
    {
        await using var database = await CreateDatabaseAsync();
        var fault = new RejectSave
        {
            Failure = transient ? new TimeoutException("Injected storage timeout.") : new InvalidOperationException("Injected save failure.")
        };
        await using var context = new LedgerContext(database, fault);
        var sut = CreateContext(context);
        var entry = new LedgerEntry { Name = "staged" };
        var invocations = 0;

        var outcome = await LedgerEntry.WithTransactionAsync(sut, async scoped =>
        {
            invocations++;
            var inserted = await entry.InsertAsync(scoped);
            inserted.IsSuccess.ShouldBeTrue(inserted.ToString());
            fault.Reject = true;
            return Result.Success();
        });

        outcome.HasError<ExceptionError>().ShouldBeTrue();
        outcome.HasError<ActiveEntityCommitOutcomeUnknownError>().ShouldBeFalse();
        invocations.ShouldBe(1);
        entry.Id.ShouldBe(0);
        context.Database.CurrentTransaction.ShouldBeNull();
        await using var verification = new LedgerContext(database);
        (await verification.Entries.AnyAsync(row => row.Name == "staged")).ShouldBeFalse();
    }

    /// <summary>Measures command and change-detection work for an ordinary tracked scalar update.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~TrackedUpdate_CommandAndChangeDetectionCounts</code></example>
    [Theory]
    [InlineData(0)]
    [InlineData(1000)]
    public async Task TrackedUpdate_CommandAndChangeDetectionCounts(int unrelatedEntries)
    {
        await using var database = await CreateDatabaseAsync();
        var commands = new RecordCommands();
        await using var context = new LedgerContext(database, commands);
        var sut = CreateContext(context);
        var entry = await context.Entries.SingleAsync(row => row.Id == 1);
        for (var index = 0; index < unrelatedEntries; index++)
        {
            context.Attach(new LedgerEntry { Id = index + 10, Name = "unrelated" });
        }

        var detectionPasses = 0;
        context.ChangeTracker.DetectingAllChanges += (_, _) => detectionPasses++;
        commands.Shapes.Clear();
        entry.Name = "changed";
        var changed = await entry.UpdateAsync(sut);

        changed.IsSuccess.ShouldBeTrue(changed.ToString());
        commands.Shapes.Count(command => command.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)).ShouldBe(1);
        commands.Shapes.Count(command => command.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)).ShouldBe(1);
        detectionPasses.ShouldBe(1);
        output.WriteLine($"Tracked unrelated entities={unrelatedEntries}, SQL commands={commands.Shapes.Count}, full detection passes={detectionPasses}");
        await using var verification = new LedgerContext(database);
        (await verification.Entries.SingleAsync()).Name.ShouldBe("changed");
    }

    /// <summary>Verifies that scalar rollback preserves an unrelated pending change in the same context.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~TrackedUpdate_Veto_PreservesUndetectedPendingChange</code></example>
    [Fact]
    public async Task TrackedUpdate_Veto_PreservesUndetectedPendingChange()
    {
        await using var database = await CreateDatabaseAsync();
        await using var context = new LedgerContext(database);
        context.Entries.Add(new LedgerEntry { Id = 2, Name = "unrelated" });
        await context.SaveChangesAsync();
        var original = await context.Entries.SingleAsync(row => row.Id == 1);
        var unrelated = await context.Entries.SingleAsync(row => row.Id == 2);
        var provider = CreateContext(context).Provider;
        unrelated.Name = "pending";
        original.Name = "rejected";

        var result = await provider.UpdateAsync(original, new ActiveEntityCallbackOptions<LedgerEntry, int>
        {
            AfterUpdateAsync = (_, _) => Task.FromResult(Result.Failure(new ValidationError("Rejected update.")))
        });

        result.HasError<ValidationError>().ShouldBeTrue();
        await context.SaveChangesAsync();
        await using var verification = new LedgerContext(database);
        (await verification.Entries.OrderBy(row => row.Id).Select(row => row.Name).ToArrayAsync())
            .ShouldBe(["original", "pending"]);
    }

    /// <summary>Verifies that detached updates retain creation metadata and use the update actor.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~WriteAsync_DetachedAuditedUpdate_PreservesCreator</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WriteAsync_DetachedAuditedUpdate_PreservesCreator(bool upsert)
    {
        await using var database = await CreateDatabaseAsync();
        await using var context = new LedgerContext(database);
        var sut = new ActiveEntityContext<AuditEntry, int>(
            new EntityFrameworkActiveEntityProvider<AuditEntry, int, LedgerContext>(context),
            [new ActiveEntityAuditStateBehavior<AuditEntry>(new() { AuditUserIdentity = "editor" })]);
        var detached = new AuditEntry { Id = 1 };

        IResult result = upsert ? await detached.UpsertAsync(sut) : await detached.UpdateAsync(sut);

        result.IsSuccess.ShouldBeTrue(result.ToString());
        await using var verification = new LedgerContext(database);
        var stored = await verification.Audited.SingleAsync();
        stored.AuditState.CreatedBy.ShouldBe("creator");
        stored.AuditState.UpdatedBy.ShouldBe("editor");
    }

    private sealed class RejectSave : SaveChangesInterceptor
    {
        public bool Reject { get; set; }

        public Exception Failure { get; set; } = new InvalidOperationException("Injected save failure.");

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            this.Reject ? throw this.Failure : ValueTask.FromResult(result);
    }

    private sealed class RejectCommitAcknowledgement : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default) =>
            Task.FromException(new InvalidOperationException("Injected failure after the database committed."));
    }

    private sealed class RejectRollbackAcknowledgement : DbTransactionInterceptor
    {
        public override Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default) =>
            Task.FromException(new InvalidOperationException("Injected failure after the database rolled back."));
    }

    private sealed class RecordCommands : DbCommandInterceptor
    {
        public List<string> Shapes { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            this.Shapes.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private static ActiveEntityContext<LedgerEntry, int> CreateContext(LedgerContext context) =>
        new(new EntityFrameworkActiveEntityProvider<LedgerEntry, int, LedgerContext>(context), []);

    private static async Task<SqliteConnection> CreateDatabaseAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var context = new LedgerContext(connection);
        await context.Database.EnsureCreatedAsync();
        context.Entries.Add(new LedgerEntry { Id = 1, Name = "original" });
        var audited = new AuditEntry { Id = 1 };
        audited.AuditState.SetCreated("creator");
        context.Audited.Add(audited);
        await context.SaveChangesAsync();
        return connection;
    }

    /// <summary>Represents a recorded ledger entry.</summary>
    /// <example><code>var domainEvent = new LedgerRecorded();</code></example>
    public sealed class LedgerRecorded : DomainEventBase;

    /// <summary>Provides an event whose payload fails serialization.</summary>
    /// <example><code>entry.RegisterDomainEvent(new InvalidLedgerEvent());</code></example>
    public sealed class InvalidLedgerEvent : DomainEventBase
    {
        /// <summary>Throws while the serializer reads the payload.</summary>
        /// <example><code>var result = await entry.InsertAsync(context);</code></example>
        public string Payload => throw new InvalidOperationException("The fixture payload cannot be serialized.");
    }

    /// <summary>A ledger entry used to verify persisted state after a write.</summary>
    /// <example><code>var entry = new LedgerEntry { Name = "entry" };</code></example>
    public class LedgerEntry : ActiveEntity<LedgerEntry, int>
    {
        /// <summary>Gets or sets the ledger entry name.</summary>
        /// <example><code>entry.Name = "entry";</code></example>
        public string Name { get; set; }

        /// <summary>Gets or sets whether the insert callback rejects the write.</summary>
        /// <example><code>entry.Veto = true;</code></example>
        public bool Veto { get; set; }

        /// <inheritdoc />
        protected override Task<Result> OnAfterInsertAsync(IActiveEntityEntityProvider<LedgerEntry, int> provider, CancellationToken ct) =>
            Task.FromResult(this.Veto ? Result.Failure(new ValidationError("Rejected")) : Result.Success());
    }

    /// <summary>An entry with persisted audit state and soft deletion.</summary>
    /// <example><code>var entry = new AuditEntry();</code></example>
    public class AuditEntry : ActiveEntity<AuditEntry, int>, IAuditable, ISoftDeletable
    {
        /// <inheritdoc />
        public AuditState AuditState { get; set; } = new();

        /// <inheritdoc />
        public bool? Deleted { get; private set; }

        /// <inheritdoc />
        public void SetDeleted(bool value = true) => this.Deleted = value;
    }

    /// <summary>Represents an entity whose domain identifier has a persistence alias.</summary>
    /// <example><code>var entry = new AliasedKeyEntry { Id = 7 };</code></example>
    public class AliasedKeyEntry : ActiveEntity<AliasedKeyEntry, int>
    {
        /// <summary>Gets or sets the identifier through the mapped key property.</summary>
        /// <example><code>entry.DatabaseKey = 7;</code></example>
        public int DatabaseKey
        {
            get => this.Id;
            set => this.Id = value;
        }
    }

    /// <summary>Maps the key through an alias and ignores the domain's Id property.</summary>
    /// <example><code>await using var context = new AliasedKeyContext(connection);</code></example>
    public class AliasedKeyContext(SqliteConnection connection)
        : DbContext(new DbContextOptionsBuilder<AliasedKeyContext>().UseSqlite(connection).Options)
    {
        /// <inheritdoc />
        protected override void OnModelCreating(ModelBuilder builder) =>
            builder.Entity<AliasedKeyEntry>().Ignore(e => e.DomainEvents).Ignore(e => e.Id).HasKey(e => e.DatabaseKey);
    }

    /// <summary>Maps the ledger and outbox to a shared SQLite database.</summary>
    /// <example><code>await using var context = new LedgerContext(connection);</code></example>
    public class LedgerContext(SqliteConnection connection, params IInterceptor[] interceptors)
        : DbContext(new DbContextOptionsBuilder<LedgerContext>().UseSqlite(connection).AddInterceptors(interceptors).Options),
        IOutboxDomainEventContext
    {
        /// <inheritdoc />
        public DbSet<OutboxDomainEvent> OutboxDomainEvents { get; set; }

        /// <summary>Gets the ledger used for hard writes.</summary>
        /// <example><code>var entry = await context.Entries.SingleAsync();</code></example>
        public DbSet<LedgerEntry> Entries => this.Set<LedgerEntry>();
        /// <summary>Gets the ledger used to test audited writes.</summary>
        /// <example><code>var entry = await context.Audited.SingleAsync();</code></example>
        public DbSet<AuditEntry> Audited => this.Set<AuditEntry>();

        /// <inheritdoc />
        protected override void OnModelCreating(ModelBuilder builder)
        {
            builder.Entity<OutboxDomainEvent>().Ignore(entry => entry.Properties);
            builder.Entity<LedgerEntry>().Ignore(entry => entry.DomainEvents);
            builder.Entity<AuditEntry>().Ignore(entry => entry.DomainEvents);
            builder.Entity<AuditEntry>().OwnsOne(entry => entry.AuditState, audit =>
            {
                audit.Ignore(state => state.UpdatedReasons);
                audit.Ignore(state => state.DeactivatedReasons);
            });
            builder.Entity<AuditEntry>().HasQueryFilter(entry => entry.Deleted != true);
        }
    }
}
