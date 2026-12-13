// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Domain.UnitTests.Repositories;

using System.Text.Json;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Repositories;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Verifies audit initialization, supported write paths, and recovery without a persistence provider.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~RepositoryAuditStateBehaviorTests</code></example>
public sealed class RepositoryAuditStateBehaviorTests
{
    /// <summary>Initializes the default logger, user accessor, and options through the short constructor.</summary>
    /// <example><code>await suite.Constructor_RepositoryOnly_SupportsReadsAndWrites();</code></example>
    [Fact]
    public async Task Constructor_RepositoryOnly_SupportsReadsAndWrites()
    {
        var inner = Substitute.For<IGenericRepository<Entry>>();
        var sut = new RepositoryAuditStateBehavior<Entry>(inner);
        var entity = new Entry();
        inner.FindOneAsync(entity.Id, Arg.Any<IFindOptions<Entry>>(), Arg.Any<CancellationToken>()).Returns(entity);

        await sut.FindAllAsync();
        await sut.InsertAsync(entity);
        await sut.UpdateAsync(entity);
        await sut.DeleteAsync(entity);

        entity.AuditState.CreatedDate.ShouldNotBe(default);
        entity.AuditState.IsDeleted().ShouldBeTrue();
    }

    /// <summary>Rejects a null inner repository through either constructor.</summary>
    /// <example><code>suite.Constructor_NullRepository_RejectsBothOverloads();</code></example>
    [Fact]
    public void Constructor_NullRepository_RejectsBothOverloads()
    {
        Should.Throw<ArgumentNullException>(() => new RepositoryAuditStateBehavior<Entry>(null));
        Should.Throw<ArgumentNullException>(() => new RepositoryAuditStateBehavior<Entry>(NullLoggerFactory.Instance, null));
    }

    /// <summary>Stamps creation metadata before the inner repository inserts an upserted entity.</summary>
    /// <example><code>await suite.Upsert_NewEntity_StampsCreatorBeforePersistence();</code></example>
    [Fact]
    public async Task Upsert_NewEntity_StampsCreatorBeforePersistence()
    {
        var inner = Substitute.For<IGenericRepository<Entry>>();
        var entity = new Entry();
        inner.UpsertAsync(entity, Arg.Any<CancellationToken>()).Returns(call =>
        {
            entity.AuditState.CreatedBy.ShouldBe("buyer");
            entity.AuditState.UpdatedBy.ShouldBeNull();
            return (entity, RepositoryActionResult.Inserted);
        });
        var sut = Create(inner);

        var result = await sut.UpsertAsync(entity);

        result.action.ShouldBe(RepositoryActionResult.Inserted);
    }

    /// <summary>Preserves the stored creator while recording the editor on a detached upsert.</summary>
    /// <example><code>await suite.Upsert_ExistingEntity_PreservesStoredCreation();</code></example>
    [Fact]
    public async Task Upsert_ExistingEntity_PreservesStoredCreation()
    {
        var inner = Substitute.For<IGenericRepository<Entry>>();
        var stored = new Entry { Id = Guid.NewGuid() };
        stored.AuditState.SetCreated("original", "First creation");
        var entity = new Entry { Id = stored.Id };
        inner.FindOneAsync(entity.Id, Arg.Any<IFindOptions<Entry>>(), Arg.Any<CancellationToken>()).Returns(stored);
        var sut = Create(inner);

        await sut.UpsertAsync(entity);

        entity.AuditState.CreatedBy.ShouldBe("original");
        entity.AuditState.CreatedDate.ShouldBe(stored.AuditState.CreatedDate);
        entity.AuditState.CreatedDescription.ShouldBe("First creation");
        entity.AuditState.UpdatedBy.ShouldBe("buyer");
    }

    /// <summary>Restores audit values and the original reference when a write fails or is cancelled.</summary>
    /// <example><code>await suite.Write_Failure_RestoresOriginalAudit("delete", false);</code></example>
    [Theory]
    [InlineData("insert", false)]
    [InlineData("update", false)]
    [InlineData("upsert", false)]
    [InlineData("delete", false)]
    [InlineData("insert", true)]
    [InlineData("update", true)]
    [InlineData("upsert", true)]
    [InlineData("delete", true)]
    public async Task Write_Failure_RestoresOriginalAudit(string operation, bool initiallyNull)
    {
        var inner = Substitute.For<IGenericRepository<Entry>>();
        var entity = new Entry { AuditState = initiallyNull ? null : new() };
        var original = entity.AuditState;
        var before = Json(original);
        inner.FindOneAsync(entity.Id, Arg.Any<IFindOptions<Entry>>(), Arg.Any<CancellationToken>()).Returns(new Entry { Id = entity.Id });
        var failure = new OperationCanceledException("Cancelled write.");
        inner.InsertAsync(entity, Arg.Any<CancellationToken>()).Returns(Task.FromException<Entry>(failure));
        inner.UpdateAsync(entity, Arg.Any<CancellationToken>()).Returns(Task.FromException<Entry>(failure));
        inner.UpsertAsync(entity, Arg.Any<CancellationToken>()).Returns(Task.FromException<(Entry, RepositoryActionResult)>(failure));
        var sut = Create(inner);

        await Should.ThrowAsync<OperationCanceledException>(async () =>
        {
            switch (operation)
            {
                case "insert": await sut.InsertAsync(entity); break;
                case "update": await sut.UpdateAsync(entity); break;
                case "upsert": await sut.UpsertAsync(entity); break;
                case "delete": await sut.DeleteAsync(entity); break;
            }
        });

        entity.AuditState.ShouldBeSameAs(original);
        Json(entity.AuditState).ShouldBe(before);
    }

    /// <summary>Restores every input audit state when collection insertion fails.</summary>
    /// <example><code>await suite.InsertSet_Failure_RestoresEveryAuditState();</code></example>
    [Fact]
    public async Task InsertSet_Failure_RestoresEveryAuditState()
    {
        var inner = Substitute.For<IGenericRepository<Entry>>();
        var first = new Entry();
        var second = new Entry { AuditState = null };
        var original = first.AuditState;
        var before = Json(original);
        inner.InsertSetAsync(Arg.Any<IEnumerable<Entry>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IEnumerable<Entry>>(new InvalidOperationException("Rejected.")));
        var sut = Create(inner);

        await Should.ThrowAsync<InvalidOperationException>(() => sut.InsertSetAsync([first, second]));

        first.AuditState.ShouldBeSameAs(original);
        Json(first.AuditState).ShouldBe(before);
        second.AuditState.ShouldBeNull();
    }

    /// <summary>Rejects every audited set-update and soft-delete overload before calling the inner repository.</summary>
    /// <example><code>await suite.SetOperations_AuditingEnabled_NeverCallInner(0);</code></example>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task SetOperations_AuditingEnabled_NeverCallInner(int overload)
    {
        var inner = Substitute.For<IGenericRepository<Entry>>();
        var sut = Create(inner);
        var specification = new Specification<Entry>(e => true);
        Task<long> Update() => overload switch
        {
            0 => sut.UpdateSetAsync(set => set.Set(e => e.Name, "Changed")),
            1 => sut.UpdateSetAsync(specification, set => set.Set(e => e.Name, "Changed")),
            _ => sut.UpdateSetAsync([specification], set => set.Set(e => e.Name, "Changed"))
        };
        Task<long> Delete() => overload switch
        {
            0 => sut.DeleteSetAsync(),
            1 => sut.DeleteSetAsync(specification),
            _ => sut.DeleteSetAsync([specification])
        };

        await Should.ThrowAsync<NotSupportedException>(Update);
        await Should.ThrowAsync<NotSupportedException>(Delete);

        inner.ReceivedCalls().ShouldBeEmpty();
    }

    private static string Json(AuditState state) => JsonSerializer.Serialize(state, DefaultJsonSerializerOptions.Create());

    private static RepositoryAuditStateBehavior<Entry> Create(IGenericRepository<Entry> inner)
    {
        var user = Substitute.For<ICurrentUserAccessor>();
        user.UserName.Returns("buyer");
        return new(NullLoggerFactory.Instance, inner, currentUserAccessor: user);
    }

    /// <summary>Provides the smallest auditable repository entity.</summary>
    /// <example><code>var entry = new Entry();</code></example>
    public sealed class Entry : Entity<Guid>, IAuditable
    {
        /// <summary>Gets or sets the value used by set-update requests.</summary>
        /// <example><code>entry.Name = "Stored";</code></example>
        public string Name { get; set; }

        /// <summary>Gets or sets the audit state captured by the behavior.</summary>
        /// <example><code>var audit = entry.AuditState;</code></example>
        public AuditState AuditState { get; set; } = new();
    }
}
