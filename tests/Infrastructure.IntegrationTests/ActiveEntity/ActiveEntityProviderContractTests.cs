// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.ActiveEntity;

using System.Data.Common;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Repositories;
using BridgingIT.DevKit.Infrastructure.EntityFramework;
using BridgingIT.DevKit.Infrastructure.EntityFramework.Repositories;
using BridgingIT.DevKit.Infrastructure.IntegrationTests.LiteDB.ActiveEntity;
using BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.DomainModel;
using BridgingIT.DevKit.Infrastructure.LiteDb;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>Runs the same public ActiveEntity persistence contract against every supported database.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ActiveEntityProviderContractTests</code></example>
[IntegrationTest("Infrastructure")]
public abstract class ActiveEntityProviderContractTests(string provider, DomainModelPersistenceFixture fixture = null)
{
    private const string InMemory = "InMemory";

    /// <summary>Checks persisted writes, missing keys, and ordered projections.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Writes_ExplicitIntent_PreservesStoredState</code></example>
    [Fact]
    public async Task Writes_ExplicitIntent_PreservesStoredState()
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        await using var writer = database.Open();
        var sut = writer.Get<ContractEntry, Guid>();
        var first = new ContractEntry { Id = Guid.NewGuid(), Amount = 2 };
        var second = new ContractEntry { Id = Guid.NewGuid(), Amount = 1 };
        (await first.InsertAsync(sut)).IsSuccess.ShouldBeTrue();
        (await second.UpsertAsync(sut)).Value.action.ShouldBe(RepositoryActionResult.Inserted);
        second.Amount = 3;
        (await second.UpsertAsync(sut)).Value.action.ShouldBe(RepositoryActionResult.Updated);

        (await new ContractEntry { Id = first.Id, Amount = 100 }.InsertAsync(sut)).HasError<ConflictError>().ShouldBeTrue();
        (await new ContractEntry { Id = Guid.NewGuid() }.UpdateAsync(sut)).HasError<NotFoundError>().ShouldBeTrue();
        (await ContractEntry.ExistsAsync(sut, Guid.NewGuid())).Value.ShouldBeFalse();
        (await ContractEntry.ExistsAsync(sut, "invalid-guid")).IsFailure.ShouldBeTrue();
        (await ContractEntry.ExistsAsync(sut, first.Id.ToString())).Value.ShouldBeTrue();
        (await ContractEntry.FindOneAsync(sut, first.Id.ToString())).Value.Id.ShouldBe(first.Id);

        await using var reader = database.Open();
        var read = reader.Get<ContractEntry, Guid>();
        var page = await read.Provider.ProjectAllPagedAsync(entry => entry.Amount,
            new FindOptions<ContractEntry>(take: 1, orderExpression: entry => entry.Amount));
        page.IsSuccess.ShouldBeTrue(page.ToString());
        page.Value.ShouldBe([2]);
        page.TotalCount.ShouldBe(2);
    }

    /// <summary>Qualifies overlapping insert and upsert attempts against one assigned key.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~AssignedKeyRace_RetainsWinningWriteAndVersion</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AssignedKeyRace_RetainsWinningWriteAndVersion(bool upsert)
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var id = Guid.NewGuid();
        var arrival = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = 0;
        var attempts = await Task.WhenAll(WriteAsync(10), WriteAsync(20));

        var winner = attempts.Where(attempt => attempt.Outcome.IsSuccess).ShouldHaveSingleItem();
        winner.Outcome.Value.ShouldBe(RepositoryActionResult.Inserted);
        var loser = attempts.Where(attempt => attempt.Outcome.IsFailure).ShouldHaveSingleItem();
        (loser.Outcome.HasError<ConflictError>() || (upsert && loser.Outcome.HasError<ConcurrencyError>()))
            .ShouldBeTrue(loser.Outcome.ToString());
        loser.Entity.Id.ShouldBe(id);
        loser.Entity.ConcurrencyVersion.ShouldBe(Guid.Empty);

        await using var reader = database.Open();
        var sut = reader.Get<ContractEntry, Guid>();
        var stored = await ContractEntry.FindOneAsync(sut, id);
        stored.IsSuccess.ShouldBeTrue(stored.ToString());
        stored.Value.Amount.ShouldBe(winner.Entity.Amount);
        stored.Value.ConcurrencyVersion.ShouldBe(winner.Entity.ConcurrencyVersion);
        stored.Value.ConcurrencyVersion.ShouldNotBe(Guid.Empty);
        (await sut.Provider.CountAsync()).Value.ShouldBe(1);

        async Task WaitForBothAsync()
        {
            if (Interlocked.Increment(ref ready) == 2)
            {
                arrival.TrySetResult();
            }

            await arrival.Task.WaitAsync(timeout.Token);
        }

        async Task<(ContractEntry Entity, Result<RepositoryActionResult> Outcome)> WriteAsync(int amount)
        {
            await using var scope = database.Open();
            var write = scope.Get<ContractEntry, Guid>().Provider;
            var entity = new ContractEntry { Id = id, Amount = amount };
            var callbacks = new ActiveEntityCallbackOptions<ContractEntry, Guid>();
            if (provider == "LiteDb")
            {
                // LiteDB serializes the whole write through one owner, including its callbacks.
                await WaitForBothAsync();
            }
            else
            {
                callbacks.BeforeInsertAsync = async (_, _) =>
                {
                    await WaitForBothAsync();
                    return Result.Success();
                };
            }

            if (upsert)
            {
                var result = await write.UpsertAsync(entity, callbacks, timeout.Token);
                return (entity, result.IsSuccess
                    ? Result<RepositoryActionResult>.Success(result.Value.action)
                    : Result<RepositoryActionResult>.Failure(result));
            }

            var inserted = await write.InsertAsync(entity, callbacks, timeout.Token);
            return (entity, inserted.IsSuccess
                ? Result<RepositoryActionResult>.Success(RepositoryActionResult.Inserted)
                : Result<RepositoryActionResult>.Failure(inserted));
        }
    }

    /// <summary>Checks that failed writes and reads produce useful diagnostics without exposing supplied values.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Diagnostics_FailedOperations_ReportTypeAndOutcome</code></example>
    [Fact]
    public async Task Diagnostics_FailedOperations_ReportTypeAndOutcome()
    {
        const string protectedValue = "private-fixture-value";
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        var logger = Substitute.For<ILogger>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var loggerFactory = Substitute.For<ILoggerFactory>();
        loggerFactory.CreateLogger(Arg.Any<string>()).Returns(logger);
        var logging = new ActiveEntityLoggingBehavior<ContractEntry>(loggerFactory);
        var id = Guid.NewGuid();

        await using var first = database.Open();
        var sut = first.Get<ContractEntry, Guid>(logging);
        var rejected = first.Get<ContractEntry, Guid>(logging, new RejectContractWrite(protectedValue));
        (await new ContractEntry().InsertAsync(rejected)).HasError<ValidationError>().ShouldBeTrue();
        (await new ContractEntry { Id = id, Amount = 10 }.InsertAsync(sut)).IsSuccess.ShouldBeTrue();
        var stale = (await ContractEntry.FindOneAsync(sut, id)).Value;
        await using (var second = database.Open())
        {
            var winner = second.Get<ContractEntry, Guid>();
            var current = (await ContractEntry.FindOneAsync(winner, id)).Value;
            current.Amount = 20;
            (await current.UpdateAsync(winner)).IsSuccess.ShouldBeTrue();
        }

        stale.Amount = 30;
        (await stale.UpdateAsync(sut)).HasError<ConcurrencyError>().ShouldBeTrue();
        (await ContractEntry.FindOneAsync(sut, protectedValue)).IsFailure.ShouldBeTrue();

        var messages = logger.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(call => call.GetArguments()[2].ToString()).ToArray();
        messages.ShouldContain(message => message.Contains("InsertAsync failed") && message.Contains(nameof(ValidationError)));
        messages.ShouldContain(message => message.Contains("UpdateAsync failed") && message.Contains(nameof(ConcurrencyError)));
        messages.ShouldContain(message => message.Contains("FindOneAsync failed"));
        messages.ShouldAllBe(message => message.Contains(nameof(ContractEntry)) && message.Contains(sut.Provider.GetType().Name));
        messages.ShouldAllBe(message => !message.Contains(protectedValue) && !message.Contains(id.ToString()));
    }

    /// <summary>Checks that rejected callbacks leave the database and subsequent writes intact.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Callbacks_Veto_KeepsStoredState</code></example>
    [Fact]
    public async Task Callbacks_Veto_KeepsStoredState()
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        await using var writer = database.Open();
        var sut = writer.Get<ContractEntry, Guid>().Provider;
        var rejected = new ContractEntry { Id = Guid.NewGuid() };
        var kept = new ContractEntry { Id = Guid.NewGuid() };

        var insert = await sut.InsertAsync(rejected, new()
        {
            AfterInsertAsync = (_, _) => Task.FromResult(Result.Failure(new ValidationError("Rejected insert")))
        });
        insert.HasError<ValidationError>().ShouldBeTrue();
        rejected.ConcurrencyVersion.ShouldBe(Guid.Empty);
        (await sut.InsertAsync(kept)).IsSuccess.ShouldBeTrue();
        kept.ConcurrencyVersion.ShouldNotBe(Guid.Empty);
        var delete = await sut.DeleteAsync(kept, new()
        {
            AfterDeleteAsync = (_, _) => Task.FromResult(Result.Failure(new ValidationError("Rejected delete")))
        });
        delete.HasError<ValidationError>().ShouldBeTrue();

        await using var reader = database.Open();
        (await reader.Get<ContractEntry, Guid>().Provider.FindAllIdsAsync()).Value.ShouldBe([kept.Id]);
    }

    /// <summary>Checks stale concurrency tokens and soft-delete visibility through a new scope.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~UpdateAndDelete_StaleToken_RejectsBothWrites</code></example>
    [Fact]
    public async Task UpdateAndDelete_StaleToken_RejectsBothWrites()
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        var id = Guid.NewGuid();
        await using (var seed = database.Open())
        {
            (await new ContractEntry { Id = id }.InsertAsync(seed.Get<ContractEntry, Guid>())).IsSuccess.ShouldBeTrue();
        }

        ContractEntry stale;
        await using (var reader = database.Open())
        {
            stale = (await reader.Get<ContractEntry, Guid>().Provider.FindOneAsync(id)).Value;
        }

        await using (var writer = database.Open())
        {
            var sut = writer.Get<ContractEntry, Guid>();
            var current = (await sut.Provider.FindOneAsync(id)).Value;
            current.Amount = 42;
            (await current.UpdateAsync(sut)).IsSuccess.ShouldBeTrue();
        }

        await using (var writer = database.Open())
        {
            var sut = writer.Get<ContractEntry, Guid>();
            (await stale.UpdateAsync(sut)).HasError<ConcurrencyError>().ShouldBeTrue();
        }

        await using (var writer = database.Open())
        {
            var sut = writer.Get<ContractEntry, Guid>();
            (await stale.DeleteAsync(sut)).HasError<ConcurrencyError>().ShouldBeTrue();
        }

        await using (var writer = database.Open())
        {
            var sut = writer.Get<ContractEntry, Guid>();
            var current = (await sut.Provider.FindOneAsync(id)).Value;
            current.Amount.ShouldBe(42);
            (await current.DeleteAsync(sut)).IsSuccess.ShouldBeTrue();
        }

        await using var verification = database.Open();
        (await ContractEntry.ExistsAsync(verification.Get<ContractEntry, Guid>(), id)).Value.ShouldBeFalse();
    }

    /// <summary>Checks the database outcome of both commit and rollback.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Transaction_Completion_MatchesStoredState</code></example>
    [Fact]
    public async Task Transaction_Completion_MatchesStoredState()
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        var kept = Guid.NewGuid();
        var rejected = Guid.NewGuid();
        await using (var writer = database.Open())
        {
            var sut = writer.Get<ContractEntry, Guid>();
            (await sut.Provider.BeginTransactionAsync()).IsSuccess.ShouldBeTrue();
            (await new ContractEntry { Id = kept }.InsertAsync(sut)).IsSuccess.ShouldBeTrue();
            (await sut.Provider.CommitTransactionAsync()).IsSuccess.ShouldBeTrue();
            (await sut.Provider.BeginTransactionAsync()).IsSuccess.ShouldBeTrue();
            (await new ContractEntry { Id = rejected }.InsertAsync(sut)).IsSuccess.ShouldBeTrue();
            (await sut.Provider.RollbackAsync()).IsSuccess.ShouldBeTrue();
        }

        await using var reader = database.Open();
        (await reader.Get<ContractEntry, Guid>().Provider.FindAllIdsAsync()).Value.ShouldBe([kept]);
    }

    /// <summary>Verifies shared-scope commit and rollback and rejects a different scope before the delegate runs.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Transaction_TwoContexts_RequireSharedOwnership</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Transaction_TwoContexts_RequireSharedOwnership(bool commit)
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        await using var owner = database.Open();
        await using var independent = database.Open();
        var sut = owner.Get<ContractEntry, Guid>();
        var participant = owner.Get<IntegerLedgerEntry, IntegerLedgerEntryId>();
        var different = independent.Get<IntegerLedgerEntry, IntegerLedgerEntryId>();
        var called = false;
        var refused = await ContractEntry.WithTransactionAsync(sut, different, (_, _) =>
        {
            called = true;
            return Task.FromResult(Result.Success());
        });
        refused.HasError<InvalidOperationError>().ShouldBeTrue();
        called.ShouldBeFalse();

        var entry = new ContractEntry { Id = Guid.NewGuid(), Amount = 8 };
        var other = new IntegerLedgerEntry { Id = IntegerLedgerEntryId.Create(7), Name = "participant" };
        var outcome = await ContractEntry.WithTransactionAsync(sut, participant, async (first, second) =>
        {
            (await entry.InsertAsync(first)).IsSuccess.ShouldBeTrue();
            (await other.InsertAsync(second)).IsSuccess.ShouldBeTrue();
            (await ContractEntry.ExistsAsync(first, entry.Id)).Value.ShouldBeTrue();
            (await IntegerLedgerEntry.ExistsAsync(second, other.Id)).Value.ShouldBeTrue();
            return commit ? Result.Success() : Result.Failure(new ValidationError("Rejected transaction."));
        });
        outcome.IsSuccess.ShouldBe(commit);

        await using var reader = database.Open();
        var read = reader.Get<ContractEntry, Guid>();
        var readOther = reader.Get<IntegerLedgerEntry, IntegerLedgerEntryId>();
        (await ContractEntry.ExistsAsync(read, entry.Id)).Value.ShouldBe(commit);
        (await IntegerLedgerEntry.ExistsAsync(readOther, other.Id)).Value.ShouldBe(commit);
    }

    /// <summary>Checks the same generated ID types through public operations on each provider.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GeneratedIds_Assigned_RoundTrip</code></example>
    [Fact]
    public async Task GeneratedIds_Assigned_RoundTrip()
    {
        var commands = new ContractCommandRecorder();
        await using var database = await ContractDatabase.CreateAsync(provider, fixture, commands);
        var key = Guid.NewGuid();
        await VerifyIdAsync(database, commands,
            () => new TypedLedgerEntry { Id = TypedLedgerEntryId.Create(key) }, TypedLedgerEntryId.Create(),
            entry => entry.Name, (entry, name) => entry.Name = name);
        await VerifyIdAsync(database, commands,
            () => new IntegerLedgerEntry { Id = IntegerLedgerEntryId.Create(17) }, IntegerLedgerEntryId.Create(18),
            entry => entry.Name, (entry, name) => entry.Name = name);
        await VerifyIdAsync(database, commands,
            () => new LongLedgerEntry { Id = LongLedgerEntryId.Create(6_000_000_017L) }, LongLedgerEntryId.Create(6_000_000_018L),
            entry => entry.Name, (entry, name) => entry.Name = name);
        await VerifyIdAsync(database, commands,
            () => new StringLedgerEntry { Id = StringLedgerEntryId.Create("ledger-17") }, StringLedgerEntryId.Create("ledger-18"),
            entry => entry.Name, (entry, name) => entry.Name = name);
    }

    /// <summary>Checks that a customer without a key gets a typed ID usable throughout its persistence lifecycle.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Customer_WithoutKey_RoundTripsGeneratedId</code></example>
    [Fact]
    public async Task Customer_WithoutKey_RoundTripsGeneratedId()
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        var sut = new Customer { FirstName = "Ada", LastName = "Reed", Email = EmailAddressStub.Create("ada@example.com") };

        await using (var writer = database.Open())
        {
            var inserted = await sut.InsertAsync(writer.Get<Customer, CustomerId>());
            inserted.IsSuccess.ShouldBeTrue(inserted.ToString());
            sut.Id.ShouldNotBeNull();
            sut.Id.Value.ShouldNotBe(Guid.Empty);
            sut.ConcurrencyVersion.ShouldNotBe(Guid.Empty);
            inserted.Value.Id.ShouldBe(sut.Id);
        }

        var id = CustomerId.Create(sut.Id.Value);
        Guid updatedVersion;
        await using (var writer = database.Open())
        {
            var context = writer.Get<Customer, CustomerId>();
            var loaded = await Customer.FindOneAsync(context, id);
            loaded.IsSuccess.ShouldBeTrue(loaded.ToString());
            loaded.Value.Id.ShouldBe(id);
            loaded.Value.ConcurrencyVersion.ShouldBe(sut.ConcurrencyVersion);
            loaded.Value.LastName.ShouldBe("Reed");
            loaded.Value.Email.Value.ShouldBe("ada@example.com");

            loaded.Value.LastName = "Lane";
            var updated = await loaded.Value.UpdateAsync(context);
            updated.IsSuccess.ShouldBeTrue(updated.ToString());
            updatedVersion = updated.Value.ConcurrencyVersion;
            updatedVersion.ShouldNotBe(sut.ConcurrencyVersion);
        }

        await using (var writer = database.Open())
        {
            var context = writer.Get<Customer, CustomerId>();
            var query = await Customer.Query(context).Where(customer => customer.Id == id).ToListAsync();
            query.IsSuccess.ShouldBeTrue(query.ToString());
            var persisted = query.Value.ShouldHaveSingleItem();
            persisted.Id.ShouldBe(id);
            persisted.ConcurrencyVersion.ShouldBe(updatedVersion);
            persisted.LastName.ShouldBe("Lane");

            var deleted = await Customer.DeleteAsync(context, id);
            deleted.IsSuccess.ShouldBeTrue(deleted.ToString());
        }

        await using var reader = database.Open();
        var exists = await Customer.ExistsAsync(reader.Get<Customer, CustomerId>(), id);
        exists.IsSuccess.ShouldBeTrue(exists.ToString());
        exists.Value.ShouldBeFalse();
    }

    /// <summary>Checks every customer scalar and the persisted email and audit state after insert and update.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Customer_Update_RoundTripsProfileAndAudit</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Customer_Update_RoundTripsProfileAndAudit(bool detached)
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        var firstVisit = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        var customer = new Customer
        {
            FirstName = "Ada", LastName = "Reed", Title = "Dr.", IsActive = false,
            Email = EmailAddressStub.Create("ada@example.com"), Visits = 2, LastVisited = firstVisit,
            OrdersCount = 3, LockVersion = 4
        };

        await using (var writer = database.Open())
        {
            var inserted = await customer.InsertAsync(writer.GetCustomer(false, CustomerAudit("creator")));
            inserted.IsSuccess.ShouldBeTrue(inserted.ToString());
        }

        var options = new FindOptions<Customer> { NoTracking = detached };
        DateTimeOffset createdDate;
        var nextVisit = firstVisit.AddDays(1);
        await using (var writer = database.Open())
        {
            var context = writer.GetCustomer(detached, CustomerAudit("editor"));
            var loaded = await Customer.FindOneAsync(context, customer.Id, options);
            loaded.IsSuccess.ShouldBeTrue(loaded.ToString());
            var sut = loaded.Value;
            sut.FirstName.ShouldBe("Ada");
            sut.LastName.ShouldBe("Reed");
            sut.Title.ShouldBe("Dr.");
            sut.IsActive.ShouldBeFalse();
            sut.Email.Value.ShouldBe("ada@example.com");
            sut.Visits.ShouldBe(2);
            sut.LastVisited.ShouldBe(firstVisit);
            sut.OrdersCount.ShouldBe(3);
            sut.LockVersion.ShouldBe(4);
            sut.AuditState.CreatedBy.ShouldBe("creator");
            createdDate = sut.AuditState.CreatedDate;

            sut.FirstName = "Adele";
            sut.LastName = "Lane";
            sut.Title = "Prof.";
            sut.IsActive = true;
            sut.Email = EmailAddressStub.Create("adele@example.com");
            sut.Visits = 5;
            sut.LastVisited = nextVisit;
            sut.OrdersCount = 6;
            sut.LockVersion = 7;
            var updated = await sut.UpdateAsync(context);
            updated.IsSuccess.ShouldBeTrue(updated.ToString());
        }

        await using (var writer = database.Open())
        {
            var context = writer.GetCustomer(detached, CustomerAudit("editor"));
            var read = await Customer.FindOneAsync(context, customer.Id, options);
            read.IsSuccess.ShouldBeTrue(read.ToString());
            var saved = read.Value;
            saved.FirstName.ShouldBe("Adele");
            saved.LastName.ShouldBe("Lane");
            saved.Title.ShouldBe("Prof.");
            saved.IsActive.ShouldBeTrue();
            saved.Email.Value.ShouldBe("adele@example.com");
            saved.Visits.ShouldBe(5);
            saved.LastVisited.ShouldBe(nextVisit);
            saved.OrdersCount.ShouldBe(6);
            saved.LockVersion.ShouldBe(7);
            saved.AuditState.CreatedBy.ShouldBe("creator");
            saved.AuditState.CreatedDate.ShouldBe(createdDate);
            saved.AuditState.UpdatedBy.ShouldBe("editor");
            saved.AuditState.UpdatedDate.ShouldNotBeNull();

            saved.LastVisited = null;
            saved.Email = null;
            var cleared = await saved.UpdateAsync(context);
            cleared.IsSuccess.ShouldBeTrue(cleared.ToString());
        }

        await using var reader = database.Open();
        var clearedProfile = await Customer.FindOneAsync(reader.Get<Customer, CustomerId>(), customer.Id);
        clearedProfile.IsSuccess.ShouldBeTrue(clearedProfile.ToString());
        clearedProfile.Value.LastVisited.ShouldBeNull();
        clearedProfile.Value.Email.ShouldBeNull();
    }

    /// <summary>Checks that the default provider saves a detached customer and changes to existing children.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Customer_Update_DetachedWithoutMerge_PersistsExistingGraph</code></example>
    [Fact]
    public async Task Customer_Update_DetachedWithoutMerge_PersistsExistingGraph()
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        var order = new Order { Id = OrderId.Create(), DateSubmitted = DateTimeOffset.UnixEpoch, Status = OrderStatus.New, Subtotal = 12m };
        var review = new Review { Id = Guid.NewGuid(), Title = "Original review", Rating = 3 };
        var id = await SeedCustomerAsync(database, [order], [review]);

        Customer sut;
        await using (var reader = database.Open())
        {
            var loaded = await Customer.FindOneAsync(reader.Get<Customer, CustomerId>(), id);
            loaded.IsSuccess.ShouldBeTrue(loaded.ToString());
            sut = loaded.Value;
        }

        var originalVersion = sut.ConcurrencyVersion;
        sut.LastName = "Lane";
        sut.Email = EmailAddressStub.Create("ada.lane@example.com");
        sut.Orders.ShouldHaveSingleItem().Status = OrderStatus.Processing;
        sut.Reviews.ShouldHaveSingleItem().Rating = 5;
        await using (var writer = database.Open())
        {
            var updated = await sut.UpdateAsync(writer.Get<Customer, CustomerId>());
            updated.IsSuccess.ShouldBeTrue(updated.ToString());
            updated.Value.ConcurrencyVersion.ShouldNotBe(originalVersion);
        }

        await using var verification = database.Open();
        var read = await Customer.FindOneAsync(verification.Get<Customer, CustomerId>(), id);
        read.IsSuccess.ShouldBeTrue(read.ToString());
        var saved = read.Value;
        saved.ConcurrencyVersion.ShouldBe(sut.ConcurrencyVersion);
        saved.LastName.ShouldBe("Lane");
        saved.Email.Value.ShouldBe("ada.lane@example.com");
        var savedOrder = saved.Orders.ShouldHaveSingleItem();
        savedOrder.Id.ShouldBe(order.Id);
        savedOrder.Status.ShouldBe(OrderStatus.Processing);
        savedOrder.Subtotal.ShouldBe(12m);
        var savedReview = saved.Reviews.ShouldHaveSingleItem();
        savedReview.Id.ShouldBe(review.Id);
        savedReview.Title.ShouldBe("Original review");
        savedReview.Rating.ShouldBe(5);
    }

    /// <summary>Checks that competing customer writes honor the version of the entire aggregate.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Customer_UpdateAndDelete_StaleVersion_PreservesWinningAggregate</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Customer_UpdateAndDelete_StaleVersion_PreservesWinningAggregate(bool detached)
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        var order = new Order { Id = OrderId.Create(), DateSubmitted = DateTimeOffset.UnixEpoch, Status = OrderStatus.New, Subtotal = 12m };
        var review = new Review { Id = Guid.NewGuid(), Title = "First review", Rating = 3 };
        var id = await SeedCustomerAsync(database, [order], [review]);
        var options = new FindOptions<Customer> { NoTracking = detached };

        await using var staleWriter = database.Open();
        var staleContext = staleWriter.GetCustomer(mergeDetachedCollections: detached);
        var stale = await Customer.FindOneAsync(staleContext, id, options);
        stale.IsSuccess.ShouldBeTrue(stale.ToString());
        var originalVersion = stale.Value.ConcurrencyVersion;
        originalVersion.ShouldNotBe(Guid.Empty);

        await using var staleDeleter = database.Open();
        var deleteContext = staleDeleter.Get<Customer, CustomerId>();
        var deleteCandidate = await Customer.FindOneAsync(deleteContext, id, options);
        deleteCandidate.IsSuccess.ShouldBeTrue(deleteCandidate.ToString());
        deleteCandidate.Value.ConcurrencyVersion.ShouldBe(originalVersion);

        Guid winningVersion;
        await using (var writer = database.Open())
        {
            var context = writer.GetCustomer(mergeDetachedCollections: detached);
            var loaded = await Customer.FindOneAsync(context, id, options);
            loaded.IsSuccess.ShouldBeTrue(loaded.ToString());
            loaded.Value.ConcurrencyVersion.ShouldBe(originalVersion);

            loaded.Value.Orders.ShouldHaveSingleItem().Subtotal = 21m;
            loaded.Value.Reviews.ShouldHaveSingleItem().Rating = 5;
            var updated = await loaded.Value.UpdateAsync(context);
            updated.IsSuccess.ShouldBeTrue(updated.ToString());
            winningVersion = updated.Value.ConcurrencyVersion;
            winningVersion.ShouldNotBe(Guid.Empty);
            winningVersion.ShouldNotBe(originalVersion);
            loaded.Value.ConcurrencyVersion.ShouldBe(winningVersion);
        }

        var sut = stale.Value;
        sut.LastName = "Stale change";
        sut.Orders.Clear();
        sut.Reviews.ShouldHaveSingleItem().Rating = 1;
        var rejectedUpdate = await sut.UpdateAsync(staleContext);
        rejectedUpdate.HasError<ConcurrencyError>().ShouldBeTrue(rejectedUpdate.ToString());
        sut.ConcurrencyVersion.ShouldBe(originalVersion);

        var rejectedDelete = await deleteCandidate.Value.DeleteAsync(deleteContext);
        rejectedDelete.HasError<ConcurrencyError>().ShouldBeTrue(rejectedDelete.ToString());
        deleteCandidate.Value.ConcurrencyVersion.ShouldBe(originalVersion);

        await using var reader = database.Open();
        var read = await Customer.FindOneAsync(reader.Get<Customer, CustomerId>(), id);
        read.IsSuccess.ShouldBeTrue(read.ToString());
        read.Value.ConcurrencyVersion.ShouldBe(winningVersion);
        read.Value.LastName.ShouldBe("Reed");
        var savedOrder = read.Value.Orders.ShouldHaveSingleItem();
        savedOrder.Id.ShouldBe(order.Id);
        savedOrder.Subtotal.ShouldBe(21m);
        var savedReview = read.Value.Reviews.ShouldHaveSingleItem();
        savedReview.Id.ShouldBe(review.Id);
        savedReview.Rating.ShouldBe(5);
    }

    /// <summary>Checks that changes and removals in both customer collections survive a fresh read.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Customer_Update_PersistsChangedAndRemovedChildren</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Customer_Update_PersistsChangedAndRemovedChildren(bool detached)
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        var submitted = new DateTimeOffset(2026, 1, 10, 0, 0, 0, TimeSpan.Zero);
        var keptOrder = new Order { Id = OrderId.Create(), DateSubmitted = submitted, Status = OrderStatus.New, Subtotal = 12m };
        var removedOrder = new Order { Id = OrderId.Create(), DateSubmitted = submitted, Status = OrderStatus.New, Subtotal = 10m };
        var keptReview = new Review { Id = Guid.NewGuid(), Title = "First review", Rating = 3 };
        var removedReview = new Review { Id = Guid.NewGuid(), Title = "Second review", Rating = 2 };
        var id = await SeedCustomerAsync(database, [keptOrder, removedOrder], [keptReview, removedReview]);

        await using (var writer = database.Open())
        {
            var context = writer.GetCustomer(mergeDetachedCollections: detached);
            var loaded = await Customer.FindOneAsync(context, id, new FindOptions<Customer> { NoTracking = detached });
            loaded.IsSuccess.ShouldBeTrue(loaded.ToString());
            var sut = loaded.Value;
            sut.Orders.Select(order => order.Id.Value).ShouldBe([keptOrder.Id.Value, removedOrder.Id.Value], ignoreOrder: true);
            sut.Reviews.Select(review => review.Id).ShouldBe([keptReview.Id, removedReview.Id], ignoreOrder: true);

            var order = sut.Orders.Single(order => order.Id == keptOrder.Id);
            order.Currency.ShouldBe(Currency.UsDollar);
            order.Status.ShouldBe(OrderStatus.New);
            order.Currency = Currency.GbPound;
            order.Status = OrderStatus.Shipped;
            order.Subtotal = 18m;
            sut.Orders.Remove(sut.Orders.Single(order => order.Id == removedOrder.Id)).ShouldBeTrue();
            sut.Reviews.Single(review => review.Id == keptReview.Id).Rating = 5;
            sut.Reviews.Remove(sut.Reviews.Single(review => review.Id == removedReview.Id)).ShouldBeTrue();

            var updated = await sut.UpdateAsync(context);
            updated.IsSuccess.ShouldBeTrue(updated.ToString());
        }

        await using var reader = database.Open();
        var read = await Customer.FindOneAsync(reader.Get<Customer, CustomerId>(), id);
        read.IsSuccess.ShouldBeTrue(read.ToString());
        var savedOrder = read.Value.Orders.ShouldHaveSingleItem();
        savedOrder.Id.ShouldBe(keptOrder.Id);
        savedOrder.CustomerId.ShouldBe(id);
        savedOrder.Currency.ShouldBe(Currency.GbPound);
        savedOrder.Currency.Symbol.ShouldBe("£");
        savedOrder.Status.ShouldBe(OrderStatus.Shipped);
        savedOrder.Status.Code.ShouldBe("SHP");
        savedOrder.Subtotal.ShouldBe(18m);
        var savedReview = read.Value.Reviews.ShouldHaveSingleItem();
        savedReview.Id.ShouldBe(keptReview.Id);
        savedReview.CustomerId.ShouldBe(id);
        savedReview.Rating.ShouldBe(5);

        if (reader.EntityFrameworkContext is { } contextWithChildRows)
        {
            (await contextWithChildRows.Set<Order>().IgnoreQueryFilters().AnyAsync(order => order.Id == removedOrder.Id)).ShouldBeFalse();
            (await contextWithChildRows.Set<Review>().IgnoreQueryFilters().AnyAsync(review => review.Id == removedReview.Id)).ShouldBeFalse();
        }
    }

    /// <summary>Checks that clearing the customer collections deletes their last children and keeps the customer.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Customer_Update_ClearedCollections_RemovesEveryChild</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Customer_Update_ClearedCollections_RemovesEveryChild(bool detached)
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        var order = new Order { Id = OrderId.Create(), DateSubmitted = DateTimeOffset.UnixEpoch, Status = OrderStatus.New };
        var review = new Review { Id = Guid.NewGuid(), Title = "Review to remove" };
        var id = await SeedCustomerAsync(database, [order], [review]);

        await using (var writer = database.Open())
        {
            var context = writer.GetCustomer(mergeDetachedCollections: detached);
            var loaded = await Customer.FindOneAsync(context, id, new FindOptions<Customer> { NoTracking = detached });
            loaded.IsSuccess.ShouldBeTrue(loaded.ToString());
            var sut = loaded.Value;
            sut.Orders.ShouldHaveSingleItem().Id.ShouldBe(order.Id);
            sut.Reviews.ShouldHaveSingleItem().Id.ShouldBe(review.Id);

            sut.Orders.Clear();
            sut.Reviews.Clear();
            var updated = await sut.UpdateAsync(context);
            updated.IsSuccess.ShouldBeTrue(updated.ToString());
        }

        await using var reader = database.Open();
        var read = await Customer.FindOneAsync(reader.Get<Customer, CustomerId>(), id);
        read.IsSuccess.ShouldBeTrue(read.ToString());
        read.Value.Orders.ShouldBeEmpty();
        read.Value.Reviews.ShouldBeEmpty();
    }

    /// <summary>Checks that nested order lines can change or disappear without deleting books or another order's lines.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Customer_Update_PersistsNestedOrderBooks</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Customer_Update_PersistsNestedOrderBooks(bool detached)
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        var firstBook = new Book { Id = Guid.NewGuid(), Title = "Tidal Pools" };
        var secondBook = new Book { Id = Guid.NewGuid(), Title = "Coastal Birds" };
        await using (var writer = database.Open())
        {
            var context = writer.Get<Book, Guid>();
            var firstInsert = await firstBook.InsertAsync(context);
            firstInsert.IsSuccess.ShouldBeTrue(firstInsert.ToString());
            var secondInsert = await secondBook.InsertAsync(context);
            secondInsert.IsSuccess.ShouldBeTrue(secondInsert.ToString());
        }

        var orderId = OrderId.Create();
        var otherOrderId = OrderId.Create();
        var order = new Order
        {
            Id = orderId,
            DateSubmitted = DateTimeOffset.UnixEpoch,
            Status = OrderStatus.New,
            OrderBooks =
            [
                new OrderBook { OrderId = orderId, BookId = firstBook.Id, Quantity = 1, UnitPrice = 12.50m },
                new OrderBook { OrderId = orderId, BookId = secondBook.Id, Quantity = 2, UnitPrice = 20m }
            ]
        };
        var otherOrder = new Order
        {
            Id = otherOrderId,
            DateSubmitted = DateTimeOffset.UnixEpoch,
            Status = OrderStatus.New,
            OrderBooks = [new OrderBook { OrderId = otherOrderId, BookId = secondBook.Id, Quantity = 4, UnitPrice = 20m }]
        };
        var customerId = await SeedCustomerAsync(database, [order, otherOrder], []);
        var options = new FindOptions<Customer> { NoTracking = detached };

        Guid updatedVersion;
        await using (var writer = database.Open())
        {
            var context = writer.GetCustomer(mergeDetachedCollections: detached);
            var loaded = await Customer.FindOneAsync(context, customerId, options);
            loaded.IsSuccess.ShouldBeTrue(loaded.ToString());
            var sut = loaded.Value;
            var originalVersion = sut.ConcurrencyVersion;
            var lines = sut.Orders.Single(entry => entry.Id == orderId).OrderBooks;
            lines.Select(line => line.BookId).ShouldBe([firstBook.Id, secondBook.Id], ignoreOrder: true);
            var keptLine = lines.Single(line => line.BookId == firstBook.Id);
            keptLine.Quantity = 3;
            keptLine.UnitPrice = 11.25m;
            lines.Remove(lines.Single(line => line.BookId == secondBook.Id)).ShouldBeTrue();
            var updated = await sut.UpdateAsync(context);
            updated.IsSuccess.ShouldBeTrue(updated.ToString());
            updatedVersion = updated.Value.ConcurrencyVersion;
            updatedVersion.ShouldNotBe(originalVersion);
        }

        await using (var writer = database.Open())
        {
            var context = writer.GetCustomer(mergeDetachedCollections: detached);
            var loaded = await Customer.FindOneAsync(context, customerId, options);
            loaded.IsSuccess.ShouldBeTrue(loaded.ToString());
            var sut = loaded.Value;
            sut.ConcurrencyVersion.ShouldBe(updatedVersion);
            var lines = sut.Orders.Single(entry => entry.Id == orderId).OrderBooks;
            var savedLine = lines.ShouldHaveSingleItem();
            savedLine.BookId.ShouldBe(firstBook.Id);
            savedLine.OrderId.ShouldBe(orderId);
            savedLine.Quantity.ShouldBe(3);
            savedLine.UnitPrice.ShouldBe(11.25m);
            if (writer.EntityFrameworkContext is { } efContext)
            {
                (await efContext.Set<OrderBook>().AnyAsync(line => line.OrderId == orderId && line.BookId == secondBook.Id)).ShouldBeFalse();
            }

            lines.Clear();
            var updated = await sut.UpdateAsync(context);
            updated.IsSuccess.ShouldBeTrue(updated.ToString());
        }

        await using var reader = database.Open();
        var read = await Customer.FindOneAsync(reader.Get<Customer, CustomerId>(), customerId);
        read.IsSuccess.ShouldBeTrue(read.ToString());
        read.Value.Orders.Count.ShouldBe(2);
        read.Value.Orders.Single(entry => entry.Id == orderId).OrderBooks.ShouldBeEmpty();
        var otherLine = read.Value.Orders.Single(entry => entry.Id == otherOrderId).OrderBooks.ShouldHaveSingleItem();
        otherLine.OrderId.ShouldBe(otherOrderId);
        otherLine.BookId.ShouldBe(secondBook.Id);
        otherLine.Quantity.ShouldBe(4);
        otherLine.UnitPrice.ShouldBe(20m);

        var books = await reader.Get<Book, Guid>().Provider.FindAllIdsAsync();
        books.IsSuccess.ShouldBeTrue(books.ToString());
        books.Value.ShouldBe([firstBook.Id, secondBook.Id], ignoreOrder: true);
    }

    /// <summary>Checks that currency codes and smart enum values round-trip and can be queried by value.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Order_FindByCurrencyAndStatus_MatchesPersistedValues</code></example>
    [Fact]
    public async Task Order_FindByCurrencyAndStatus_MatchesPersistedValues()
    {
        var commands = new ContractCommandRecorder();
        await using var database = await ContractDatabase.CreateAsync(provider, fixture, commands);
        CustomerId customerId;
        var orders = new (OrderId Id, string CurrencyCode, string Symbol, OrderStatus Status)[]
        {
            (OrderId.Create(), "USD", "$", OrderStatus.New),
            (OrderId.Create(), "AUD", "$", OrderStatus.Pending),
            (OrderId.Create(), "USD", "$", OrderStatus.Submitted),
            (OrderId.Create(), "EUR", "€", OrderStatus.Processing),
            (OrderId.Create(), "GBP", "£", OrderStatus.Shipped),
            (OrderId.Create(), "USD", "$", OrderStatus.Pending)
        };

        await using (var writer = database.Open())
        {
            var customer = new Customer { FirstName = "Ada", LastName = "Reed", Email = EmailAddressStub.Create("ada@example.com") };
            var customerInsert = await customer.InsertAsync(writer.Get<Customer, CustomerId>());
            customerInsert.IsSuccess.ShouldBeTrue(customerInsert.ToString());
            customerId = customer.Id;

            // Seed at the provider boundary. The order's insert callback uses the global Customer host.
            var orderProvider = writer.Get<Order, OrderId>().Provider;
            foreach (var expected in orders)
            {
                var inserted = await orderProvider.InsertAsync(new Order
                {
                    Id = expected.Id,
                    CustomerId = customer.Id,
                    DateSubmitted = DateTimeOffset.UnixEpoch,
                    Currency = Currency.Create(expected.CurrencyCode),
                    Status = expected.Status
                });
                inserted.IsSuccess.ShouldBeTrue(inserted.ToString());
            }
        }

        await using var reader = database.Open();
        var sut = reader.Get<Order, OrderId>();
        var result = await Order.FindAllAsync(sut);
        result.IsSuccess.ShouldBeTrue(result.ToString());
        var saved = result.Value.ToDictionary(order => order.Id);
        saved.Count.ShouldBe(orders.Length);
        foreach (var expected in orders)
        {
            var order = saved[expected.Id];
            order.Currency.ShouldBe(Currency.Create(expected.CurrencyCode));
            order.Currency.Code.ShouldBe(expected.CurrencyCode);
            order.Currency.Symbol.ShouldBe(expected.Symbol);
            order.Status.Id.ShouldBe(expected.Status.Id);
            order.Status.Value.ShouldBe(expected.Status.Value);
            order.Status.Code.ShouldBe(expected.Status.Code);
        }

        foreach (var code in orders.Select(order => order.CurrencyCode).Distinct().Append("CAD"))
        {
            var byCurrency = await Order.FindAllByCurrencyAsync(sut, Currency.Create(code));
            byCurrency.IsSuccess.ShouldBeTrue(byCurrency.ToString());
            byCurrency.Value.Select(order => order.Id)
                .ShouldBe(orders.Where(order => order.CurrencyCode == code).Select(order => order.Id), ignoreOrder: true);
        }

        foreach (var status in OrderStatus.GetAll())
        {
            var byStatus = await Order.FindAllByStatusAsync(sut, status);
            byStatus.IsSuccess.ShouldBeTrue(byStatus.ToString());
            byStatus.Value.Select(order => order.Id)
                .ShouldBe(orders.Where(order => order.Status == status).Select(order => order.Id), ignoreOrder: true);
        }

        var combined = await Order.Query(sut)
            .Where(Order.Specifications.CurrencyEquals(Currency.UsDollar))
            .Where(Order.Specifications.StatusEquals(OrderStatus.Pending))
            .ToListAsync();
        combined.IsSuccess.ShouldBeTrue(combined.ToString());
        combined.Value.ShouldHaveSingleItem().Id.ShouldBe(orders.Single(order => order.CurrencyCode == "USD" && order.Status == OrderStatus.Pending).Id);

        var statusFilter = new FilterModel { Filters = [new(nameof(Order.Status), FilterOperator.Equal, OrderStatus.Pending.Id)] };
        var filtered = await Order.Query(sut).Apply(statusFilter).ToIdsAsync();
        filtered.ShouldBeSuccess();
        filtered.Value.ShouldBe(orders.Where(o => o.Status == OrderStatus.Pending).Select(o => o.Id), ignoreOrder: true);

        var byCustomer = Order.Query(sut).ForCustomer(CustomerId.Create(customerId.Value)).OrderBy(order => order.Id);
        commands.Commands.Clear();
        var firstPage = await byCustomer.Take(1).ProjectAllPagedAsync(order => order.Id);
        firstPage.IsSuccess.ShouldBeTrue(firstPage.ToString());
        firstPage.TotalCount.ShouldBe(orders.Length);
        orders.Select(order => order.Id).ShouldContain(firstPage.Value.ShouldHaveSingleItem());
        var firstPageCommands = commands.Commands.Count;

        commands.Commands.Clear();
        var largerPage = await byCustomer.Take(4).ProjectAllPagedAsync(order => order.Id);
        largerPage.IsSuccess.ShouldBeTrue(largerPage.ToString());
        largerPage.Value.Count().ShouldBe(4);
        largerPage.TotalCount.ShouldBe(firstPage.TotalCount);
        commands.Commands.Count.ShouldBe(firstPageCommands);
        commands.Commands.ShouldAllBe(sql => !sql.Contains("JOIN", StringComparison.OrdinalIgnoreCase));
        (await Order.Query(sut).ForCustomer(CustomerId.Create()).AnyAsync()).Value.ShouldBeFalse();
    }

    /// <summary>Compares a generated parent scope with the same direct foreign-key predicate.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GeneratedParentQuery_MatchesExplicitChildSelection</code></example>
    [Fact]
    public async Task GeneratedParentQuery_MatchesExplicitChildSelection()
    {
        var commands = new ContractCommandRecorder();
        await using var database = await ContractDatabase.CreateAsync(provider, fixture, commands);
        var first = new Customer { FirstName = "Ada", LastName = "Reed", Email = EmailAddressStub.Create("ada@example.com") };
        var second = new Customer { FirstName = "Jo", LastName = "Lane", Email = EmailAddressStub.Create("jo@example.com") };
        var pending = OrderId.Create();
        await using (var writer = database.Open())
        {
            var customers = writer.Get<Customer, CustomerId>();
            (await first.InsertAsync(customers)).ShouldBeSuccess();
            (await second.InsertAsync(customers)).ShouldBeSuccess();
            var orders = writer.Get<Order, OrderId>().Provider;
            (await orders.InsertAsync(new Order { Id = pending, CustomerId = first.Id, Status = OrderStatus.Pending })).ShouldBeSuccess();
            (await orders.InsertAsync(new Order { Id = OrderId.Create(), CustomerId = first.Id, Status = OrderStatus.Submitted })).ShouldBeSuccess();
            (await orders.InsertAsync(new Order { Id = OrderId.Create(), CustomerId = second.Id, Status = OrderStatus.Pending })).ShouldBeSuccess();
        }

        await using var reader = database.Open();
        var sut = Order.Query(reader.Get<Order, OrderId>());
        var scope = sut.ForCustomer(first.Id);
        var explicitSelection = await sut.Where(o => o.CustomerId == first.Id).ProjectAllAsync(o => o.Id);
        var generatedSelection = await scope.ProjectAllAsync(o => o.Id);
        explicitSelection.ShouldBeSuccess();
        generatedSelection.ShouldBeSuccess();
        generatedSelection.Value.ShouldBe(explicitSelection.Value, ignoreOrder: true);
        generatedSelection.Value.Count().ShouldBe(2);

        commands.Commands.Clear();
        var page = await scope.Where(Order.Specifications.StatusEquals(OrderStatus.Pending)).OrderBy(o => o.Id).Take(1)
            .ProjectAllPagedAsync(o => o.Id);
        page.ShouldBeSuccess();
        page.Value.ShouldBe([pending]);
        page.TotalCount.ShouldBe(1L);
        if (reader.EntityFrameworkContext is not null)
        {
            commands.Commands.ShouldNotBeEmpty();
            commands.Commands.ShouldAllBe(sql => sql.Contains("CustomerId", StringComparison.OrdinalIgnoreCase)
                && !sql.Contains("JOIN", StringComparison.OrdinalIgnoreCase));

            var includes = FilterModelBuilder.For<Customer>(new FilterModel()).AddInclude(c => c.Orders).Build();
            var aggregate = await Customer.Query(reader.Get<Customer, CustomerId>()).Where(c => c.Id == first.Id).Apply(includes).FirstAsync();
            aggregate.ShouldBeSuccess();
            aggregate.Value.Orders.Count.ShouldBe(2);
        }

        var missing = await sut.ForCustomer(CustomerId.Create()).AnyAsync();
        missing.ShouldBeSuccess();
        missing.Value.ShouldBeFalse();

    }

    /// <summary>Verifies ID filters and generated equality queries for both generic smart-enum forms.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GenericSmartEnums_FindByIdAndValue_AgreeAcrossQueryApis</code></example>
    [Fact]
    public async Task GenericSmartEnums_FindByIdAndValue_AgreeAcrossQueryApis()
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        var expediting = new EnumContractEntry { Id = Guid.NewGuid(), Lane = ContractLane.Express, Priority = ContractPriority.High };
        var standard = new EnumContractEntry { Id = Guid.NewGuid(), Lane = ContractLane.Standard, Priority = ContractPriority.Low };
        await using (var writer = database.Open())
        {
            var context = writer.Get<EnumContractEntry, Guid>();
            (await expediting.InsertAsync(context)).ShouldBeSuccess();
            (await standard.InsertAsync(context)).ShouldBeSuccess();
        }

        await using var reader = database.Open();
        var sut = reader.Get<EnumContractEntry, Guid>();
        var byLane = await EnumContractEntry.FindOneByLaneAsync(sut, new ContractLane("express", "Same ID"));
        var byPriority = await EnumContractEntry.FindAllByPriorityAsync(sut, ContractPriority.High);
        var expression = await EnumContractEntry.Query(sut)
            .Where(EnumContractEntry.Specifications.LaneEquals(ContractLane.Express))
            .Where(EnumContractEntry.Specifications.PriorityNotEquals(ContractPriority.Low))
            .ToIdsAsync();
        var filter = new FilterModel { Filters = [new(nameof(EnumContractEntry.Lane), FilterOperator.Equal, "express"),
            new(nameof(EnumContractEntry.Priority), FilterOperator.NotEqual, ContractPriority.Low.Id)] };
        var byFilter = await EnumContractEntry.Query(sut).Apply(filter).ToIdsAsync();

        byLane.ShouldBeSuccess();
        byLane.Value.Id.ShouldBe(expediting.Id);
        byPriority.ShouldBeSuccess();
        byPriority.Value.ShouldHaveSingleItem().Id.ShouldBe(expediting.Id);
        expression.ShouldBeSuccess();
        expression.Value.ShouldBe([expediting.Id]);
        byFilter.ShouldBeSuccess();
        byFilter.Value.ShouldBe([expediting.Id]);
    }

    /// <summary>Checks the opt-in native capability and the typed failure across all other providers.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~BulkInsert_UsesProviderCapabilityOrReturnsTypedFailure</code></example>
    [Fact]
    public async Task BulkInsert_UsesProviderCapabilityOrReturnsTypedFailure()
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        await using var reader = database.Open();
        await using var services = reader.EntityFrameworkContext is { } db
            ? ConfigureCustomerBulk(provider, db.Database.GetConnectionString())
            : null;
        await using var scope = services?.CreateAsyncScope();
        var sut = scope is { } efScope
            ? new ActiveEntityContext<Customer, CustomerId>(efScope.ServiceProvider.GetRequiredService<IActiveEntityEntityProvider<Customer, CustomerId>>(), [])
            : reader.Get<Customer, CustomerId>();
        var customer = new Customer { Id = CustomerId.Create(), FirstName = "Ada", LastName = "Reed", Email = EmailAddressStub.Create("ada@example.com") };

        var inserted = await Customer.BulkInsertAsync(sut, [customer]);

        if (services is not null)
        {
            inserted.ShouldBeSuccess();
            inserted.Value.ShouldBe(1L);
            (await Customer.FindOneAsync(reader.Get<Customer, CustomerId>(), customer.Id)).Value.Id.ShouldBe(customer.Id);
        }
        else
        {
            inserted.HasError<ActiveEntityBulkInsertNotSupportedError>().ShouldBeTrue();
            (await Customer.ExistsAsync(reader.Get<Customer, CustomerId>(), customer.Id)).Value.ShouldBeFalse();
        }
    }

    private static ServiceProvider ConfigureCustomerBulk(string provider, string connectionString)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        switch (provider)
        {
            case "SqlServer":
                services.AddSqlServerDbContext<ContractContext>(connectionString);
                break;
            case "PostgreSql":
                services.AddPostgresDbContext<ContractContext>(connectionString);
                break;
            case "Sqlite":
                services.AddSqliteDbContext<ContractContext>(connectionString);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(provider));
        }

        services.AddEntityFrameworkBulkInserter<Customer, ContractContext>()
            .WithBehavior<EntityBulkInserterConcurrencyBehavior<Customer>>();
        services.AddActiveEntity(c => c.For<Customer, CustomerId>().UseEntityFrameworkProvider<ContractContext>());
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>Checks that list, count, existence, and paged ID reads agree on a filtered selection.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Reads_WithSpecification_AgreeOnSelection</code></example>
    [Fact]
    public async Task Reads_WithSpecification_AgreeOnSelection()
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        var ids = await SeedAsync(database, 1, 2, 3);

        await using var reader = database.Open();
        var sut = reader.Get<ContractEntry, Guid>().Provider;
        var filter = new Specification<ContractEntry>(entry => entry.Amount >= 2);
        var order = new OrderOption<ContractEntry>(entry => entry.Amount, OrderDirection.Descending);

        (await sut.ExistsAsync(filter)).Value.ShouldBeTrue();
        (await sut.CountAsync(filter)).Value.ShouldBe(2);
        (await sut.FindAllAsync(filter, new FindOptions<ContractEntry>(order: order))).Value
            .Select(entry => entry.Id).ShouldBe([ids[2], ids[1]]);
        var page = await sut.FindAllIdsPagedAsync(filter, new FindOptions<ContractEntry>(skip: 2, take: 1, order: order));
        page.IsSuccess.ShouldBeTrue(page.ToString());
        page.Value.ShouldBeEmpty();
        page.TotalCount.ShouldBe(2);
    }

    /// <summary>Checks that list, ID, and projection reads apply the same filter, sort order, and page window.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~CollectionReads_WithFilterModel_PreserveSelectionAndPaging</code></example>
    [Theory]
    [InlineData(1, 0, new int[] { 20, 10, 30 })]
    [InlineData(2, 2, new int[] { 30 })]
    [InlineData(4, 2, new int[] { })]
    public async Task CollectionReads_WithFilterModel_PreserveSelectionAndPaging(int page, int pageSize, int[] expectedRanks)
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        var entries = new (string Name, int Rank)[] { ("open", 10), ("pending", 30), ("closed", 40), ("open", 20), ("open", 5) }
            .Select(e => new TypedLedgerEntry { Id = TypedLedgerEntryId.Create(), Name = e.Name, Rank = e.Rank })
            .ToArray();
        await using (var writer = database.Open())
        {
            var write = writer.Get<TypedLedgerEntry, TypedLedgerEntryId>();
            foreach (var entry in entries)
            {
                (await entry.InsertAsync(write)).ShouldBeSuccess();
            }
        }

        await using var reader = database.Open();
        var sut = reader.Get<TypedLedgerEntry, TypedLedgerEntryId>();
        var filter = FilterModelBuilder.For<TypedLedgerEntry>(new FilterModel { Page = page, PageSize = pageSize })
            .AddFilter(e => e.Name, FilterOperator.NotEqual, "closed")
            .AddOrdering(e => e.Name, OrderDirection.Ascending)
            .AddOrdering(e => e.Rank, OrderDirection.Descending)
            .Build();
        ISpecification<TypedLedgerEntry>[] specifications = [new Specification<TypedLedgerEntry>(e => e.Rank >= 10)];
        var expectedIds = expectedRanks.Select(rank => entries.Single(e => e.Rank == rank).Id).ToArray();

        var entities = await TypedLedgerEntry.FindAllAsync(sut, filter, specifications);
        var ids = await TypedLedgerEntry.FindAllIdsAsync(sut, filter, specifications);
        var projection = await TypedLedgerEntry.ProjectAllAsync(sut, filter, e => e.Rank, specifications);
        var entityPage = await TypedLedgerEntry.FindAllPagedAsync(sut, filter, specifications);
        var idPage = await TypedLedgerEntry.FindAllIdsPagedAsync(sut, filter, specifications);
        var projectionPage = await TypedLedgerEntry.ProjectAllPagedAsync(sut, filter, e => e.Rank, specifications);

        entities.ShouldBeSuccess();
        ids.ShouldBeSuccess();
        projection.ShouldBeSuccess();
        entities.Value.Select(e => e.Id).ShouldBe(expectedIds);
        ids.Value.ShouldBe(expectedIds);
        projection.Value.ShouldBe(expectedRanks);

        entityPage.ShouldBeSuccess();
        idPage.ShouldBeSuccess();
        projectionPage.ShouldBeSuccess();
        entityPage.Value.Select(e => e.Id).ShouldBe(expectedIds);
        idPage.Value.ShouldBe(expectedIds);
        projectionPage.Value.ShouldBe(expectedRanks);
        var expectedPage = (page, pageSize == 0 ? 10 : pageSize, 3L);
        (entityPage.CurrentPage, entityPage.PageSize, entityPage.TotalCount).ShouldBe(expectedPage);
        (idPage.CurrentPage, idPage.PageSize, idPage.TotalCount).ShouldBe(expectedPage);
        (projectionPage.CurrentPage, projectionPage.PageSize, projectionPage.TotalCount).ShouldBe(expectedPage);
    }

    /// <summary>Compares fluent model lists, typed IDs and projections with explicit reads across reusable branches.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~FluentFilterModel_MatchesStaticReadsAndPreservesBranches</code></example>
    [Theory]
    [InlineData(2, 0, 12, 2)]
    [InlineData(2, 3, 3, 3)]
    [InlineData(9, 3, 0, 0)]
    public async Task FluentFilterModel_MatchesStaticReadsAndPreservesBranches(int page, int pageSize, int listCount, int pageCount)
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        await using (var writer = database.Open())
        {
            var write = writer.Get<TypedLedgerEntry, TypedLedgerEntryId>();
            foreach (var rank in Enumerable.Range(0, 13).Reverse())
            {
                (await new TypedLedgerEntry { Id = TypedLedgerEntryId.Create(), Name = rank == 12 ? "pending" : "open", Rank = rank }
                    .InsertAsync(write)).ShouldBeSuccess();
            }

            (await new TypedLedgerEntry { Id = TypedLedgerEntryId.Create(), Name = "closed", Rank = 50 }.InsertAsync(write)).ShouldBeSuccess();
        }

        await using var reader = database.Open();
        var ctx = reader.Get<TypedLedgerEntry, TypedLedgerEntryId>();
        var filter = FilterModelBuilder.For<TypedLedgerEntry>(new FilterModel { Page = page, PageSize = pageSize })
            .AddOrdering(e => e.Rank, OrderDirection.Ascending)
            .Build();
        filter.Filters =
        [
            new(nameof(TypedLedgerEntry.Name), FilterOperator.Equal, "open") { Logic = FilterLogicOperator.Or },
            new(nameof(TypedLedgerEntry.Name), FilterOperator.Equal, "pending")
        ];
        var visible = new Specification<TypedLedgerEntry>(e => e.Rank > 0);
        var basis = TypedLedgerEntry.Query(ctx).Where(visible);
        var sut = basis.Apply(filter);
        var staticIds = await TypedLedgerEntry.FindAllIdsAsync(ctx, filter, [visible]);
        var staticPage = await TypedLedgerEntry.FindAllIdsPagedAsync(ctx, filter, [visible]);

        filter.Page = 1;
        filter.PageSize = 1;
        filter.Filters.Clear();
        filter.Orderings.Clear();
        (await sut.Skip(0).Take(1).ToIdsAsync()).Value.ShouldHaveSingleItem();
        (await basis.CountAsync()).Value.ShouldBe(13L);

        var ids = await sut.ToIdsAsync();
        var idPage = await sut.ToPagedIdsAsync();
        var entityPage = await sut.ToPagedListAsync();
        var projectionPage = await sut.ProjectAllPagedAsync(e => e.Id);
        staticIds.ShouldBeSuccess();
        staticPage.ShouldBeSuccess();
        ids.ShouldBeSuccess();
        ids.Value.Count().ShouldBe(listCount);
        ids.Value.ShouldBe(staticIds.Value);
        idPage.ShouldBeSuccess();
        idPage.Value.Count().ShouldBe(pageCount);
        idPage.Value.ShouldBe(staticPage.Value);
        entityPage.ShouldBeSuccess();
        entityPage.Value.Select(e => e.Id).ShouldBe(idPage.Value);
        projectionPage.ShouldBeSuccess();
        projectionPage.Value.ShouldBe(idPage.Value);
        (idPage.CurrentPage, idPage.PageSize, idPage.TotalCount).ShouldBe((page, pageSize == 0 ? 10 : pageSize, 12L));

        var ordering = FilterModelBuilder.For<TypedLedgerEntry>(new FilterModel())
            .AddOrdering(e => e.Rank, OrderDirection.Descending).Build();
        var primary = await basis.OrderBy(e => e.Rank).Apply(ordering).Take(2).ProjectAllAsync(e => e.Rank);
        primary.ShouldBeSuccess();
        primary.Value.ShouldBe([1, 2]);
    }

    /// <summary>Checks that a string key in a filter selects the same generated ID in single, count, and existence reads.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~SingleReads_WithFilterModel_AgreeOnTypedIdMatch</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SingleReads_WithFilterModel_AgreeOnTypedIdMatch(bool matches)
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        var entry = new TypedLedgerEntry { Id = TypedLedgerEntryId.Create(), Name = "open" };
        await using (var writer = database.Open())
        {
            var write = writer.Get<TypedLedgerEntry, TypedLedgerEntryId>();
            (await new TypedLedgerEntry { Id = TypedLedgerEntryId.Create(), Name = entry.Name }.InsertAsync(write)).ShouldBeSuccess();
            (await entry.InsertAsync(write)).ShouldBeSuccess();
        }

        await using var reader = database.Open();
        var sut = reader.Get<TypedLedgerEntry, TypedLedgerEntryId>();
        var id = matches ? entry.Id : TypedLedgerEntryId.Create();
        var filter = FilterModelBuilder.For<TypedLedgerEntry>(new FilterModel())
            .AddFilter(e => e.Id, FilterOperator.Equal, id.ToString())
            .Build();
        var exclusion = FilterModelBuilder.For<TypedLedgerEntry>(new FilterModel())
            .AddFilter(e => e.Id, FilterOperator.NotEqual, id.ToString())
            .Build();

        var single = await TypedLedgerEntry.FindOneAsync(sut, filter);
        var count = await TypedLedgerEntry.CountAsync(sut, filter);
        var exists = await TypedLedgerEntry.ExistsAsync(sut, filter);
        var otherCount = await TypedLedgerEntry.CountAsync(sut, exclusion);

        single.IsSuccess.ShouldBe(matches, single.ToString());
        single.HasError<NotFoundError>().ShouldBe(!matches);
        (single.Value?.Id).ShouldBe(matches ? entry.Id : null);
        count.ShouldBeSuccess();
        count.Value.ShouldBe(matches ? 1L : 0L);
        exists.ShouldBeSuccess();
        exists.Value.ShouldBe(matches);
        otherCount.ShouldBeSuccess();
        otherCount.Value.ShouldBe(matches ? 1L : 2L);
    }

    /// <summary>Checks affected counts and fresh reads after set mutations.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~SetMutations_MatchingSelection_ReportAffectedRows</code></example>
    [Fact]
    public async Task SetMutations_MatchingSelection_ReportAffectedRows()
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        await SeedAsync(database, 1, 2, 3);
        await using var writer = database.Open();
        var sut = writer.Get<ContractEntry, Guid>(new ActiveEntitySoftDeleteBehavior<ContractEntry>(new() { SoftDeleteEnabled = false })).Provider;
        var selection = new Specification<ContractEntry>(entry => entry.Amount >= 2);
        var absent = new Specification<ContractEntry>(entry => entry.Amount > 20);

        (await sut.UpdateSetAsync(selection, set => set.Set(entry => entry.Amount, 10))).Value.ShouldBe(2);
        var noUpdates = await sut.UpdateSetAsync(absent, set => set.Set(entry => entry.Amount, 0));
        noUpdates.IsSuccess.ShouldBeTrue(noUpdates.ToString());
        noUpdates.Value.ShouldBe(0);
        (await sut.DeleteSetAsync(new Specification<ContractEntry>(entry => entry.Amount == 1))).Value.ShouldBe(1);
        var noDeletes = await sut.DeleteSetAsync(absent);
        noDeletes.IsSuccess.ShouldBeTrue(noDeletes.ToString());
        noDeletes.Value.ShouldBe(0);

        await using var reader = database.Open();
        (await reader.Get<ContractEntry, Guid>().Provider.ProjectAllAsync(entry => entry.Amount)).Value.ShouldBe([10, 10]);
    }

    /// <summary>Checks that assigning an ID cannot redirect changes to another row or report a phantom update.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~SetUpdate_IdentityAssignment_PreservesSelectedAndUnselectedRows</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SetUpdate_IdentityAssignment_PreservesSelectedAndUnselectedRows(bool targetExists)
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        var ids = await SeedAsync(database, 1, 2);
        var replacement = targetExists ? ids[1] : Guid.NewGuid();
        await using (var writer = database.Open())
        {
            var sut = writer.Get<ContractEntry, Guid>();
            var result = await ContractEntry.UpdateSetAsync(sut, new Specification<ContractEntry>(e => e.Id == ids[0]),
                set => set.Set(e => e.Amount, 3).Set(e => e.Id, replacement));

            result.HasError<InvalidInputError>().ShouldBeTrue(result.ToString());
        }

        await using var verification = database.Open();
        var context = verification.Get<ContractEntry, Guid>();
        (await ContractEntry.FindOneAsync(context, ids[0])).Value.Amount.ShouldBe(1);
        (await ContractEntry.FindOneAsync(context, ids[1])).Value.Amount.ShouldBe(2);
        (await context.Provider.CountAsync()).Value.ShouldBe(2);
    }

    /// <summary>Checks that a set update invalidates an older copy of the affected entity.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~SetUpdate_AdvancesConcurrencyVersion</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SetUpdate_AdvancesConcurrencyVersion_RejectsStaleWrite(bool explicitVersion)
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        var id = (await SeedAsync(database, 1)).ShouldHaveSingleItem();

        ContractEntry stale;
        await using (var reader = database.Open())
        {
            var read = await ContractEntry.FindOneAsync(reader.Get<ContractEntry, Guid>(), id);
            read.IsSuccess.ShouldBeTrue(read.ToString());
            stale = read.Value;
        }

        var originalVersion = stale.ConcurrencyVersion;
        await using (var writer = database.Open())
        {
            var sut = writer.Get<ContractEntry, Guid>();
            var selection = new Specification<ContractEntry>(e => e.Id == id);
            var updated = await ContractEntry.UpdateSetAsync(sut, selection, set =>
            {
                set.Set(e => e.Amount, 2);
                if (explicitVersion)
                {
                    set.Set(e => e.ConcurrencyVersion, originalVersion);
                }
            });
            updated.IsSuccess.ShouldBeTrue(updated.ToString());
            updated.Value.ShouldBe(1);
        }

        await using (var writer = database.Open())
        {
            stale.Amount = 3;
            (await stale.UpdateAsync(writer.Get<ContractEntry, Guid>())).HasError<ConcurrencyError>().ShouldBeTrue();
        }

        await using var verification = database.Open();
        var stored = await ContractEntry.FindOneAsync(verification.Get<ContractEntry, Guid>(), id);
        stored.IsSuccess.ShouldBeTrue(stored.ToString());
        stored.Value.ConcurrencyVersion.ShouldNotBe(originalVersion);
        stored.Value.Amount.ShouldBe(2);
    }

    /// <summary>Checks that a rollback undoes both kinds of set mutation.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~SetMutations_Rollback_RestoresOriginalRows</code></example>
    [Fact]
    public async Task SetMutations_Rollback_RestoresOriginalRows()
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        await SeedAsync(database, 1, 2);
        await using var writer = database.Open();
        var sut = writer.Get<ContractEntry, Guid>(new ActiveEntitySoftDeleteBehavior<ContractEntry>(new() { SoftDeleteEnabled = false })).Provider;

        (await sut.BeginTransactionAsync()).IsSuccess.ShouldBeTrue();
        (await sut.UpdateSetAsync(new Specification<ContractEntry>(entry => entry.Amount == 1),
            set => set.Set(entry => entry.Amount, 10))).Value.ShouldBe(1);
        (await sut.DeleteSetAsync(new Specification<ContractEntry>(entry => entry.Amount == 2))).Value.ShouldBe(1);
        (await sut.RollbackAsync()).IsSuccess.ShouldBeTrue();

        await using var reader = database.Open();
        (await reader.Get<ContractEntry, Guid>().Provider.ProjectAllAsync(entry => entry.Amount)).Value.Order().ShouldBe([1, 2]);
    }

    /// <summary>Checks that invalid transaction completion leaves the provider usable.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Transaction_Absent_RejectsCompletion</code></example>
    [Fact]
    public async Task Transaction_Absent_RejectsCompletion()
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        await using var writer = database.Open();
        var sut = writer.Get<ContractEntry, Guid>().Provider;

        (await sut.CommitTransactionAsync()).IsFailure.ShouldBeTrue();
        (await sut.RollbackAsync()).IsFailure.ShouldBeTrue();
        (await sut.InsertAsync(new ContractEntry { Id = Guid.NewGuid() })).IsSuccess.ShouldBeTrue();

        await using var reader = database.Open();
        (await reader.Get<ContractEntry, Guid>().Provider.CountAsync()).Value.ShouldBe(1);
    }

    /// <summary>Checks that cancellation in an insert callback prevents persistence and restores caller state.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Insert_CancelledAfterCallback_RestoresCallerState</code></example>
    [Fact]
    public async Task Insert_CancelledAfterCallback_RestoresCallerState()
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        await using var writer = database.Open();
        var sut = writer.Get<ContractEntry, Guid>().Provider;
        var id = Guid.NewGuid();
        var entry = new ContractEntry { Id = id };
        using var cancellation = new CancellationTokenSource();

        await Should.ThrowAsync<OperationCanceledException>(() => sut.InsertAsync(entry, new()
        {
            AfterInsertAsync = (_, _) =>
            {
                cancellation.Cancel();
                return Task.FromResult(Result.Success());
            }
        }, cancellation.Token));
        entry.Id.ShouldBe(id);
        entry.ConcurrencyVersion.ShouldBe(Guid.Empty);
        (await sut.InsertAsync(new ContractEntry { Id = id })).IsSuccess.ShouldBeTrue();

        await using var reader = database.Open();
        (await reader.Get<ContractEntry, Guid>().Provider.FindAllIdsAsync()).Value.ShouldBe([id]);
    }

    /// <summary>Checks stale upserts preserve the current stored values and version.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Upsert_StaleToken_PreservesCurrentRow</code></example>
    [Fact]
    public async Task Upsert_StaleToken_PreservesCurrentRow()
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        var id = (await SeedAsync(database, 9)).Single();
        await using var writer = database.Open();
        var sut = writer.Get<ContractEntry, Guid>();
        var stale = new ContractEntry { Id = id, Amount = 99, ConcurrencyVersion = Guid.NewGuid() };

        (await stale.UpsertAsync(sut)).HasError<ConcurrencyError>().ShouldBeTrue();

        await using var reader = database.Open();
        var stored = (await reader.Get<ContractEntry, Guid>().Provider.FindOneAsync(id)).Value;
        stored.Amount.ShouldBe(9);
        stored.ConcurrencyVersion.ShouldNotBe(stale.ConcurrencyVersion);
    }

    /// <summary>Checks that deleting a non-soft-deletable type frees its identifier for another insert.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~DeleteById_WithoutSoftDeleteMarker_RemovesRow</code></example>
    [Fact]
    public async Task DeleteById_WithoutSoftDeleteMarker_RemovesRow()
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        var id = StringLedgerEntryId.Create("reusable-key");
        await using (var writer = database.Open())
        {
            var sut = writer.Get<StringLedgerEntry, StringLedgerEntryId>();
            (await new StringLedgerEntry { Id = id }.InsertAsync(sut)).IsSuccess.ShouldBeTrue();
            (await StringLedgerEntry.DeleteAsync(sut, id)).IsSuccess.ShouldBeTrue();
        }

        await using var reader = database.Open();
        var read = reader.Get<StringLedgerEntry, StringLedgerEntryId>();
        (await StringLedgerEntry.ExistsAsync(read, id)).Value.ShouldBeFalse();
        (await new StringLedgerEntry { Id = id }.InsertAsync(read)).IsSuccess.ShouldBeTrue();
    }

    /// <summary>Checks per-item batch results and the records that persisted.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~InsertBatch_WithDuplicate_ReportsEachOutcome</code></example>
    [Fact]
    public async Task InsertBatch_WithDuplicate_ReportsEachOutcome()
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        var existing = (await SeedAsync(database, 1)).Single();
        var first = Guid.NewGuid();
        var last = Guid.NewGuid();
        await using var writer = database.Open();
        var sut = writer.Get<ContractEntry, Guid>();

        var results = (await ContractEntry.InsertAsync(sut, new[]
        {
            new ContractEntry { Id = first, Amount = 2 },
            new ContractEntry { Id = existing, Amount = 100 },
            new ContractEntry { Id = last, Amount = 3 }
        })).ToArray();
        results.Select(result => result.IsSuccess).ShouldBe([true, false, true]);
        results[1].HasError<ConflictError>().ShouldBeTrue();

        await using var reader = database.Open();
        (await reader.Get<ContractEntry, Guid>().Provider.ProjectAllAsync(entry => entry.Amount)).Value.Order().ShouldBe([1, 2, 3]);
    }

    /// <summary>Checks that delete by ID hides a soft-deleted record without freeing its key.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~DeleteById_WithSoftDeleteMarker_RetainsKey</code></example>
    [Fact]
    public async Task DeleteById_WithSoftDeleteMarker_RetainsKey()
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        var ids = await SeedAsync(database, 1, 2);
        await using (var writer = database.Open())
        {
            var sut = writer.Get<ContractEntry, Guid>();
            var visible = (await sut.Provider.FindOneAsync(ids[1])).Value;
            visible.SetDeleted(false);
            (await visible.UpdateAsync(sut)).IsSuccess.ShouldBeTrue();
            (await ContractEntry.DeleteAsync(sut, ids[0])).IsSuccess.ShouldBeTrue();
        }

        await using var reader = database.Open();
        var read = reader.Get<ContractEntry, Guid>();
        (await read.Provider.FindOneAsync(ids[0])).HasError<NotFoundError>().ShouldBeTrue();
        (await ContractEntry.ExistsAsync(read, ids[0])).Value.ShouldBeFalse();
        (await read.Provider.FindAllIdsAsync()).Value.ShouldBe([ids[1]]);
        (await read.Provider.CountAsync()).Value.ShouldBe(1);
        (await new ContractEntry { Id = ids[0] }.InsertAsync(read)).HasError<ConflictError>().ShouldBeTrue();
    }

    /// <summary>Applies marker visibility before every read shape and supports explicit restoration.</summary>
    /// <example><code>await suite.MarkerPolicy_OptionsControlRetentionAndReadVisibility(true, true);</code></example>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task MarkerPolicy_OptionsControlRetentionAndReadVisibility(bool enabled, bool excludeDeleted)
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        var first = new ContractEntry { Amount = 1 };
        var second = new ContractEntry { Amount = 2 };
        await using (var writer = database.Open())
        {
            var context = writer.Get<ContractEntry, Guid>(Behavior());
            (await first.InsertAsync(context)).IsSuccess.ShouldBeTrue();
            (await second.InsertAsync(context)).IsSuccess.ShouldBeTrue();
            (await first.DeleteAsync(context)).IsSuccess.ShouldBeTrue();
        }

        await using var reader = database.Open();
        var sut = reader.Get<ContractEntry, Guid>(Behavior());
        var expected = enabled && !excludeDeleted ? new[] { 1, 2 } : [2];
        var options = new FindOptions<ContractEntry> { Order = new(entry => entry.Amount), Take = 1 };
        (await ContractEntry.CountAsync(sut)).Value.ShouldBe(expected.Length);
        (await ContractEntry.ExistsAsync(sut, first.Id)).Value.ShouldBe(enabled && !excludeDeleted);
        (await sut.Provider.ProjectAllAsync(entry => entry.Amount)).Value.Order().ShouldBe(expected);
        (await sut.Provider.FindAllIdsAsync()).Value.Count().ShouldBe(expected.Length);
        (await sut.Provider.FindAllAsync(new Specification<ContractEntry>(entry => entry.Amount > 0))).Value.Count().ShouldBe(expected.Length);
        var page = await sut.Provider.ProjectAllPagedAsync(entry => entry.Amount, options);
        page.TotalCount.ShouldBe(expected.Length);
        page.Value.ShouldBe([expected[0]]);
        (await sut.Provider.FindAllPagedAsync(options)).TotalCount.ShouldBe(expected.Length);
        (await sut.Provider.FindAllIdsPagedAsync(options)).TotalCount.ShouldBe(expected.Length);

        if (enabled)
        {
            var administrative = reader.Get<ContractEntry, Guid>(new ActiveEntitySoftDeleteBehavior<ContractEntry>(new() { ExcludeDeleted = false }));
            var retained = (await ContractEntry.FindOneAsync(administrative, first.Id)).Value;
            retained.Deleted.ShouldBe(true);
            retained.SetDeleted(false);
            (await retained.UpdateAsync(sut)).IsSuccess.ShouldBeTrue();
            (await ContractEntry.CountAsync(sut)).Value.ShouldBe(2);
        }
        else
        {
            (await new ContractEntry { Id = first.Id }.InsertAsync(sut)).IsSuccess.ShouldBeTrue();
        }

        ActiveEntitySoftDeleteBehavior<ContractEntry> Behavior() => new(new()
        {
            SoftDeleteEnabled = enabled,
            ExcludeDeleted = excludeDeleted
        });
    }

    /// <summary>Checks that a generated query's first read leaves its subsequent list intact.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GeneratedQuery_FirstThenList_PreservesSelection</code></example>
    [Fact]
    public async Task GeneratedQuery_FirstThenList_PreservesSelection()
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        var first = new TypedLedgerEntry { Id = TypedLedgerEntryId.Create(Guid.NewGuid()), Name = "first" };
        var second = new TypedLedgerEntry { Id = TypedLedgerEntryId.Create(Guid.NewGuid()), Name = "second" };
        await using (var writer = database.Open())
        {
            var sut = writer.Get<TypedLedgerEntry, TypedLedgerEntryId>();
            (await first.InsertAsync(sut)).IsSuccess.ShouldBeTrue();
            (await second.InsertAsync(sut)).IsSuccess.ShouldBeTrue();
        }

        await using var reader = database.Open();
        var query = TypedLedgerEntry.Query(reader.Get<TypedLedgerEntry, TypedLedgerEntryId>())
            .OrderBy(entry => entry.Name).Take(2);
        (await query.FirstAsync()).Value.Id.ShouldBe(first.Id);
        (await query.ToListAsync()).Value.Select(entry => entry.Id).ShouldBe([first.Id, second.Id]);
        var descending = await TypedLedgerEntry.Query(reader.Get<TypedLedgerEntry, TypedLedgerEntryId>())
            .OrderByDescending(entry => entry.Name).Take(1).FirstAsync();
        descending.Value.Id.ShouldBe(second.Id);
    }

    /// <summary>Compares generated query branches with explicit selection and projection on the same records.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~NamedQueries_BranchesPreserveFiltersPagingAndOrder</code></example>
    [Fact]
    public async Task NamedQueries_BranchesPreserveFiltersPagingAndOrder()
    {
        var commands = new ContractCommandRecorder();
        await using var database = await ContractDatabase.CreateAsync(provider, fixture, commands);
        var entries = new (string Name, int Rank)[] { ("open", 10), ("open", 20), ("open", 15), ("pending", 30), ("closed", 25), ("open", 5) };
        await using (var writer = database.Open())
        {
            var write = writer.Get<TypedLedgerEntry, TypedLedgerEntryId>();
            foreach (var (name, rank) in entries)
            {
                var inserted = await new TypedLedgerEntry { Id = TypedLedgerEntryId.Create(), Name = name, Rank = rank }.InsertAsync(write);
                inserted.IsSuccess.ShouldBeTrue(inserted.ToString());
            }
        }

        await using var reader = database.Open();
        var sut = reader.Get<TypedLedgerEntry, TypedLedgerEntryId>();
        commands.Commands.Clear();
        var basis = TypedLedgerEntry.Query(sut).AtLeastRank(10).ExcludingGroup("closed");
        var countQuery = basis.Where(entry => entry.Rank < 20);
        var ordered = basis.ByGroup().HighestRankFirst();
        var listQuery = ordered.Take(2);
        var pageQuery = ordered.Skip(2).Take(2);
        commands.Commands.ShouldBeEmpty();

        var specs = new Specification<TypedLedgerEntry>[] { new(entry => entry.Rank >= 10), new(entry => entry.Name != "closed") };
        var count = await countQuery.CountAsync();
        count.Value.ShouldBe(2);
        (await TypedLedgerEntry.CountAsync(sut, specs.Append(new Specification<TypedLedgerEntry>(entry => entry.Rank < 20)))).Value.ShouldBe(count.Value);
        (await basis.CountAsync()).Value.ShouldBe(4);
        (await listQuery.ToListAsync()).Value.Select(entry => entry.Rank).ShouldBe([20, 15]);
        (await basis.CountAsync()).Value.ShouldBe(4);

        var projected = await pageQuery.ProjectAllPagedAsync(entry => new { entry.Id, entry.Rank });
        var options = new FindOptions<TypedLedgerEntry> { Skip = 2, Take = 2 };
        options.AddOrder(new(entry => entry.Name)).AddOrder(new(entry => entry.Rank, OrderDirection.Descending));
        var explicitProjection = await TypedLedgerEntry.ProjectAllPagedAsync(sut, specs, entry => new { entry.Id, entry.Rank }, options);
        projected.IsSuccess.ShouldBeTrue(projected.ToString());
        explicitProjection.IsSuccess.ShouldBeTrue(explicitProjection.ToString());
        projected.Value.ShouldBe(explicitProjection.Value);
        projected.Value.Select(entry => entry.Rank).ShouldBe([10, 30]);
        projected.TotalCount.ShouldBe(4);
        explicitProjection.TotalCount.ShouldBe(projected.TotalCount);
        (await ordered.ProjectAllAsync(entry => entry.Rank)).Value.ShouldBe([20, 15, 10, 30]);
        var empty = await ordered.Skip(20).Take(2).ProjectAllPagedAsync(entry => entry.Id);
        empty.Value.ShouldBeEmpty();
        empty.TotalCount.ShouldBe(4);
        (await basis.CountAsync()).Value.ShouldBe(4);

        if (reader.EntityFrameworkContext is not null)
        {
            commands.Commands.Clear();
            reader.EntityFrameworkContext.ChangeTracker.Clear();
            (await ordered.ProjectAllAsync(entry => entry.Rank)).IsSuccess.ShouldBeTrue();
            var sql = commands.Commands.ShouldHaveSingleItem();
            sql[..sql.IndexOf("FROM", StringComparison.OrdinalIgnoreCase)].ShouldNotContain("Id");
            reader.EntityFrameworkContext.ChangeTracker.Entries<TypedLedgerEntry>().ShouldBeEmpty();

            commands.Commands.Clear();
            var ids = await sut.Provider.FindAllIdsAsync(specs, options);
            ids.Value.ShouldBe(projected.Value.Select(entry => entry.Id));
            sql = commands.Commands.ShouldHaveSingleItem();
            sql[..sql.IndexOf("FROM", StringComparison.OrdinalIgnoreCase)].ShouldNotContain("Rank");
            reader.EntityFrameworkContext.ChangeTracker.Entries<TypedLedgerEntry>().ShouldBeEmpty();
        }
    }

    /// <summary>Compares explicit and generated reads that are vetoed before contacting the provider.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GeneratedQuery_VetoMatchesExplicitRead</code></example>
    [Fact]
    public async Task GeneratedQuery_VetoMatchesExplicitRead()
    {
        var commands = new ContractCommandRecorder();
        await using var database = await ContractDatabase.CreateAsync(provider, fixture, commands);
        await using var reader = database.Open();
        var behavior = new RejectContractRead();
        var sut = reader.Get<TypedLedgerEntry, TypedLedgerEntryId>(behavior);
        commands.Commands.Clear();
        var generated = await TypedLedgerEntry.Query(sut).AtLeastRank(10).ToListAsync();
        var ordinary = await TypedLedgerEntry.FindAllAsync(sut, [new Specification<TypedLedgerEntry>(entry => entry.Rank >= 10)]);
        generated.HasError<ValidationError>().ShouldBeTrue();
        ordinary.HasError<ValidationError>().ShouldBeTrue();
        generated.Errors.ShouldBe(ordinary.Errors);
        behavior.Calls.ShouldBe(2);
        commands.Commands.ShouldBeEmpty();
    }

    /// <summary>Checks that generated and ordinary reads pass cancellation through to the same context.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GeneratedQuery_CancellationMatchesExplicitRead</code></example>
    [Fact]
    public async Task GeneratedQuery_CancellationMatchesExplicitRead()
    {
        var commands = new ContractCommandRecorder();
        await using var database = await ContractDatabase.CreateAsync(provider, fixture, commands);
        await using var reader = database.Open();
        var sut = reader.Get<TypedLedgerEntry, TypedLedgerEntryId>();
        var cancellation = new CancellationToken(canceled: true);
        var specification = new Specification<TypedLedgerEntry>(entry => entry.Rank >= 10);
        commands.Commands.Clear();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TypedLedgerEntry.Query(sut).AtLeastRank(10).ToListAsync(cancellation));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TypedLedgerEntry.FindAllAsync(sut, [specification], cancellationToken: cancellation));
        commands.Commands.ShouldBeEmpty();
        (await TypedLedgerEntry.Query(sut).CountAsync()).Value.ShouldBe(0);
    }

    /// <summary>Verifies that null grouping keys count as one distinct result before paging.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Projection_DistinctNullKeys_RetainOneGroup</code></example>
    [Fact]
    public async Task Projection_DistinctNullKeys_RetainOneGroup()
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        await using (var writer = database.Open())
        {
            var write = writer.Get<TypedLedgerEntry, TypedLedgerEntryId>();
            foreach (var name in new[] { null, "open", null, "open" })
            {
                var inserted = await new TypedLedgerEntry { Id = TypedLedgerEntryId.Create(), Name = name }.InsertAsync(write);
                inserted.IsSuccess.ShouldBeTrue(inserted.ToString());
            }
        }

        await using var reader = database.Open();
        var sut = reader.Get<TypedLedgerEntry, TypedLedgerEntryId>();
        var options = new FindOptions<TypedLedgerEntry> { Distinct = new(entry => entry.Name), Take = 2 };
        var projected = await TypedLedgerEntry.ProjectAllPagedAsync(sut, entry => entry.Name, options);
        projected.IsSuccess.ShouldBeTrue(projected.ToString());
        projected.TotalCount.ShouldBe(2);
        projected.Value.ShouldBe([null, "open"], ignoreOrder: true);
    }

    /// <summary>Checks that automatically assigned identities can be read from a new scope.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Insert_WithoutKey_AssignsPersistentIdentity</code></example>
    [Fact]
    public async Task Insert_WithoutKey_AssignsPersistentIdentity()
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        var entry = new ContractEntry { Amount = 7 };
        await using (var writer = database.Open())
        {
            var sut = writer.Get<ContractEntry, Guid>();
            (await entry.UpdateAsync(sut)).HasError<NotFoundError>().ShouldBeTrue();
            (await entry.InsertAsync(sut)).IsSuccess.ShouldBeTrue();
            entry.Id.ShouldNotBe(Guid.Empty);
        }

        await using var reader = database.Open();
        (await reader.Get<ContractEntry, Guid>().Provider.FindOneAsync(entry.Id)).Value.Amount.ShouldBe(7);
    }

    /// <summary>Checks persisted audit identity across insert, update, and detached upsert.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Audit_DetachedUpsert_PreservesCreator</code></example>
    [Fact]
    public async Task Audit_DetachedUpsert_PreservesCreator()
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        var id = Guid.NewGuid();
        await using (var writer = database.Open())
        {
            var sut = writer.Get<AuditedContractEntry, Guid>(new ActiveEntityAuditStateBehavior<AuditedContractEntry>(new()
            {
                AuditUserIdentity = "creator"
            }));
            (await new AuditedContractEntry { Id = id }.InsertAsync(sut)).IsSuccess.ShouldBeTrue();
        }

        await using (var writer = database.Open())
        {
            var sut = writer.Get<AuditedContractEntry, Guid>(new ActiveEntityAuditStateBehavior<AuditedContractEntry>(new()
            {
                AuditUserIdentity = "editor"
            }));
            var detached = new AuditedContractEntry { Id = id };
            (await detached.UpsertAsync(sut)).Value.action.ShouldBe(RepositoryActionResult.Updated);
        }

        await using var reader = database.Open();
        var persisted = (await reader.Get<AuditedContractEntry, Guid>().Provider.FindOneAsync(id)).Value;
        persisted.AuditState.CreatedBy.ShouldBe("creator");
        persisted.AuditState.UpdatedBy.ShouldBe("editor");
    }

    /// <summary>Checks stored audit transitions and retained deletion across provider scopes.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~AuditAndSoftDelete_PersistsActorAndRetainsRecord</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AuditAndSoftDelete_PersistsActorAndRetainsRecord(bool byId)
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        var id = Guid.NewGuid();
        await using (var writer = database.Open())
        {
            var sut = writer.Get<AuditSoftDeleteEntry, Guid>(AuditActor("creator"));
            (await new AuditSoftDeleteEntry { Id = id }.UpsertAsync(sut)).Value.action.ShouldBe(RepositoryActionResult.Inserted);
        }

        await using (var writer = database.Open())
        {
            var sut = writer.Get<AuditSoftDeleteEntry, Guid>(AuditActor("editor"));
            (await new AuditSoftDeleteEntry { Id = id }.UpsertAsync(sut)).Value.action.ShouldBe(RepositoryActionResult.Updated);
            var transaction = await sut.Provider.BeginTransactionAsync();
            transaction.IsSuccess.ShouldBeTrue(transaction.ToString());
            await transaction.Value.ExecuteScopedAsync(async () =>
            {
                var deletion = await AuditSoftDeleteEntry.DeleteAsync(sut, id);
                deletion.IsSuccess.ShouldBeTrue(deletion.ToString());
            });
            (await sut.Provider.RollbackAsync()).IsSuccess.ShouldBeTrue();
        }

        DateTimeOffset created;
        await using (var writer = database.Open())
        {
            var sut = writer.Get<AuditSoftDeleteEntry, Guid>(AuditActor("operator"));
            var before = await AuditSoftDeleteEntry.FindOneAsync(sut, id);
            before.IsSuccess.ShouldBeTrue(before.ToString());
            before.Value.AuditState.CreatedBy.ShouldBe("creator");
            before.Value.AuditState.UpdatedBy.ShouldBe("editor");
            before.Value.AuditState.UpdatedDate.ShouldNotBeNull();
            before.Value.AuditState.DeletedDate.ShouldBeNull();
            created = before.Value.AuditState.CreatedDate;
            var deleted = byId ? await AuditSoftDeleteEntry.DeleteAsync(sut, id) : await before.Value.DeleteAsync(sut);
            deleted.IsSuccess.ShouldBeTrue(deleted.ToString());
        }

        await using var reader = database.Open();
        var verification = reader.Get<AuditSoftDeleteEntry, Guid>(AuditActor("reader"));
        (await AuditSoftDeleteEntry.ExistsAsync(verification, id)).Value.ShouldBeFalse();
        var retained = await reader.ReadAuditEntryAsync(id);
        retained.ShouldNotBeNull();
        retained.AuditState.Deleted.ShouldBe(true);
        retained.AuditState.CreatedBy.ShouldBe("creator");
        retained.AuditState.CreatedDate.ShouldBe(created);
        retained.AuditState.DeletedBy.ShouldBe("operator");
        retained.AuditState.DeletedDate.ShouldNotBeNull();

        (await new AuditSoftDeleteEntry().InsertAsync(verification)).IsSuccess.ShouldBeTrue();
        (await AuditSoftDeleteEntry.CountAsync(verification)).Value.ShouldBe(1);
        (await verification.Provider.FindAllAsync()).Value.Count().ShouldBe(1);
        (await verification.Provider.FindAllIdsAsync()).Value.ShouldNotContain(id);
        (await verification.Provider.ProjectAllAsync(entry => entry.Id)).Value.ShouldNotContain(id);
        var page = await verification.Provider.ProjectAllPagedAsync(entry => entry.Id, new FindOptions<AuditSoftDeleteEntry> { Take = 1 });
        page.TotalCount.ShouldBe(1);
        page.Value.ShouldNotContain(id);
        (await new AuditSoftDeleteEntry { Id = id }.UpsertAsync(verification)).HasError<NotFoundError>().ShouldBeTrue();

        retained.AuditState.SetUndeleted();
        (await retained.UpdateAsync(verification)).IsSuccess.ShouldBeTrue();
        (await AuditSoftDeleteEntry.ExistsAsync(verification, id)).Value.ShouldBeTrue();

        static ActiveEntityAuditStateBehavior<AuditSoftDeleteEntry> AuditActor(string actor) =>
            new(new() { AuditUserIdentity = actor, SoftDeleteEnabled = true });
    }

    /// <summary>Checks null inputs and malformed IDs without changing stored data.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~InvalidInputs_DoNotModifyStorage</code></example>
    [Fact]
    public async Task InvalidInputs_DoNotModifyStorage()
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        var id = (await SeedAsync(database, 1)).Single();
        await using var writer = database.Open();
        var sut = writer.Get<ContractEntry, Guid>().Provider;

        (await sut.InsertAsync(null)).IsFailure.ShouldBeTrue();
        (await sut.UpdateAsync(null)).IsFailure.ShouldBeTrue();
        (await sut.UpsertAsync(null)).IsFailure.ShouldBeTrue();
        (await sut.DeleteAsync(null)).IsFailure.ShouldBeTrue();
        (await sut.FindOneAsync("invalid-guid")).IsFailure.ShouldBeTrue();
        (await sut.ExistsAsync("invalid-guid")).IsFailure.ShouldBeTrue();
        (await sut.FindAllIdsAsync()).Value.ShouldBe([id]);
    }

    /// <summary>Checks that find options and filter models load an existing reference without reinserting it.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Include_ExistingReference_LoadsWithoutReinserting</code></example>
    [Fact]
    public async Task Include_ExistingReference_LoadsWithoutReinserting()
    {
        await using var database = await ContractDatabase.CreateAsync(provider, fixture);
        var reference = new LedgerItem<Guid> { Id = Guid.NewGuid(), Name = "existing-reference" };
        await using (var writer = database.Open())
        {
            (await reference.InsertAsync(writer.Get<LedgerItem<Guid>, Guid>())).IsSuccess.ShouldBeTrue();
        }

        var owner = new ContractEntry { Id = Guid.NewGuid(), ReferenceId = reference.Id, Reference = reference };
        await using (var writer = database.Open())
        {
            (await owner.InsertAsync(writer.Get<ContractEntry, Guid>())).IsSuccess.ShouldBeTrue();
        }

        await using var reader = database.Open();
        var sut = reader.Get<ContractEntry, Guid>();
        var filter = FilterModelBuilder.For<ContractEntry>(new FilterModel())
            .AddFilter(e => e.Id, FilterOperator.Equal, owner.Id.ToString())
            .AddInclude(e => e.Reference)
            .Build();
        var filtered = await ContractEntry.FindOneAsync(sut, filter);
        filtered.ShouldBeSuccess();
        filtered.Value.Reference.Id.ShouldBe(reference.Id);
        filtered.Value.Reference.Name.ShouldBe(reference.Name);

        var loaded = await sut.Provider.FindOneAsync(owner.Id, new FindOptions<ContractEntry>(includeExpression: e => e.Reference));
        loaded.IsSuccess.ShouldBeTrue(loaded.ToString());
        loaded.Value.Reference.Id.ShouldBe(reference.Id);
        loaded.Value.Reference.Name.ShouldBe("existing-reference");
        (await reader.Get<LedgerItem<Guid>, Guid>().Provider.CountAsync()).Value.ShouldBe(1);
    }

    private static async Task<Guid[]> SeedAsync(ContractDatabase database, params int[] amounts)
    {
        await using var writer = database.Open();
        var sut = writer.Get<ContractEntry, Guid>();
        var entries = amounts.Select(amount => new ContractEntry { Id = Guid.NewGuid(), Amount = amount }).ToArray();
        foreach (var entry in entries)
        {
            (await entry.InsertAsync(sut)).IsSuccess.ShouldBeTrue();
        }

        return entries.Select(entry => entry.Id).ToArray();
    }

    private static async Task VerifyIdAsync<TEntity, TId>(ContractDatabase database, ContractCommandRecorder commands,
        Func<TEntity> recreate, TId missingId, Func<TEntity, string> readLabel, Action<TEntity, string> setLabel)
        where TEntity : ActiveEntity<TEntity, TId>, new()
    {
        var entity = recreate();
        await using (var writer = database.Open())
        {
            (await entity.InsertAsync(writer.Get<TEntity, TId>())).IsSuccess.ShouldBeTrue();
        }

        var id = recreate().Id;
        await using (var reader = database.Open())
        {
            var sut = reader.Get<TEntity, TId>();
            commands.Commands.Clear();
            commands.ParameterCounts.Clear();
            (await ActiveEntity<TEntity, TId>.ExistsAsync(sut, id)).Value.ShouldBeTrue();
            (await ActiveEntity<TEntity, TId>.ExistsAsync(sut, missingId)).Value.ShouldBeFalse();
            if (reader.EntityFrameworkContext is not null)
            {
                commands.Commands.Count.ShouldBe(2);
                commands.Commands[0].ShouldBe(commands.Commands[1]);
                commands.Commands[0].ShouldContain("EXISTS", Case.Insensitive);
                commands.ParameterCounts.ShouldBe([1, 1]);
                reader.EntityFrameworkContext.ChangeTracker.Entries<TEntity>().ShouldBeEmpty();
            }

            var loaded = await ActiveEntity<TEntity, TId>.FindOneAsync(sut, id);
            loaded.IsSuccess.ShouldBeTrue(loaded.ToString());
            loaded.Value.Id.ShouldBe(id);
            (await ActiveEntity<TEntity, TId>.FindOneAsync(sut, missingId)).HasError<NotFoundError>().ShouldBeTrue();
            (await sut.Provider.FindAllIdsPagedAsync()).Value.ShouldBe([id]);
            (await recreate().InsertAsync(sut)).HasError<ConflictError>().ShouldBeTrue();
            (await ActiveEntity<TEntity, TId>.ExistsAsync(sut, HandwrittenStringLedgerEntryId.Create("ledger-17"))).IsFailure.ShouldBeTrue();

            setLabel(loaded.Value, "updated");
            (await loaded.Value.UpdateAsync(sut)).IsSuccess.ShouldBeTrue();
        }

        await using (var writer = database.Open())
        {
            var sut = writer.Get<TEntity, TId>();
            var loaded = (await ActiveEntity<TEntity, TId>.FindOneAsync(sut, id)).Value;
            readLabel(loaded).ShouldBe("updated");
            setLabel(loaded, "upserted");
            (await loaded.UpsertAsync(sut)).Value.action.ShouldBe(RepositoryActionResult.Updated);
        }

        await using (var writer = database.Open())
        {
            var sut = writer.Get<TEntity, TId>();
            readLabel((await ActiveEntity<TEntity, TId>.FindOneAsync(sut, id)).Value).ShouldBe("upserted");
            (await ActiveEntity<TEntity, TId>.DeleteAsync(sut, id)).IsSuccess.ShouldBeTrue();
            (await recreate().UpsertAsync(sut)).Value.action.ShouldBe(RepositoryActionResult.Inserted);
        }

        await using var verification = database.Open();
        var verified = verification.Get<TEntity, TId>();
        (await verified.Provider.FindAllIdsAsync()).Value.ShouldBe([id]);
        readLabel((await ActiveEntity<TEntity, TId>.FindOneAsync(verified, id)).Value).ShouldBeNull();
    }

    private static ActiveEntityAuditStateBehavior<Customer> CustomerAudit(string actor) => new(new() { AuditUserIdentity = actor });

    private static async Task<CustomerId> SeedCustomerAsync(ContractDatabase database, Order[] orders, Review[] reviews)
    {
        await using var writer = database.Open();
        var context = writer.Get<Customer, CustomerId>();
        var customer = new Customer { FirstName = "Ada", LastName = "Reed", Email = EmailAddressStub.Create("ada@example.com") };
        var inserted = await customer.InsertAsync(context);
        inserted.IsSuccess.ShouldBeTrue(inserted.ToString());

        foreach (var order in orders)
        {
            order.CustomerId = customer.Id;
            customer.Orders.Add(order);
        }

        foreach (var review in reviews)
        {
            review.CustomerId = customer.Id;
            customer.Reviews.Add(review);
        }

        var updated = await customer.UpdateAsync(context);
        updated.IsSuccess.ShouldBeTrue(updated.ToString());
        return customer.Id;
    }

    /// <summary>Represents a versioned and soft-deletable record for the shared tests.</summary>
    /// <example><code>var entry = new ContractEntry { Id = Guid.NewGuid(), Amount = 42 };</code></example>
    public class ContractEntry : ActiveEntity<ContractEntry, Guid>, IConcurrency, ISoftDeletable
    {
        /// <summary>Gets or sets the amount used to verify persisted values and ordering.</summary>
        /// <example><code>entry.Amount = 42;</code></example>
        public int Amount { get; set; }

        /// <summary>Gets or sets the identifier of an existing related record.</summary>
        /// <example><code>entry.ReferenceId = reference.Id;</code></example>
        public Guid? ReferenceId { get; set; }

        /// <summary>Gets or sets the related record that can be loaded explicitly.</summary>
        /// <example><code>entry.Reference = reference;</code></example>
        public LedgerItem<Guid> Reference { get; set; }

        /// <inheritdoc />
        public Guid ConcurrencyVersion { get; set; }

        /// <inheritdoc />
        public bool? Deleted { get; private set; }

        /// <inheritdoc />
        public void SetDeleted(bool value = true) => this.Deleted = value;
    }

    /// <summary>Provides a common model for audit-state assertions.</summary>
    /// <example><code>var entry = new AuditedContractEntry { Id = Guid.NewGuid() };</code></example>
    public class AuditedContractEntry : ActiveEntity<AuditedContractEntry, Guid>, IAuditable
    {
        /// <inheritdoc />
        public AuditState AuditState { get; set; } = new();
    }

    /// <summary>Combines independent audit and soft-delete markers for persistence qualification.</summary>
    /// <example><code>var entry = new AuditSoftDeleteEntry { Id = Guid.NewGuid() };</code></example>
    public class AuditSoftDeleteEntry : ActiveEntity<AuditSoftDeleteEntry, Guid>, IAuditable
    {
        /// <inheritdoc />
        public AuditState AuditState { get; set; } = new();

    }

    private sealed class ContractCommandRecorder : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public List<int> ParameterCounts { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            this.Commands.Add(command.CommandText);
            this.ParameterCounts.Add(command.Parameters.Count);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            this.Commands.Add(command.CommandText);
            this.ParameterCounts.Add(command.Parameters.Count);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class RejectContractRead : ActiveEntityBehaviorBase<TypedLedgerEntry>
    {
        private readonly Result rejection = Result.Failure(new ValidationError("Rejected read"));

        public int Calls { get; private set; }

        public override Task<Result> BeforeFindAllAsync(IFindOptions<TypedLedgerEntry> options, CancellationToken cancellationToken = default)
        {
            this.Calls++;
            return Task.FromResult(this.rejection);
        }
    }

    private sealed class RejectContractWrite(string protectedValue) : ActiveEntityBehaviorBase<ContractEntry>
    {
        public override Task<Result> BeforeInsertAsync(ContractEntry entity, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Failure(new ValidationError(protectedValue)));
    }

    private sealed class ContractDatabase(DbContextOptions<ContractContext> options, LiteDbActiveEntityTestHost liteDb,
        DirectoryInfo directory, ServiceProvider memory = null) : IAsyncDisposable
    {
        public static async Task<ContractDatabase> CreateAsync(string provider, DomainModelPersistenceFixture fixture, IInterceptor interceptor = null)
        {
            if (provider == InMemory)
            {
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddActiveEntity(configuration =>
                {
                    configuration.For<ContractEntry, Guid>().UseInMemoryProvider();
                    configuration.For<AuditedContractEntry, Guid>().UseInMemoryProvider();
                    configuration.For<AuditSoftDeleteEntry, Guid>().UseInMemoryProvider();
                    configuration.For<Customer, CustomerId>().UseInMemoryProvider();
                    configuration.For<Order, OrderId>().UseInMemoryProvider();
                    configuration.For<EnumContractEntry, Guid>().UseInMemoryProvider();
                    configuration.For<Book, Guid>().UseInMemoryProvider();
                    configuration.For<LedgerItem<Guid>, Guid>().UseInMemoryProvider();
                    configuration.For<TypedLedgerEntry, TypedLedgerEntryId>().UseInMemoryProvider();
                    configuration.For<IntegerLedgerEntry, IntegerLedgerEntryId>().UseInMemoryProvider();
                    configuration.For<LongLedgerEntry, LongLedgerEntryId>().UseInMemoryProvider();
                    configuration.For<StringLedgerEntry, StringLedgerEntryId>().UseInMemoryProvider();
                });

                return new ContractDatabase(null, null, null, services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true }));
            }

            if (provider == "LiteDb")
            {
                return new ContractDatabase(null, new LiteDbActiveEntityTestHost(
                    configureDatabase: options => options.ConfigureMapper = mapper =>
                    {
                        mapper.Entity<ContractEntry>().DbRef(entry => entry.Reference, "references");
                        mapper.Entity<AuditSoftDeleteEntry>().Field(entry => entry.AuditState, "audit");
                        mapper.Entity<AuditState>().Field(audit => audit.Deleted, "is_deleted");
                        mapper.RegisterType<Currency>(currency => currency.Code, value => Currency.Create(value.AsString));
                        mapper.RegisterType<OrderStatus>(status => status.Id, value => OrderStatus.FromId(value.AsInt32));
                        mapper.RegisterType<ContractLane>(lane => lane.Id, value => ContractLane.FromId<ContractLane>(value.AsString));
                        mapper.RegisterType<ContractPriority>(priority => priority.Id, value => ContractPriority.FromId<ContractPriority>(value.AsInt32));
                        mapper.Entity<Order>().Ignore(order => order.Customer);
                        mapper.Entity<OrderBook>().Ignore(line => line.Order).Ignore(line => line.Book);
                        mapper.Entity<Book>().Ignore(book => book.OrderBooks).Ignore(book => book.Author).Ignore(book => book.Supplier);
                        mapper.Entity<Review>().Ignore(review => review.Customer).Ignore(review => review.Book);
                    },
                    configureServices: services => services.AddActiveEntity(configuration =>
                    {
                        configuration.For<ContractEntry, Guid>().UseLiteDbProvider();
                        configuration.For<AuditedContractEntry, Guid>().UseLiteDbProvider();
                        configuration.For<AuditSoftDeleteEntry, Guid>().UseLiteDbProvider(settings => settings.CollectionName = "audit_contract");
                        configuration.For<Customer, CustomerId>().UseLiteDbProvider();
                        configuration.For<Order, OrderId>().UseLiteDbProvider();
                        configuration.For<EnumContractEntry, Guid>().UseLiteDbProvider();
                        configuration.For<Book, Guid>().UseLiteDbProvider();
                    })), null);
            }

            var builder = new DbContextOptionsBuilder<ContractContext>();
            DirectoryInfo directory = null;
            switch (provider)
            {
                case "SqlServer":
                    builder = new DbContextOptionsBuilder<ContractContext>(fixture.CreateOptions<ContractContext>(DomainModelProvider.SqlServer));
                    break;
                case "PostgreSql":
                    builder = new DbContextOptionsBuilder<ContractContext>(fixture.CreateOptions<ContractContext>(DomainModelProvider.PostgreSql));
                    break;
                case "Sqlite":
                    directory = Directory.CreateTempSubdirectory("activeentity-contract-");
                    builder.UseSqlite($"Data Source={Path.Combine(directory.FullName, "contract.db")};Pooling=False");
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(provider), provider, "Unknown provider.");
            }

            if (interceptor is not null)
            {
                builder.AddInterceptors(interceptor);
            }

            var database = new ContractDatabase(builder.Options, null, directory);
            try
            {
                await using var context = new ContractContext(builder.Options);
                await context.Database.EnsureCreatedAsync();
                return database;
            }
            catch
            {
                await database.DisposeAsync();
                throw;
            }
        }

        public ContractSession Open() => options is not null
            ? new ContractSession(new ContractContext(options), null)
            : new ContractSession(null, (liteDb?.Services ?? memory).CreateAsyncScope());

        public async ValueTask DisposeAsync()
        {
            if (liteDb is not null)
            {
                await liteDb.DisposeAsync();
                return;
            }

            if (memory is not null)
            {
                await memory.DisposeAsync();
                return;
            }

            try
            {
                await using var context = new ContractContext(options);
                await context.Database.EnsureDeletedAsync();
            }
            finally
            {
                directory?.Delete(true);
            }
        }
    }

    private sealed class ContractSession(ContractContext context, AsyncServiceScope? scope) : IAsyncDisposable
    {
        /// <summary>Gets the EF Core context for checking relational child rows.</summary>
        /// <example><code>var orders = session.EntityFrameworkContext.Set&lt;Order&gt;();</code></example>
        public ContractContext EntityFrameworkContext => context;

        private readonly List<IDisposable> deletionScopes = [];

        public ActiveEntityContext<TEntity, TId> Get<TEntity, TId>(params IActiveEntityBehavior<TEntity>[] behaviors)
            where TEntity : ActiveEntity<TEntity, TId> =>
            this.Configure(context is not null
                ? new EntityFrameworkActiveEntityProvider<TEntity, TId, ContractContext>(context)
                : scope.Value.ServiceProvider.GetRequiredService<IActiveEntityEntityProvider<TEntity, TId>>(), behaviors);

        private ActiveEntityContext<TEntity, TId> Configure<TEntity, TId>(IActiveEntityEntityProvider<TEntity, TId> provider,
            IActiveEntityBehavior<TEntity>[] behaviors) where TEntity : ActiveEntity<TEntity, TId>
        {
            var selected = behaviors.ToList();
            if (!selected.OfType<IActiveEntityDeletionPolicySource>().Any())
            {
                var behaviorType = typeof(IAuditable).IsAssignableFrom(typeof(TEntity))
                    ? typeof(ActiveEntityAuditStateBehavior<>)
                    : typeof(ISoftDeletable).IsAssignableFrom(typeof(TEntity)) ? typeof(ActiveEntitySoftDeleteBehavior<>) : null;
                if (behaviorType is not null)
                {
                    selected.Add((IActiveEntityBehavior<TEntity>)Activator.CreateInstance(behaviorType.MakeGenericType(typeof(TEntity)), [null]));
                }
            }

            var result = new ActiveEntityContext<TEntity, TId>(provider, selected);
            // Direct provider assertions intentionally run beneath this explicit test-owned policy.
            this.deletionScopes.Add(ActiveEntityDeletionScope.Enter(provider, result.DeletionPolicy));
            return result;
        }

        /// <summary>Gets the customer provider with collection merging when using a detached EF Core graph.</summary>
        /// <example><code>var customer = session.GetCustomer(mergeDetachedCollections: true);</code></example>
        public ActiveEntityContext<Customer, CustomerId> GetCustomer(bool mergeDetachedCollections, params IActiveEntityBehavior<Customer>[] behaviors) =>
            context is not null && mergeDetachedCollections
                ? this.Configure(new EntityFrameworkActiveEntityProvider<Customer, CustomerId, ContractContext>(context, options => options.GenericMergeStrategy()), behaviors)
                : this.Get<Customer, CustomerId>(behaviors);

        public async Task<AuditSoftDeleteEntry> ReadAuditEntryAsync(Guid id)
        {
            if (context is not null)
            {
                return await context.Set<AuditSoftDeleteEntry>().IgnoreQueryFilters().SingleAsync(entry => entry.Id == id);
            }

            var services = scope.Value.ServiceProvider;
            if (services.GetKeyedService<LiteDbDatabaseSession>("default") is { } session)
            {
                var stored = await session.ExecuteAsync(async () => Result<AuditSoftDeleteEntry>.Success(await session.NativeAsync(database =>
                    database.GetCollection<AuditSoftDeleteEntry>("audit_contract").FindById(id))), false);
                return stored.Value;
            }

            var options = services.GetRequiredService<ActiveEntityInMemoryProviderOptions<AuditSoftDeleteEntry>>();
            return options.Context.TryGet(id, out var entry) ? entry : null;
        }

        public ValueTask DisposeAsync()
        {
            for (var index = this.deletionScopes.Count - 1; index >= 0; index--) this.deletionScopes[index].Dispose();
            return context is not null ? context.DisposeAsync() : scope.Value.DisposeAsync();
        }
    }

    /// <summary>Maps the shared test entities for the three EF Core providers.</summary>
    /// <example><code>await using var context = new ContractContext(options);</code></example>
    public sealed class ContractContext(DbContextOptions<ContractContext> options) : DbContext(options)
    {
        /// <inheritdoc />
        protected override void OnModelCreating(ModelBuilder builder)
        {
            var contract = Configure<ContractEntry, Guid>(builder);
            contract.Property(entry => entry.Id).ValueGeneratedOnAdd();
            contract.Property(entry => entry.ConcurrencyVersion).IsConcurrencyToken();
            contract.HasOne(entry => entry.Reference).WithMany().HasForeignKey(entry => entry.ReferenceId);
            Configure<LedgerItem<Guid>, Guid>(builder);
            Configure<AuditedContractEntry, Guid>(builder).OwnsOneAuditState();
            var audited = Configure<AuditSoftDeleteEntry, Guid>(builder);
            audited.OwnsOneAuditState();
            Configure<TypedLedgerEntry, TypedLedgerEntryId>(builder).Property(entry => entry.Id)
                .HasConversion(id => id.Value, value => TypedLedgerEntryId.Create(value));
            Configure<IntegerLedgerEntry, IntegerLedgerEntryId>(builder).Property(entry => entry.Id)
                .HasConversion(id => id.Value, value => IntegerLedgerEntryId.Create(value));
            Configure<LongLedgerEntry, LongLedgerEntryId>(builder).Property(entry => entry.Id)
                .HasConversion(id => id.Value, value => LongLedgerEntryId.Create(value));
            Configure<StringLedgerEntry, StringLedgerEntryId>(builder).Property(entry => entry.Id)
                .HasConversion(id => id.Value, value => StringLedgerEntryId.Create(value)).HasMaxLength(100);

            var enumEntry = Configure<EnumContractEntry, Guid>(builder);
            enumEntry.Property(e => e.Lane).HasConversion(new EnumerationConverter<string, string, ContractLane>()).IsRequired();
            enumEntry.Property(e => e.Priority).HasConversion(new EnumerationConverter<string, ContractPriority>()).IsRequired();

            var customer = Configure<Customer, CustomerId>(builder);
            customer.Property(entry => entry.Id).ValueGeneratedOnAdd()
                .HasConversion(id => id.Value, value => CustomerId.Create(value));
            customer.Property(entry => entry.ConcurrencyVersion).IsConcurrencyToken();
            customer.OwnsOne(entry => entry.Email);
            customer.OwnsOneAuditState();
            customer.HasMany(entry => entry.Orders).WithOne(order => order.Customer)
                .HasForeignKey(order => order.CustomerId).IsRequired().OnDelete(DeleteBehavior.Cascade);
            customer.HasMany(entry => entry.Reviews).WithOne(review => review.Customer)
                .HasForeignKey(review => review.CustomerId).IsRequired().OnDelete(DeleteBehavior.Cascade);
            customer.Navigation(entry => entry.Orders).AutoInclude();
            customer.Navigation(entry => entry.Reviews).AutoInclude();

            var order = Configure<Order, OrderId>(builder);
            order.Property(entry => entry.Id).HasConversion(id => id.Value, value => OrderId.Create(value));
            order.Property(entry => entry.Status).HasConversion(status => status.Id, value => OrderStatus.FromId(value));
            order.Property(entry => entry.Currency).HasConversion(currency => currency.Code, value => Currency.Create(value));
            order.Property(entry => entry.Subtotal).HasPrecision(18, 2);
            order.Property(entry => entry.Shipping).HasPrecision(18, 2);
            order.Property(entry => entry.Tax).HasPrecision(18, 2);
            order.OwnsOneAuditState();

            var orderBook = builder.Entity<OrderBook>();
            orderBook.HasKey(line => new { line.OrderId, line.BookId });
            orderBook.HasOne(line => line.Order).WithMany(entry => entry.OrderBooks)
                .HasForeignKey(line => line.OrderId).OnDelete(DeleteBehavior.Cascade);
            orderBook.HasOne(line => line.Book).WithMany(book => book.OrderBooks)
                .HasForeignKey(line => line.BookId).OnDelete(DeleteBehavior.Restrict);
            orderBook.Property(line => line.UnitPrice).HasPrecision(18, 2);
            order.Navigation(entry => entry.OrderBooks).AutoInclude();

            var book = Configure<Book, Guid>(builder);
            book.Ignore(entry => entry.Author);
            book.Ignore(entry => entry.Supplier);
            book.Property(entry => entry.Price).HasPrecision(18, 2);
            book.OwnsOneAuditState();

            var review = Configure<Review, Guid>(builder);
            review.Ignore(entry => entry.Book);
            review.OwnsOneAuditState();
        }

        private static EntityTypeBuilder<TEntity> Configure<TEntity, TId>(ModelBuilder builder)
            where TEntity : ActiveEntity<TEntity, TId>
        {
            var entity = builder.Entity<TEntity>();
            entity.Ignore(row => row.DomainEvents);
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).ValueGeneratedNever();
            return entity;
        }
    }
}

/// <summary>Defines the named query filters and ordering used in the provider contract.</summary>
/// <example><code>var open = TypedLedgerEntry.Query(context).AtLeastRank(10).ExcludingGroup("closed");</code></example>
public static class ContractNamedQueries
{
    /// <summary>Keeps entries at or above the specified rank.</summary>
    /// <example><code>var important = query.AtLeastRank(10);</code></example>
    public static ActiveEntityQueryBase<TypedLedgerEntry, TypedLedgerEntryId> AtLeastRank(
        this ActiveEntityQueryBase<TypedLedgerEntry, TypedLedgerEntryId> query, int rank) => query.Where(entry => entry.Rank >= rank);

    /// <summary>Excludes one entry group by name.</summary>
    /// <example><code>var visible = query.ExcludingGroup("closed");</code></example>
    public static ActiveEntityQueryBase<TypedLedgerEntry, TypedLedgerEntryId> ExcludingGroup(
        this ActiveEntityQueryBase<TypedLedgerEntry, TypedLedgerEntryId> query, string group) => query.Where(entry => entry.Name != group);

    /// <summary>Adds ascending group order.</summary>
    /// <example><code>var grouped = query.ByGroup();</code></example>
    public static ActiveEntityQueryBase<TypedLedgerEntry, TypedLedgerEntryId> ByGroup(
        this ActiveEntityQueryBase<TypedLedgerEntry, TypedLedgerEntryId> query) => query.OrderBy(entry => entry.Name);

    /// <summary>Adds descending rank order after any existing ordering.</summary>
    /// <example><code>var ranked = query.ByGroup().HighestRankFirst();</code></example>
    public static ActiveEntityQueryBase<TypedLedgerEntry, TypedLedgerEntryId> HighestRankFirst(
        this ActiveEntityQueryBase<TypedLedgerEntry, TypedLedgerEntryId> query) => query.OrderByDescending(entry => entry.Rank);

}

/// <summary>Runs the shared ActiveEntity contract on SQL Server.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~SqlServerActiveEntityProviderContractTests</code></example>
[Collection(nameof(DomainModelPersistenceCollection))]
public sealed class SqlServerActiveEntityProviderContractTests(DomainModelPersistenceFixture fixture)
    : ActiveEntityProviderContractTests("SqlServer", fixture);

/// <summary>Runs the shared ActiveEntity contract on PostgreSQL.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~PostgreSqlActiveEntityProviderContractTests</code></example>
[Collection(nameof(DomainModelPersistenceCollection))]
public sealed class PostgreSqlActiveEntityProviderContractTests(DomainModelPersistenceFixture fixture)
    : ActiveEntityProviderContractTests("PostgreSql", fixture);

/// <summary>Runs the shared ActiveEntity contract on SQLite.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~SqliteActiveEntityProviderContractTests</code></example>
public sealed class SqliteActiveEntityProviderContractTests()
    : ActiveEntityProviderContractTests("Sqlite");

/// <summary>Runs the shared ActiveEntity contract on LiteDB.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~LiteDbActiveEntityProviderContractTests</code></example>
[Collection(nameof(LiteDbActiveEntityTestCollection))]
public sealed class LiteDbActiveEntityProviderContractTests()
    : ActiveEntityProviderContractTests("LiteDb");

/// <summary>Runs the shared ActiveEntity contract on the DevKit in-memory provider.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~InMemoryActiveEntityProviderContractTests</code></example>
public sealed class InMemoryActiveEntityProviderContractTests()
    : ActiveEntityProviderContractTests("InMemory");

/// <summary>Qualifies the transaction policy with SQL Server's retrying execution strategy.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~SqlServerActiveEntityTransactionQualificationTests</code></example>
[Collection(nameof(ActiveEntityTestEnvironmentCollection))]
public sealed class SqlServerActiveEntityTransactionQualificationTests(TestEnvironmentFixture fixture)
{
    /// <summary>Verifies that either helper rejects automatic replay before calling application code.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~RetryingStrategy_RejectsBothTransactionDelegates</code></example>
    [Fact]
    public async Task RetryingStrategy_RejectsBothTransactionDelegates()
    {
        var options = new DbContextOptionsBuilder<ActiveEntityProviderContractTests.ContractContext>()
            .UseSqlServer(fixture.CreateSqlConnectionString($"ActiveEntityRetry_{Guid.NewGuid():N}"),
                sql => sql.EnableRetryOnFailure());
        await using var database = new ActiveEntityProviderContractTests.ContractContext(options.Options);
        var provider = new EntityFrameworkActiveEntityProvider<ActiveEntityProviderContractTests.ContractEntry, Guid,
            ActiveEntityProviderContractTests.ContractContext>(database);
        var sut = new ActiveEntityContext<ActiveEntityProviderContractTests.ContractEntry, Guid>(provider, []);
        var called = false;
        var untyped = await ActiveEntityProviderContractTests.ContractEntry.WithTransactionAsync(sut, _ =>
        {
            called = true;
            return Task.FromResult(Result.Success());
        });
        var typed = await ActiveEntityProviderContractTests.ContractEntry.WithTransactionAsync<int>(sut, _ =>
        {
            called = true;
            return Task.FromResult(Result<int>.Success(1));
        });
        called.ShouldBeFalse();
        untyped.HasError<InvalidOperationError>().ShouldBeTrue();
        typed.HasError<InvalidOperationError>().ShouldBeTrue();
        database.Database.CurrentTransaction.ShouldBeNull();
    }
}
