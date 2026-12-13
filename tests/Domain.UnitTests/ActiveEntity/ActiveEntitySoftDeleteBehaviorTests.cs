// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Domain.UnitTests.ActiveEntity;

using BridgingIT.DevKit.Domain.Model;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Verifies explicit deletion policies, interface-only registrations, and asynchronous policy isolation.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ActiveEntitySoftDeleteBehaviorTests</code></example>
public sealed class ActiveEntitySoftDeleteBehaviorTests
{
    /// <summary>Honors explicit audit soft deletion without the standalone marker through both registration APIs.</summary>
    /// <example><code>await suite.AuditOnly_ExplicitOption_RetainsEntity(true, true);</code></example>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task AuditOnly_ExplicitOption_RetainsEntity(bool shared, bool enabled)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddActiveEntity(c =>
        {
            c.UseInMemoryProvider();
            var entity = c.For<Audited, Guid>();
            if (shared) c.AddAuditStateBehavior(o => o.EnableSoftDelete(enabled).AuditUser("buyer"));
            else entity.AddAuditStateBehavior(o => o.EnableSoftDelete(enabled).AuditUser("buyer"));
        });
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var sut = Context<Audited>(scope.ServiceProvider);
        var entry = new Audited();
        (await entry.InsertAsync(sut)).IsSuccess.ShouldBeTrue();

        (await entry.DeleteAsync(sut)).IsSuccess.ShouldBeTrue();

        var storage = root.GetRequiredService<ActiveEntityInMemoryProviderOptions<Audited>>().Context;
        storage.TryGet(entry.Id, out var stored).ShouldBe(enabled);
        if (enabled)
        {
            stored.AuditState.IsDeleted().ShouldBeTrue();
            stored.AuditState.DeletedBy.ShouldBe("buyer");
        }

        (await Audited.CountAsync(sut)).Value.ShouldBe(0);
    }

    /// <summary>Supports a standalone deletion flag without requiring audit metadata.</summary>
    /// <example><code>await suite.MarkerOnly_Behavior_RetainsAndRestoresEntity(true);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MarkerOnly_Behavior_RetainsAndRestoresEntity(bool shared)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddActiveEntity(c =>
        {
            c.UseInMemoryProvider();
            var entity = c.For<Marked, Guid>();
            if (shared) c.AddSoftDeleteBehavior();
            else entity.AddSoftDeleteBehavior();
        });
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var sut = Context<Marked>(scope.ServiceProvider);
        var entry = new Marked();
        (await entry.InsertAsync(sut)).IsSuccess.ShouldBeTrue();
        (await entry.DeleteAsync(sut)).IsSuccess.ShouldBeTrue();
        (await Marked.ExistsAsync(sut, entry.Id)).Value.ShouldBeFalse();
        var storage = root.GetRequiredService<ActiveEntityInMemoryProviderOptions<Marked>>().Context;
        storage.TryGet(entry.Id, out var stored).ShouldBeTrue();
        stored.Deleted.ShouldBe(true);
        stored.SetDeleted(false);

        (await stored.UpdateAsync(sut)).IsSuccess.ShouldBeTrue();

        (await Marked.ExistsAsync(sut, entry.Id)).Value.ShouldBeTrue();
    }

    /// <summary>Leaves audit-only deletion physical unless its behavior explicitly opts into retention.</summary>
    /// <example><code>suite.Defaults_PreserveRepositoryAndSelectAuditOnlyPhysicalDeletion();</code></example>
    [Fact]
    public void Defaults_PreserveRepositoryAndSelectAuditOnlyPhysicalDeletion()
    {
        new ActiveEntityAuditStateBehaviorOptions().SoftDeleteEnabled.ShouldBeFalse();
        new BridgingIT.DevKit.Domain.Repositories.RepositoryAuditStateBehaviorOptions().SoftDeleteEnabled.ShouldBeTrue();
        new ActiveEntitySoftDeleteBehaviorOptions().SoftDeleteEnabled.ShouldBeTrue();
    }

    /// <summary>Rejects an unconfigured marked delete and restores nested policies after exceptions.</summary>
    /// <example><code>await suite.Scope_NestingAndFailure_DoNotLeakPolicy();</code></example>
    [Fact]
    public async Task Scope_NestingAndFailure_DoNotLeakPolicy()
    {
        var provider = new object();
        var outer = new ActiveEntityDeletionPolicy(ActiveEntityDeletionKind.AuditState, AuditUserIdentity: "outer");
        using (ActiveEntityDeletionScope.Enter(provider, outer))
        {
            await Task.Yield();
            ActiveEntityDeletionScope.GetPolicy(provider).ShouldBe(outer);
            await Should.ThrowAsync<InvalidOperationException>(async () =>
            {
                using var inner = ActiveEntityDeletionScope.Enter(provider, new(ActiveEntityDeletionKind.HardDelete));
                await Task.Yield();
                ActiveEntityDeletionScope.GetPolicy(provider).Kind.ShouldBe(ActiveEntityDeletionKind.HardDelete);
                throw new InvalidOperationException("Rejected operation");
            });
            ActiveEntityDeletionScope.GetPolicy(provider).ShouldBe(outer);
            ActiveEntityDeletionScope.GetPolicy(new object()).ShouldBe(ActiveEntityDeletionPolicy.Unconfigured);
        }

        ActiveEntityDeletionScope.GetPolicy(provider).ShouldBe(ActiveEntityDeletionPolicy.Unconfigured);
    }

    /// <summary>Refuses deletion of an auditable entity when no behavior selected the outcome.</summary>
    /// <example><code>await suite.Delete_UnconfiguredMarkedEntity_ReturnsConfigurationFailure();</code></example>
    [Fact]
    public async Task Delete_UnconfiguredMarkedEntity_ReturnsConfigurationFailure()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddActiveEntity(c => c.For<Audited, Guid>().UseInMemoryProvider());
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var sut = Context<Audited>(scope.ServiceProvider);
        var entry = new Audited();
        (await entry.InsertAsync(sut)).IsSuccess.ShouldBeTrue();

        var result = await entry.DeleteAsync(sut);

        result.HasError<InvalidOperationError>().ShouldBeTrue();
        (await Audited.ExistsAsync(sut, entry.Id)).Value.ShouldBeTrue();
    }

    private static ActiveEntityContext<T, Guid> Context<T>(IServiceProvider services) where T : ActiveEntity<T, Guid> =>
        new(services.GetRequiredService<IActiveEntityEntityProvider<T, Guid>>(), services.GetServices<IActiveEntityBehavior<T>>());

    /// <summary>Rejects two deletion owners on an explicitly constructed context before any write.</summary>
    /// <example><code>await suite.ConflictingPolicies_RejectBeforeInsertion();</code></example>
    [Fact]
    public async Task ConflictingPolicies_RejectBeforeInsertion()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddActiveEntity(c => c.For<Audited, Guid>().UseInMemoryProvider());
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var provider = scope.ServiceProvider.GetRequiredService<IActiveEntityEntityProvider<Audited, Guid>>();
        var sut = new ActiveEntityContext<Audited, Guid>(provider,
            [new ActiveEntityAuditStateBehavior<Audited>(new()), new ActiveEntityAuditStateBehavior<Audited>(new())]);

        await Should.ThrowAsync<InvalidOperationException>(() => new Audited().InsertAsync(sut));

        (await provider.CountAsync()).Value.ShouldBe(0);
        ActiveEntityDeletionScope.GetPolicy(provider).ShouldBe(ActiveEntityDeletionPolicy.Unconfigured);
    }

    /// <summary>Keeps simultaneous operations on a shared provider isolated and cleans up cancellation.</summary>
    /// <example><code>await suite.Scope_ConcurrentOperations_KeepTheirOwnPolicy();</code></example>
    [Fact]
    public async Task Scope_ConcurrentOperations_KeepTheirOwnPolicy()
    {
        var provider = new object();
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        await Task.WhenAll(Run(ActiveEntityDeletionKind.AuditState), Run(ActiveEntityDeletionKind.HardDelete));
        ActiveEntityDeletionScope.GetPolicy(provider).ShouldBe(ActiveEntityDeletionPolicy.Unconfigured);

        async Task Run(ActiveEntityDeletionKind kind)
        {
            var policy = new ActiveEntityDeletionPolicy(kind);
            await Should.ThrowAsync<OperationCanceledException>(async () =>
            {
                using var scope = ActiveEntityDeletionScope.Enter(provider, policy);
                if (Interlocked.Increment(ref count) == 2) arrived.SetResult();
                await arrived.Task;
                ActiveEntityDeletionScope.GetPolicy(provider).ShouldBe(policy);
                throw new OperationCanceledException();
            });
            ActiveEntityDeletionScope.GetPolicy(provider).ShouldBe(ActiveEntityDeletionPolicy.Unconfigured);
        }
    }

    /// <summary>Entity-specific options replace shared defaults in either declaration order.</summary>
    /// <example><code>await suite.SharedRegistration_EntityOverride_Wins(true);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SharedRegistration_EntityOverride_Wins(bool sharedFirst)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddActiveEntity(c =>
        {
            if (sharedFirst) c.AddSoftDeleteBehavior();
            c.For<Marked, Guid>().UseInMemoryProvider().AddSoftDeleteBehavior(o => o.SoftDeleteEnabled = false);
            if (!sharedFirst) c.AddSoftDeleteBehavior();
        });
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var sut = Context<Marked>(scope.ServiceProvider);
        sut.Behaviors.OfType<IActiveEntityDeletionPolicySource>().Count().ShouldBe(1);
        var entry = new Marked();
        (await entry.InsertAsync(sut)).IsSuccess.ShouldBeTrue();

        (await entry.DeleteAsync(sut)).IsSuccess.ShouldBeTrue();

        root.GetRequiredService<ActiveEntityInMemoryProviderOptions<Marked>>().Context.TryGet(entry.Id, out _).ShouldBeFalse();
    }

    /// <summary>Provides an audit-only model without forwarding deletion members.</summary>
    /// <example><code>var entry = new Audited();</code></example>
    public sealed class Audited : ActiveEntity<Audited, Guid>, IAuditable
    {
        /// <summary>Gets or sets the complete audit state.</summary>
        /// <example><code>var deleted = entry.AuditState.Deleted;</code></example>
        public AuditState AuditState { get; set; } = new();
    }

    /// <summary>Provides a marker-only model without an audit object.</summary>
    /// <example><code>var entry = new Marked();</code></example>
    public sealed class Marked : ActiveEntity<Marked, Guid>, ISoftDeletable
    {
        /// <inheritdoc />
        public bool? Deleted { get; private set; }

        /// <inheritdoc />
        public void SetDeleted(bool value = true) => this.Deleted = value;
    }
}
