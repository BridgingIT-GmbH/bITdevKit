// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain.UnitTests.ActiveEntity;

using BridgingIT.DevKit.Domain.Model;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Exercises scope ownership, isolation, and rollback for in-memory ActiveEntity transactions.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ActiveEntityInMemoryTransactionTests</code></example>
public class ActiveEntityInMemoryTransactionTests
{
    /// <summary>Checks that changes to two entity types stay private and publish together through the owner.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~CommitTransactionAsync_SharedScope_PublishesBothEntityTypes</code></example>
    [Fact]
    public async Task CommitTransactionAsync_SharedScope_PublishesBothEntityTypes()
    {
        await using var services = CreateServices();
        await using var writer = services.CreateAsyncScope();
        await using var reader = services.CreateAsyncScope();
        var sut = Provider<Parent>(writer.ServiceProvider);
        var children = Provider<Child>(writer.ServiceProvider);
        var parent = new Parent();
        var child = new Child();

        var begun = await sut.BeginTransactionAsync();
        begun.IsSuccess.ShouldBeTrue(begun.ToString());
        (await children.BeginTransactionAsync()).HasError<InvalidOperationError>().ShouldBeTrue();
        await begun.Value.ExecuteScopedAsync(async () =>
        {
            (await sut.InsertAsync(parent)).IsSuccess.ShouldBeTrue();
            await Task.Yield();
            (await children.InsertAsync(child)).IsSuccess.ShouldBeTrue();
        });
        (await children.ExistsAsync(child.Id)).Value.ShouldBeTrue();
        (await Provider<Parent>(reader.ServiceProvider).ExistsAsync(parent.Id)).Value.ShouldBeFalse();
        (await Provider<Child>(reader.ServiceProvider).ExistsAsync(child.Id)).Value.ShouldBeFalse();
        (await children.CommitTransactionAsync()).HasError<InvalidOperationError>().ShouldBeTrue();
        (await children.RollbackAsync()).HasError<InvalidOperationError>().ShouldBeTrue();

        (await sut.CommitTransactionAsync()).IsSuccess.ShouldBeTrue();
        (await Provider<Parent>(reader.ServiceProvider).ExistsAsync(parent.Id)).Value.ShouldBeTrue();
        (await Provider<Child>(reader.ServiceProvider).ExistsAsync(child.Id)).Value.ShouldBeTrue();
    }

    /// <summary>Checks that a conflicting commit discards every staged table and restores generated caller state.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~CommitTransactionAsync_ConcurrentWrite_RejectsAllStagedChanges</code></example>
    [Fact]
    public async Task CommitTransactionAsync_ConcurrentWrite_RejectsAllStagedChanges()
    {
        await using var services = CreateServices();
        await using var writer = services.CreateAsyncScope();
        await using var competingWriter = services.CreateAsyncScope();
        var sut = Provider<Parent>(writer.ServiceProvider);
        var children = Provider<Child>(writer.ServiceProvider);

        (await sut.BeginTransactionAsync()).IsSuccess.ShouldBeTrue();
        var stagedParent = new Parent();
        var stagedChild = new Child();
        (await sut.InsertAsync(stagedParent)).IsSuccess.ShouldBeTrue();
        (await children.InsertAsync(stagedChild)).IsSuccess.ShouldBeTrue();

        var competingProvider = Provider<Parent>(competingWriter.ServiceProvider);
        var committed = new Parent { Id = Guid.NewGuid() };
        (await competingProvider.InsertAsync(committed)).IsSuccess.ShouldBeTrue();
        (await sut.CommitTransactionAsync()).HasError<ConcurrencyError>().ShouldBeTrue();

        (await competingProvider.FindAllIdsAsync()).Value.ShouldBe([committed.Id]);
        (await Provider<Child>(competingWriter.ServiceProvider).CountAsync()).Value.ShouldBe(0);
        stagedParent.Id.ShouldBe(Guid.Empty);
        stagedParent.ConcurrencyVersion.ShouldBe(Guid.Empty);
        stagedChild.Id.ShouldBe(Guid.Empty);
    }

    /// <summary>Checks that disposing an owning service scope reverts caller state and discards its changes.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Dispose_UncommittedTransaction_RestoresOriginalCallerState</code></example>
    [Fact]
    public async Task Dispose_UncommittedTransaction_RestoresOriginalCallerState()
    {
        await using var services = CreateServices();
        var parent = new Parent();
        await using (var writer = services.CreateAsyncScope())
        {
            var sut = Provider<Parent>(writer.ServiceProvider);
            (await sut.BeginTransactionAsync()).IsSuccess.ShouldBeTrue();
            (await sut.InsertAsync(parent)).IsSuccess.ShouldBeTrue();
            var insertedVersion = parent.ConcurrencyVersion;
            (await sut.UpdateAsync(parent)).IsSuccess.ShouldBeTrue();
            parent.ConcurrencyVersion.ShouldNotBe(insertedVersion);
        }

        parent.Id.ShouldBe(Guid.Empty);
        parent.ConcurrencyVersion.ShouldBe(Guid.Empty);
        await using var reader = services.CreateAsyncScope();
        (await Provider<Parent>(reader.ServiceProvider).CountAsync()).Value.ShouldBe(0);
    }

    /// <summary>Checks that a canceled commit can be rolled back with the canceled request token.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~RollbackAsync_CanceledCommit_DiscardsStagedWrites</code></example>
    [Fact]
    public async Task RollbackAsync_CanceledCommit_DiscardsStagedWrites()
    {
        await using var services = CreateServices();
        await using var writer = services.CreateAsyncScope();
        var sut = Provider<Parent>(writer.ServiceProvider);
        var parent = new Parent();
        (await sut.BeginTransactionAsync()).IsSuccess.ShouldBeTrue();
        (await sut.InsertAsync(parent)).IsSuccess.ShouldBeTrue();

        var canceled = new CancellationToken(canceled: true);
        await Should.ThrowAsync<OperationCanceledException>(() => sut.CommitTransactionAsync(canceled));
        (await sut.RollbackAsync(canceled)).IsSuccess.ShouldBeTrue();

        parent.Id.ShouldBe(Guid.Empty);
        parent.ConcurrencyVersion.ShouldBe(Guid.Empty);
        (await sut.CountAsync()).Value.ShouldBe(0);
    }

    private static IActiveEntityEntityProvider<TEntity, Guid> Provider<TEntity>(IServiceProvider services)
        where TEntity : class, IEntity => services.GetRequiredService<IActiveEntityEntityProvider<TEntity, Guid>>();

    private static ServiceProvider CreateServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddActiveEntity(configuration =>
        {
            configuration.For<Parent, Guid>().UseInMemoryProvider();
            configuration.For<Child, Guid>().UseInMemoryProvider();
        });
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>Represents a versioned test entity.</summary>
    /// <example><code>var parent = new Parent();</code></example>
    public sealed class Parent : ActiveEntity<Parent, Guid>, IConcurrency
    {
        /// <inheritdoc />
        /// <example><code>var version = parent.ConcurrencyVersion;</code></example>
        public Guid ConcurrencyVersion { get; set; }
    }

    /// <summary>Represents a second table participating in the same scope.</summary>
    /// <example><code>var child = new Child();</code></example>
    public sealed class Child : ActiveEntity<Child, Guid>;
}
