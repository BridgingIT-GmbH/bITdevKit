// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Modules;

using BridgingIT.DevKit.Presentation.UnitTests.ModulesFixtures;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Exercises discovery with two marker assemblies and separate providers.</summary>
/// <example><code>tests.Discovery_IsScopedAndRepeatableAndRejectsAnotherOwner();</code></example>
public class ModuleContractRegistrationTests
{
    /// <summary>A disabled provider retains its services and registration metadata.</summary>
    /// <example><code>tests.Discovery_IsScopedAndRepeatableAndRejectsAnotherOwner();</code></example>
    [Fact]
    public void Discovery_IsScopedAndRepeatableAndRejectsAnotherOwner()
    {
        var services = new ServiceCollection();
        var context = services.AddModules();
        var owner = new FixtureModule<int>("Owner", (s, m) => s.AddModuleContracts<ILookup, LookupService>(m));
        context.WithModule(owner);
        owner.Enabled = false;
        services.AddModuleContracts([typeof(ILookup), typeof(LookupService)], owner).ShouldBeSameAs(services);
        services.AddModuleContracts(typeof(ILookup), typeof(LookupService), owner).ShouldBeSameAs(services);
        var other = new FixtureModule<string>("Other", (s, m) => s.AddModuleContracts<ILookup, LookupService>(m));
        Should.Throw<InvalidOperationException>(() => context.WithModule(other)).Message.ShouldContain("Other");

        using var provider = services.BuildServiceProvider();
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();
        var sut = provider.GetRequiredService<IModuleRegistry>();
        sut.Modules.Single().ShouldBeSameAs(owner);
        sut.Contracts.Count.ShouldBe(4);
        sut.Contracts.Count(c => c.Kind == ModuleContractKind.Push).ShouldBe(2);
        sut.Contracts.ShouldAllBe(c => c.Consumers.Count == 0);
        first.ServiceProvider.GetServices<ILookup>().Single().ShouldBeSameAs(first.ServiceProvider.GetRequiredService<ILookup>());
        second.ServiceProvider.GetRequiredService<ILookup>().ShouldNotBeSameAs(first.ServiceProvider.GetRequiredService<ILookup>());
        provider.GetServices<INotificationHandler<Changed>>().ShouldBeEmpty();
    }

    /// <summary>Nested registration restores the calling module and leaves no implicit owner afterward.</summary>
    /// <example><code>tests.Markers_UseOnlyTheCurrentlyRegisteringModule();</code></example>
    [Fact]
    public void Markers_UseOnlyTheCurrentlyRegisteringModule()
    {
        var services = new ServiceCollection();
        var context = services.AddModules();
        var owner = new FixtureModule<int>("Owner", (s, _) =>
        {
            context.WithModule(new FixtureModule<string>("Nested"));
            s.AddModuleContracts([typeof(ILookup), typeof(LookupService)]);
            s.AddModuleContracts(typeof(ILookup), typeof(LookupService));
            s.AddModuleContracts<ILookup, LookupService>();
        });

        context.WithModule(owner);

        Should.Throw<InvalidOperationException>(() => services.AddModuleContracts([typeof(ILookup), typeof(LookupService)]))
            .Message.ShouldContain("IModule.Register");
        using var provider = services.BuildServiceProvider();
        var sut = provider.GetRequiredService<IModuleRegistry>().Contracts;
        sut.Count.ShouldBe(4);
        sut.ShouldAllBe(c => c.Provider == owner);
        services.Count(d => d.ServiceType == typeof(ILookup)).ShouldBe(1);
    }

    /// <summary>Invalid marker collections fail before adding services or contract metadata.</summary>
    /// <example><code>tests.Markers_RequireOneTypePerAssembly();</code></example>
    [Fact]
    public void Markers_RequireOneTypePerAssembly()
    {
        var services = new ServiceCollection();
        var owner = new FixtureModule<int>("Owner");
        services.AddModules().WithModule(owner);

        Should.Throw<ArgumentNullException>(() => services.AddModuleContracts(null, owner));
        Should.Throw<ArgumentException>(() => services.AddModuleContracts([], owner));
        Should.Throw<ArgumentException>(() => services.AddModuleContracts([typeof(ILookup)], owner));
        Should.Throw<ArgumentException>(() => services.AddModuleContracts([typeof(ILookup), typeof(LookupService), typeof(Changed)], owner));
        Should.Throw<ArgumentNullException>(() => services.AddModuleContracts([null, typeof(LookupService)], owner));
        Should.Throw<ArgumentNullException>(() => services.AddModuleContracts([typeof(ILookup), null], owner));

        using var provider = services.BuildServiceProvider();
        var sut = provider.GetRequiredService<IModuleRegistry>();
        sut.Contracts.ShouldBeEmpty();
        services.ShouldNotContain(d => d.ServiceType == typeof(ILookup));
    }

    /// <summary>Invalid mappings fail before registration, and later failures remove only the provider's descriptors.</summary>
    /// <example><code>tests.Failure_DoesNotLeavePartialRegistrationsOrRemoveUnrelatedServices();</code></example>
    [Fact]
    public void Failure_DoesNotLeavePartialRegistrationsOrRemoveUnrelatedServices()
    {
        var services = new ServiceCollection();
        var context = services.AddModules();
        var owner = new FixtureModule<int>("Owner");
        context.WithModule(owner);
        Should.Throw<InvalidOperationException>(() => services.AddModuleContracts<ILookup, string>(owner))
            .Message.ShouldContain(typeof(string).Assembly.FullName);
        Should.Throw<InvalidOperationException>(() => services.AddModuleContracts<ILookup, FirstCandidate>(owner))
            .Message.ShouldContain(nameof(SecondCandidate));
        services.ShouldNotContain(d => d.ServiceType == typeof(ILookup) || d.ServiceType == typeof(IDetails));
        var existing = Substitute.For<ILookup>();
        services.AddSingleton(existing);
        Should.Throw<ApplicationException>(() => context.WithModule(new FixtureModule<bool>("Bad", (s, _) =>
        {
            s.AddModuleContracts([typeof(ILookup), typeof(LookupService)]);
            throw new ApplicationException();
        })));

        Should.Throw<InvalidOperationException>(() => services.AddModuleContracts<ILookup, LookupService>())
            .Message.ShouldContain("IModule.Register");
        services.Single(d => d.ServiceType == typeof(ILookup)).ImplementationInstance.ShouldBeSameAs(existing);
        services.ShouldNotContain(d => d.ServiceType == typeof(IDetails));
        context.WithModule(new FixtureModule<bool>("Retry", (s, m) => s.AddModuleContracts<ILookup, LookupService>(m)));
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IModuleRegistry>().Contracts.Single(c => c.ContractType == typeof(ILookup))
            .Provider.Name.ShouldBe("Retry");
    }
}
