// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.UnitTests.EntityFramework.ActiveEntity;

using System.Data.Common;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Repositories;
using BridgingIT.DevKit.Infrastructure.EntityFramework;
using BridgingIT.DevKit.Infrastructure.EntityFramework.Repositories;
using BridgingIT.DevKit.Infrastructure.UnitTests.EntityFramework.Repositories.Bulk;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Verifies native dispatch, scope matching, and transaction recovery through the bulk API.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ActiveEntityBulkInsertProviderTests</code></example>
public class ActiveEntityBulkInsertProviderTests
{
    /// <summary>Checks that bulk calls through standard registration paths use the same context and one native invocation.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~BulkInsertAsync_RegisteredContext_DispatchesOnce</code></example>
    [Theory]
    [InlineData("shorthand")]
    [InlineData("options")]
    [InlineData("builder")]
    public async Task BulkInsertAsync_RegisteredContext_DispatchesOnce(string registration)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var native = new TestEntityBulkInsertProvider("Microsoft.EntityFrameworkCore.Sqlite", 1);
        var interceptor = new BulkSavepoints();
        await using var services = CreateServices(connection, native, registration, interceptor);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BulkDbContext>();
        await db.Database.EnsureCreatedAsync();
        var sut = GetContext(scope.ServiceProvider);

        var result = await BulkEntry.BulkInsertAsync(sut, [new BulkEntry { Id = 1, Name = "Bulk" }]);

        result.ShouldBeSuccess();
        result.Value.ShouldBe(1L);
        native.CallCount.ShouldBe(1);
        native.LastContext.ShouldBeSameAs(db);
        native.LastHadActiveTransaction.ShouldBeTrue();
        db.Database.CurrentTransaction.ShouldBeNull();
        interceptor.Created.ShouldBe(0);
        interceptor.Released.ShouldBe(0);
    }

    /// <summary>Checks that successful bulk writes release their operation savepoint and remain staged.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~BulkInsertAsync_BorrowedTransaction_ReleasesSavepoint</code></example>
    [Fact]
    public async Task BulkInsertAsync_BorrowedTransaction_ReleasesSavepoint()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var interceptor = new BulkSavepoints();
        var native = new TestEntityBulkInsertProvider("Microsoft.EntityFrameworkCore.Sqlite", 1)
        {
            OnInsert = db => db.Database.ExecuteSqlRaw("INSERT INTO BulkEntries (Id, Name) VALUES (2, 'staged')")
        };
        await using var services = CreateServices(connection, native, interceptor: interceptor);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BulkDbContext>();
        await db.Database.EnsureCreatedAsync();
        var sut = GetContext(scope.ServiceProvider);
        (await sut.Provider.BeginTransactionAsync()).ShouldBeSuccess();

        (await BulkEntry.BulkInsertAsync(sut, [new BulkEntry { Id = 2 }])).ShouldBeSuccess();

        interceptor.Created.ShouldBe(1);
        interceptor.Released.ShouldBe(1);
        (await db.Set<BulkEntry>().AsNoTracking().CountAsync()).ShouldBe(1);
        (await sut.Provider.RollbackAsync()).ShouldBeSuccess();
        (await db.Set<BulkEntry>().AsNoTracking().CountAsync()).ShouldBe(0);
    }

    /// <summary>Rejects a bulk binding created for another context before it resolves an inserter.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~BulkInsertAsync_MismatchedBinding</code></example>
    [Fact]
    public async Task BulkInsertAsync_MismatchedBinding_DoesNotResolveInserter()
    {
        var options = new DbContextOptionsBuilder<BulkDbContext>().UseSqlite("Data Source=:memory:").Options;
        await using var db = new BulkDbContext(options);
        await using var other = new BulkDbContext(options);
        var binding = new EntityFrameworkBulkInsertBinding<BulkEntry, BulkDbContext>(other,
            () => throw new InvalidOperationException("The mismatched binding should never resolve."));
        var provider = new EntityFrameworkActiveEntityProvider<BulkEntry, int, BulkDbContext>(db, null, binding);
        var sut = new ActiveEntityContext<BulkEntry, int>(provider, []);

        var result = await BulkEntry.BulkInsertAsync(sut, [new BulkEntry { Id = 1 }]);

        result.HasError<ActiveEntityBulkInsertNotSupportedError>().ShouldBeTrue();
    }

    /// <summary>Checks savepoint cleanup for provider failure, cancellation, and a failed recovery.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~BulkInsertAsync_BorrowedTransaction_RecoversOrRejectsCommit</code></example>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task BulkInsertAsync_BorrowedTransaction_RecoversOrRejectsCommit(bool cancel, bool failSavepoint, bool rejectAfterWrite)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        using var cancellation = new CancellationTokenSource();
        var interceptor = new BulkSavepoints(failSavepoint);
        var native = new TestEntityBulkInsertProvider("Microsoft.EntityFrameworkCore.Sqlite", 1)
        {
            OnInsert = db =>
            {
                db.Database.ExecuteSqlRaw("INSERT INTO BulkEntries (Id, Name) VALUES (2, 'partial')");
                if (cancel)
                {
                    cancellation.Cancel();
                    cancellation.Token.ThrowIfCancellationRequested();
                }

                if (!rejectAfterWrite)
                {
                    throw new InvalidOperationException("Native write rejected.");
                }
            }
        };
        await using var services = CreateServices(connection, native, interceptor: interceptor, rejectAfterWrite: rejectAfterWrite);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BulkDbContext>();
        await db.Database.EnsureCreatedAsync();
        var sut = GetContext(scope.ServiceProvider);
        (await sut.Provider.BeginTransactionAsync()).ShouldBeSuccess();
        (await new BulkEntry { Id = 1, Name = "earlier" }.InsertAsync(sut)).ShouldBeSuccess();
        var createdBeforeBulk = interceptor.Created;
        var releasedBeforeBulk = interceptor.Released;

        if (cancel)
        {
            await Should.ThrowAsync<OperationCanceledException>(() => BulkEntry.BulkInsertAsync(sut, [new BulkEntry { Id = 2 }], cancellation.Token));
        }
        else
        {
            var result = await BulkEntry.BulkInsertAsync(sut, [new BulkEntry { Id = 2 }]);
            result.IsFailure.ShouldBeTrue();
            if (rejectAfterWrite)
            {
                result.HasError<ValidationError>().ShouldBeTrue();
            }
            else
            {
                result.Errors.OfType<EntityBulkInsertProviderError>().ShouldContain(e => e.Stage == "provider");
            }

            if (failSavepoint)
            {
                result.Errors.OfType<EntityBulkInsertProviderError>().ShouldContain(e => e.Stage == "transaction.rollback");
                (await new BulkEntry { Id = 3 }.InsertAsync(sut)).IsFailure.ShouldBeTrue();
            }
        }

        (interceptor.Created - createdBeforeBulk).ShouldBe(1);
        (interceptor.Released - releasedBeforeBulk).ShouldBe(failSavepoint ? 0 : 1);
        var commit = await sut.Provider.CommitTransactionAsync();
        commit.IsSuccess.ShouldBe(!failSavepoint);
        db.Database.CurrentTransaction.ShouldBeNull();
        native.CallCount.ShouldBe(1);
        interceptor.CleanupToken.CanBeCanceled.ShouldBeFalse();
        var ids = await db.Set<BulkEntry>().AsNoTracking().Select(e => e.Id).ToArrayAsync();
        ids.ShouldBe(failSavepoint ? [] : [1]);
    }

    private static ServiceProvider CreateServices(SqliteConnection connection, TestEntityBulkInsertProvider native,
        string registration = "shorthand", DbTransactionInterceptor interceptor = null, bool rejectAfterWrite = false)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<BulkDbContext>(o =>
        {
            o.UseSqlite(connection);
            if (interceptor is not null)
            {
                o.AddInterceptors(interceptor);
            }
        });
        services.AddSingleton<IEntityBulkInsertProvider>(native);
        var inserter = services.AddEntityFrameworkBulkInserter<BulkEntry, BulkDbContext>();
        if (rejectAfterWrite)
        {
            inserter.WithBehavior(inner => new RejectAfterWrite(inner));
        }

        services.AddActiveEntity(c =>
        {
            var entry = c.For<BulkEntry, int>();
            switch (registration)
            {
                case "builder":
                    entry.UseEntityFrameworkProvider(o => o.Context<BulkDbContext>());
                    break;
                case "options":
                    entry.UseEntityFrameworkProvider<BulkEntry, int, BulkDbContext>(o => o);
                    break;
                default:
                    entry.UseEntityFrameworkProvider<BulkDbContext>();
                    break;
            }
        });
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static ActiveEntityContext<BulkEntry, int> GetContext(IServiceProvider services) =>
        new(services.GetRequiredService<IActiveEntityEntityProvider<BulkEntry, int>>(), []);

    private sealed class RejectAfterWrite(IEntityBulkInserter<BulkEntry> inner) : IEntityBulkInserter<BulkEntry>
    {
        public async Task<Result<long>> InsertAsync(IEnumerable<BulkEntry> entities, CancellationToken cancellationToken = default)
        {
            var inserted = await inner.InsertAsync(entities, cancellationToken);
            return inserted.IsSuccess ? Result<long>.Failure(new ValidationError("Rejected after the native write.")) : inserted;
        }
    }

    /// <summary>Represents a root row for native dispatch tests.</summary>
    /// <example><code>var entry = new BulkEntry { Id = 1, Name = "First" };</code></example>
    public sealed class BulkEntry : ActiveEntity<BulkEntry, int>
    {
        /// <summary>Gets or sets the display name.</summary>
        /// <example><code>entry.Name = "First";</code></example>
        public string Name { get; set; }
    }

    /// <summary>Maps the standalone bulk test table.</summary>
    /// <example><code>await using var db = new BulkDbContext(options);</code></example>
    public sealed class BulkDbContext(DbContextOptions<BulkDbContext> options) : DbContext(options)
    {
        /// <inheritdoc />
        protected override void OnModelCreating(ModelBuilder builder)
        {
            var entity = builder.Entity<BulkEntry>().ToTable("BulkEntries");
            entity.Ignore(e => e.DomainEvents);
            entity.Property(e => e.Id).ValueGeneratedNever();
        }
    }

    private sealed class BulkSavepoints(bool failRollback = false) : DbTransactionInterceptor
    {
        public CancellationToken CleanupToken { get; private set; }

        public int Created { get; private set; }

        public int Released { get; private set; }

        public override Task CreatedSavepointAsync(DbTransaction transaction, TransactionEventData eventData, CancellationToken cancellationToken = default)
        {
            this.Created++;
            return Task.CompletedTask;
        }

        public override Task ReleasedSavepointAsync(DbTransaction transaction, TransactionEventData eventData, CancellationToken cancellationToken = default)
        {
            this.Released++;
            return Task.CompletedTask;
        }

        public override ValueTask<InterceptionResult> RollingBackToSavepointAsync(DbTransaction transaction, TransactionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default)
        {
            this.CleanupToken = cancellationToken;
            return failRollback ? throw new InvalidOperationException("Savepoint rollback rejected.") : ValueTask.FromResult(result);
        }
    }
}
