// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain.UnitTests.ActiveEntity;

using BridgingIT.DevKit.Domain.Model;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Verifies callback-local defaults and the standalone registration path.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ActiveEntityRegistrationTests</code></example>
public class ActiveEntityRegistrationTests
{
    /// <summary>Applies audit defaults according to the markers and honors explicit audit options.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Registration_AuditDefaults_RespectMarkersAndOverrides</code></example>
    [Fact]
    public async Task Registration_AuditDefaults_RespectMarkersAndOverrides()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddActiveEntity(c =>
        {
            c.For<AuditOnly, Guid>().AddAuditStateBehavior(o => o.EnableSoftDelete(false).AuditUser("explicit"));
            c.For<SoftDelete, Guid>();
            c.For<Plain, Guid>();
            c.UseInMemoryProvider();
            c.AddAuditStateBehavior(o => o.EnableSoftDelete().AuditUser("module"));
        });
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var auditOnly = new AuditOnly();
        var softDelete = new SoftDelete();
        var sut = Context<SoftDelete>(scope.ServiceProvider);
        var auditOnlyContext = Context<AuditOnly>(scope.ServiceProvider);
        var plainContext = Context<Plain>(scope.ServiceProvider);

        (await auditOnly.InsertAsync(auditOnlyContext)).IsSuccess.ShouldBeTrue();
        (await softDelete.InsertAsync(sut)).IsSuccess.ShouldBeTrue();

        auditOnlyContext.Behaviors.ShouldHaveSingleItem();
        auditOnly.AuditState.CreatedBy.ShouldBe("explicit");
        softDelete.AuditState.CreatedBy.ShouldBe("module");
        plainContext.Behaviors.ShouldBeEmpty();

        (await auditOnly.DeleteAsync(auditOnlyContext)).IsSuccess.ShouldBeTrue();
        (await softDelete.DeleteAsync(sut)).IsSuccess.ShouldBeTrue();
        auditOnly.AuditState.IsDeleted().ShouldBeFalse();
        (await SoftDelete.ExistsAsync(sut, softDelete.Id)).Value.ShouldBeFalse();
        root.GetRequiredService<ActiveEntityInMemoryProviderOptions<SoftDelete>>().Context
            .TryGet(softDelete.Id, out var retained).ShouldBeTrue();
        retained.Deleted.ShouldBe(true);
        retained.AuditState.DeletedBy.ShouldBe("module");
    }

    /// <summary>Applies audit-only defaults without enabling an unsupported soft delete.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Registration_AuditOnly_UsesHardDelete</code></example>
    [Fact]
    public async Task Registration_AuditOnly_UsesHardDelete()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddActiveEntity(c =>
        {
            c.UseInMemoryProvider().AddAuditStateBehavior(o => o.EnableSoftDelete().AuditUser("module"));
            c.For<AuditOnly>();
        });
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var sut = Context<AuditOnly>(scope.ServiceProvider);
        var entity = new AuditOnly();

        (await entity.InsertAsync(sut)).IsSuccess.ShouldBeTrue();
        (await entity.DeleteAsync(sut)).IsSuccess.ShouldBeTrue();

        entity.AuditState.CreatedBy.ShouldBe("module");
        entity.AuditState.IsDeleted().ShouldBeFalse();
        (await AuditOnly.CountAsync(sut)).Value.ShouldBe(0);
    }

    /// <summary>Shares a scoped behavior within its callback and gives another callback its own instance.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Registration_SharedBehavior_UsesOneInstancePerCallbackAndScope</code></example>
    [Fact]
    public async Task Registration_SharedBehavior_UsesOneInstancePerCallbackAndScope()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddScoped<OperationCalls>();
        services.AddActiveEntity(c =>
        {
            c.For<Plain, Guid>();
            c.For<AuditOnly, Guid>();
            c.UseInMemoryProvider().AddBehavior<CountingBehavior>();
        });
        services.AddActiveEntity(c =>
        {
            c.For<SoftDelete, Guid>();
            c.UseInMemoryProvider().AddBehavior<CountingBehavior>();
        });
        await using var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = root.CreateAsyncScope();
        var sut = scope.ServiceProvider;

        (await Plain.CountAsync(Context<Plain>(sut))).IsSuccess.ShouldBeTrue();
        (await AuditOnly.CountAsync(Context<AuditOnly>(sut))).IsSuccess.ShouldBeTrue();
        (await SoftDelete.CountAsync(Context<SoftDelete>(sut))).IsSuccess.ShouldBeTrue();

        sut.GetRequiredService<OperationCalls>().Counts.ShouldBe(
            [(typeof(Plain), 1), (typeof(AuditOnly), 2), (typeof(SoftDelete), 1)]);
    }

    /// <summary>Keeps the explicitly selected provider and allows repeated configuration within the same callback.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Registration_ExplicitProvider_SkipsDefault</code></example>
    [Fact]
    public void Registration_ExplicitProvider_SkipsDefault()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddActiveEntity(c =>
        {
            c.UseProvider(_ => throw new InvalidOperationException("The default should not run."));
            var sut = c.For<Plain>().UseProviderFactory(_ => throw new InvalidOperationException("The first factory was superseded."));
            c.For<Plain, Guid>().UseInMemoryProvider().ShouldBeSameAs(sut);
        });
        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();

        scope.ServiceProvider.GetServices<IActiveEntityEntityProvider<Plain, Guid>>()
            .ShouldHaveSingleItem().ShouldBeOfType<ActiveEntityInMemoryProvider<Plain, Guid>>();
    }

    /// <summary>Rejects two owners for the same entity and preserves the existing registration.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Registration_DuplicateEntity_RejectsSecondCallback</code></example>
    [Fact]
    public void Registration_DuplicateEntity_RejectsSecondCallback()
    {
        var sut = new ServiceCollection().AddLogging();
        sut.AddActiveEntity(c => c.For<Plain, Guid>().UseInMemoryProvider());

        Should.Throw<InvalidOperationException>(() => sut.AddActiveEntity(c => c.For<Plain>()))
            .Message.ShouldContain(typeof(Plain).FullName);
        Should.Throw<InvalidOperationException>(() => sut.AddActiveEntity<Plain, Guid>())
            .Message.ShouldContain(typeof(Plain).FullName);

        using var root = sut.BuildServiceProvider();
        using var scope = root.CreateScope();
        scope.ServiceProvider.GetServices<IActiveEntityEntityProvider<Plain, Guid>>().ShouldHaveSingleItem();
    }

    /// <summary>Rejects two default providers selected within one callback.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Registration_ConflictingDefaults_RejectsSecondProvider</code></example>
    [Fact]
    public void Registration_ConflictingDefaults_RejectsSecondProvider()
    {
        var sut = new ServiceCollection();

        Should.Throw<InvalidOperationException>(() => sut.AddActiveEntity(c =>
        {
            c.For<Plain, Guid>();
            c.UseInMemoryProvider().UseProvider(_ => { });
        })).Message.ShouldContain("already has a default provider");

        ActiveEntityRegistry.GetOrAdd(sut).Contains(typeof(Plain)).ShouldBeFalse();
    }

    /// <summary>Applies the standalone builder's scoped provider and behaviors once.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Build_StandaloneRegistration_RegistersProviderAndBehavior</code></example>
    [Fact]
    public void Build_StandaloneRegistration_RegistersProviderAndBehavior()
    {
        var services = new ServiceCollection().AddLogging();
        var sut = services.AddActiveEntity<Plain, Guid>();
        sut.Configurator.UseInMemoryProvider();
        sut.WithBehavior<ActiveEntityLoggingBehavior<Plain>>();

        sut.Build().ShouldBeSameAs(services);
        sut.Build();

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        scope.ServiceProvider.GetServices<IActiveEntityEntityProvider<Plain, Guid>>().ShouldHaveSingleItem();
        scope.ServiceProvider.GetServices<IActiveEntityBehavior<Plain>>().ShouldHaveSingleItem()
            .ShouldBeOfType<ActiveEntityLoggingBehavior<Plain>>();
    }

    private static ActiveEntityContext<TEntity, Guid> Context<TEntity>(IServiceProvider services)
        where TEntity : ActiveEntity<TEntity, Guid> =>
        new(services.GetRequiredService<IActiveEntityEntityProvider<TEntity, Guid>>(),
            services.GetServices<IActiveEntityBehavior<TEntity>>());

    private sealed class OperationCalls
    {
        public List<(Type EntityType, int Count)> Counts { get; } = [];
    }

    private sealed class CountingBehavior(OperationCalls calls) : IActiveEntityOperationBehavior
    {
        private int count;

        public Task<TResult> ExecuteAsync<TResult>(
            Type entityType, Type providerType, string operation, Func<Task<TResult>> next, CancellationToken cancellationToken)
        {
            calls.Counts.Add((entityType, ++this.count));
            return next();
        }
    }

    private sealed class Plain : ActiveEntity<Plain, Guid>;

    private sealed class AuditOnly : ActiveEntity<AuditOnly, Guid>, IAuditable
    {
        public AuditState AuditState { get; set; } = new();
    }

    private sealed class SoftDelete : ActiveEntity<SoftDelete, Guid>, IAuditable, ISoftDeletable
    {
        public AuditState AuditState { get; set; } = new();

        public bool? Deleted { get; private set; }

        public void SetDeleted(bool value = true) => this.Deleted = value;
    }
}
