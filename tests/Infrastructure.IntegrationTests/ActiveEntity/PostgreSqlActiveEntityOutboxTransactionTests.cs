// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.ActiveEntity;

using System.Transactions;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Outbox;
using BridgingIT.DevKit.Infrastructure.EntityFramework;
using Microsoft.EntityFrameworkCore;
using Npgsql;

/// <summary>Verifies the ActiveEntity outbox contract with PostgreSQL transaction enlistment.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~PostgreSqlActiveEntityOutboxTransactionTests</code></example>
[Collection(nameof(ActiveEntityTestEnvironmentCollection))]
public sealed class PostgreSqlActiveEntityOutboxTransactionTests(TestEnvironmentFixture fixture)
{
    /// <summary>Checks that external transactions are rejected before writes or event acknowledgement.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Outbox_ExternalTransaction_PreservesPendingEvent</code></example>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Outbox_ExternalTransaction_PreservesPendingEvent(bool enlistExplicitly, bool publishBefore)
    {
        var options = new DbContextOptionsBuilder<OutboxContext>()
            .UseNpgsql(fixture.CreatePostgresConnectionString($"ActiveEntityOutbox_{Guid.NewGuid():N}")).Options;
        await using var schema = new OutboxContext(options);
        await schema.Database.EnsureCreatedAsync();
        try
        {
            var queue = Substitute.For<IOutboxDomainEventQueue>();
            using (var transaction = enlistExplicitly ? new CommittableTransaction() : null)
            using (var scope = enlistExplicitly ? null : new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
            {
                await using var database = new OutboxContext(options);
                await database.Database.OpenConnectionAsync();
                if (enlistExplicitly)
                {
                    database.Database.EnlistTransaction(transaction);
                }

                var provider = new EntityFrameworkActiveEntityProvider<OutboxEntry, Guid, OutboxContext>(database);
                var behavior = new ActiveEntityDomainEventOutboxPublishingBehavior<OutboxEntry, Guid, OutboxContext>(database,
                    eventQueue: queue,
                    outboxOptions: new() { ProcessingMode = OutboxDomainEventProcessMode.Immediate },
                    options: new() { PublishBefore = publishBefore });
                var sut = new ActiveEntityContext<OutboxEntry, Guid>(provider, [behavior]);
                var entry = new OutboxEntry();
                var pending = new PersonDomainEventStub(DateTime.UtcNow.Ticks);
                entry.RegisterDomainEvent(pending);

                var result = await entry.InsertAsync(sut);

                result.HasError<InvalidOperationError>().ShouldBeTrue(result.ToString());
                entry.DomainEvents.ShouldHaveSingleItem().ShouldBeSameAs(pending);
                queue.DidNotReceive().Enqueue(Arg.Any<string>());
                (await database.Set<OutboxEntry>().CountAsync()).ShouldBe(0);
                (await database.OutboxDomainEvents.CountAsync()).ShouldBe(0);
                transaction?.Rollback();
            }
        }
        finally
        {
            await schema.Database.EnsureDeletedAsync();
        }
    }

    /// <summary>Verifies that an aborted PostgreSQL transaction preserves pending events and returns a failed commit.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~CommitTransactionAsync_AbortedPostgreSqlTransaction_PreservesOutboxEvent</code></example>
    [Fact]
    public async Task CommitTransactionAsync_AbortedPostgreSqlTransaction_PreservesOutboxEvent()
    {
        var options = new DbContextOptionsBuilder<OutboxContext>()
            .UseNpgsql(fixture.CreatePostgresConnectionString($"ActiveEntityAbortedOutbox_{Guid.NewGuid():N}")).Options;
        await using var schema = new OutboxContext(options);
        await schema.Database.EnsureCreatedAsync();
        try
        {
            var queue = Substitute.For<IOutboxDomainEventQueue>();
            await using var database = new OutboxContext(options);
            var sut = new EntityFrameworkActiveEntityProvider<OutboxEntry, Guid, OutboxContext>(database);
            var behavior = new ActiveEntityDomainEventOutboxPublishingBehavior<OutboxEntry, Guid, OutboxContext>(database,
                eventQueue: queue, outboxOptions: new() { ProcessingMode = OutboxDomainEventProcessMode.Immediate });
            var context = new ActiveEntityContext<OutboxEntry, Guid>(sut, [behavior]);
            var entry = new OutboxEntry { Name = "staged" };
            var pending = new PersonDomainEventStub(DateTime.UtcNow.Ticks);
            entry.RegisterDomainEvent(pending);
            (await sut.BeginTransactionAsync()).IsSuccess.ShouldBeTrue();
            (await entry.InsertAsync(context)).IsSuccess.ShouldBeTrue();

            var error = await Should.ThrowAsync<PostgresException>(() => OutboxEntry.UpdateSetAsync(context,
                new Specification<OutboxEntry>(e => e.Id == entry.Id), set => set.Set(e => e.Name, new string('x', 21))));
            error.SqlState.ShouldBe(PostgresErrorCodes.StringDataRightTruncation);
            var commit = await sut.CommitTransactionAsync();

            commit.IsFailure.ShouldBeTrue(commit.ToString());
            commit.HasError<ExceptionError>().ShouldBeTrue();
            commit.HasError<ActiveEntityCommitOutcomeUnknownError>().ShouldBeFalse();
            database.Database.CurrentTransaction.ShouldBeNull();
            entry.Id.ShouldBe(Guid.Empty);
            entry.DomainEvents.ShouldHaveSingleItem().ShouldBeSameAs(pending);
            queue.DidNotReceive().Enqueue(Arg.Any<string>());
            (await schema.Set<OutboxEntry>().CountAsync()).ShouldBe(0);
            (await schema.OutboxDomainEvents.CountAsync()).ShouldBe(0);

            (await sut.BeginTransactionAsync()).IsSuccess.ShouldBeTrue();
            (await entry.InsertAsync(context)).IsSuccess.ShouldBeTrue();
            (await sut.CommitTransactionAsync()).IsSuccess.ShouldBeTrue();
            queue.Received(1).Enqueue(pending.EventId.ToString());
            entry.DomainEvents.ShouldBeEmpty();
            (await schema.Set<OutboxEntry>().CountAsync()).ShouldBe(1);
            (await schema.OutboxDomainEvents.CountAsync()).ShouldBe(1);
        }
        finally
        {
            await schema.Database.EnsureDeletedAsync();
        }
    }

    /// <summary>Represents an entity whose events are staged through the ActiveEntity outbox.</summary>
    /// <example><code>var entry = new OutboxEntry();</code></example>
    public sealed class OutboxEntry : ActiveEntity<OutboxEntry, Guid>
    {
        /// <summary>Gets or sets the label used to exercise PostgreSQL length validation.</summary>
        /// <example><code>var entry = new OutboxEntry { Name = "staged" };</code></example>
        public string Name { get; set; }
    }

    /// <summary>Maps the entity and the outbox to the same PostgreSQL database.</summary>
    /// <example><code>await using var database = new OutboxContext(options);</code></example>
    public sealed class OutboxContext(DbContextOptions<OutboxContext> options) : DbContext(options), IOutboxDomainEventContext
    {
        /// <summary>Gets or sets the durable outbox rows.</summary>
        /// <example><code>var count = await database.OutboxDomainEvents.CountAsync();</code></example>
        public DbSet<OutboxDomainEvent> OutboxDomainEvents { get; set; }

        /// <inheritdoc />
        protected override void OnModelCreating(ModelBuilder builder)
        {
            builder.Entity<OutboxEntry>().Ignore(entry => entry.DomainEvents);
            builder.Entity<OutboxEntry>().Property(entry => entry.Name).HasMaxLength(20);
            builder.Entity<OutboxDomainEvent>().Ignore(entry => entry.Properties);
        }
    }
}
