// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Modules;

using BridgingIT.DevKit.Presentation.UnitTests.ModulesFixtures;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

/// <summary>Checks the host registry against DI registrations made in either module order.</summary>
/// <example><code>tests.Snapshot_CapturesDirectRegistrationsAndKeepsProviderAfterReplacement(true);</code></example>
public class ModuleContractConsumerTests
{
    /// <summary>Discovers a provider and both kinds of consumers without registering a module or building a host.</summary>
    /// <example><code>tests.Build_DiscoveredContracts_IdentifiesDirectConsumersWithoutAHost();</code></example>
    [Fact]
    public void Build_DiscoveredContracts_IdentifiesDirectConsumersWithoutAHost()
    {
        // Arrange
        var owner = new FixtureModule<int>("Provider");
        var services = new ServiceCollection();
        services.AddScoped<DirectConsumer>();
        services.AddScoped<INotificationHandler<Changed>, ChangeHandler>();

        // Act
        var contracts = ModuleContractDiscovery.Discover(owner, typeof(ILookup).Assembly, typeof(LookupService).Assembly).ToArray();
        var sut = ModuleContractConsumerDiscovery.Build(contracts, services, []);

        // Assert
        contracts.ShouldAllBe(contract => contract.Consumers.Count == 0);
        var pull = sut.Single(contract => contract.ContractType == typeof(ILookup));
        pull.Provider.ShouldBeSameAs(owner);
        pull.ImplementationType.ShouldBe(typeof(LookupService));
        pull.Consumers.Single().ConsumerType.ShouldBe(typeof(DirectConsumer));
        var push = sut.Single(contract => contract.ContractType == typeof(Changed));
        push.ImplementationType.ShouldBeNull();
        push.Consumers.Single().ConsumerType.ShouldBe(typeof(ChangeHandler));
        push.Consumers.Single().Module.ShouldBeNull();
    }

    /// <summary>A temporary provider cannot replace the original host's lazy consumer lookup.</summary>
    /// <example><code>tests.Contracts_SecondProviderDisposed_FirstProviderStillResolvesConsumers();</code></example>
    [Fact]
    public void Contracts_SecondProviderDisposed_FirstProviderStillResolvesConsumers()
    {
        var services = new ServiceCollection();
        var owner = new FixtureModule<int>("Provider", (s, m) => s.AddModuleContracts<ILookup, LookupService>(m));
        services.AddModules().WithModule(owner);
        services.AddScoped<DirectConsumer>();
        using var host = services.BuildServiceProvider();
        var sut = host.GetRequiredService<IModuleRegistry>();

        using (var temporary = services.BuildServiceProvider())
        {
            temporary.GetRequiredService<ModuleRegistry>();
        }

        var contract = sut.Contracts.Single(c => c.ContractType == typeof(ILookup));
        contract.Provider.ShouldBeSameAs(owner);
        contract.Consumers.Single().ConsumerType.ShouldBe(typeof(DirectConsumer));
        sut.ShouldBeSameAs(host.GetRequiredService<ModuleRegistry>());
        sut.Contracts.ShouldBeSameAs(sut.Contracts);
    }

    /// <summary>Compares both registration orders and a host that omits the provider.</summary>
    /// <example><code>tests.Snapshot_CapturesDirectRegistrationsAndKeepsProviderAfterReplacement(false);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Snapshot_CapturesDirectRegistrationsAndKeepsProviderAfterReplacement(bool reverse)
    {
        var services = new ServiceCollection();
        var sut = services.AddModules();
        var owner = new FixtureModule<int>("Provider", (s, m) => s.AddModuleContracts<ILookup, LookupService>(m));
        var consumer = new FixtureModule<string>("Consumer", (s, _) =>
        {
            s.AddScoped<DirectConsumer>().AddScoped<DirectConsumer>().AddScoped<IndirectConsumer>();
            s.AddScoped<INotificationHandler<Changed>, ChangeHandler>();
            s.AddScoped<object>(_ => throw new InvalidOperationException("Never activate a factory."));
        });
        if (reverse)
        {
            sut.WithModule(consumer).WithModule(owner);
        }
        else
        {
            sut.WithModule(owner).WithModule(consumer);
        }

        var accessor = Substitute.For<IModuleContextAccessor>();
        accessor.Find(Arg.Any<Type>()).Returns((IModule)null);
        accessor.Find(typeof(DirectConsumer)).Returns(consumer);
        services.AddSingleton(accessor);
        var replacement = Substitute.For<ILookup>();
        services.Replace(ServiceDescriptor.Singleton(replacement));
        using var host = services.BuildServiceProvider();
        var concrete = host.GetRequiredService<ModuleRegistry>();
        var contracts = concrete.Contracts;
        host.GetRequiredService<IModuleRegistry>().Contracts.ShouldBeSameAs(contracts);
        var pull = contracts.Single(c => c.ContractType == typeof(ILookup));
        pull.Provider.ShouldBeSameAs(owner);
        pull.ImplementationType.ShouldBe(typeof(LookupService));
        pull.Consumers.Single().ShouldBe(new ModuleContractConsumerInfo(consumer, typeof(DirectConsumer)));
        contracts.Single(c => c.ContractType == typeof(Changed)).Consumers.Single()
            .ShouldBe(new ModuleContractConsumerInfo(null, typeof(ChangeHandler)));
        using var scope = host.CreateScope();
        scope.ServiceProvider.GetRequiredService<DirectConsumer>().Lookup.ShouldBeSameAs(replacement);

        var other = new ServiceCollection();
        other.AddModules();
        other.AddTransient<DirectConsumer>();
        using var empty = other.BuildServiceProvider();
        empty.GetRequiredService<IModuleRegistry>().Contracts.ShouldBeEmpty();
        empty.GetRequiredService<DirectConsumer>().Lookup.ShouldBeNull();
        Should.Throw<InvalidOperationException>(() => empty.GetRequiredService<ILookup>());
    }
}
