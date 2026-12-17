// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.UnitTests.Queueing;

using BridgingIT.DevKit.Application.Queueing;
using Microsoft.Extensions.DependencyInjection;
using static QueueSubscriptionMapTests;

/// <summary>Checks that contract discovery uses the subscriptions of the current host.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ModuleQueueContractTests</code></example>
public sealed class ModuleQueueContractTests
{
    /// <summary>Discovery follows explicit subscriptions in either registration order, without resolving handlers.</summary>
    /// <example><code>tests.Contracts_DeclaredQueueHandler_IdentifiesConsumer(true);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Contracts_DeclaredQueueHandler_IdentifiesConsumer(bool queueingFirst)
    {
        // Arrange
        var services = new ServiceCollection();
        var customers = Substitute.For<IModule>();
        customers.Name.Returns("Customers");
        var billing = Substitute.For<IModule>();
        var accessor = Substitute.For<IModuleContextAccessor>();
        accessor.Find(typeof(FirstTestQueueMessageHandler)).Returns(billing);
        services.AddSingleton(accessor);
        if (queueingFirst) Subscribe(services);
        RegisterCustomers(services, customers);
        if (!queueingFirst) Subscribe(services);
        services.AddTransient<SecondTestQueueMessageHandler>();
        services.AddTransient<FirstTestQueueMessageHandler>(_ => throw new InvalidOperationException("Handler activated."));
        services.AddSingleton<IQueueBroker>(_ => throw new InvalidOperationException("Broker activated."));
        using var host = services.BuildServiceProvider();

        // Act
        var sut = host.GetRequiredService<IModuleRegistry>().Contracts.Single(c => c.ContractType == typeof(TestQueueMessage));

        // Assert
        sut.Kind.ShouldBe(ModuleContractKind.Push);
        sut.Provider.ShouldBeSameAs(customers);
        sut.ImplementationType.ShouldBeNull();
        sut.Consumers.ShouldBe([new(billing, typeof(FirstTestQueueMessageHandler))]);

        var isolated = new ServiceCollection();
        RegisterCustomers(isolated, customers);
        isolated.AddTransient<FirstTestQueueMessageHandler>();
        using var other = isolated.BuildServiceProvider();
        other.GetRequiredService<IModuleRegistry>().Contracts.Single(c => c.ContractType == typeof(TestQueueMessage))
            .Consumers.ShouldBeEmpty();
    }

    /// <summary>Repeating a declaration keeps one pair. Removing a pair or disabling a probe updates discovery.</summary>
    /// <example><code>tests.Build_ChangedSubscriptions_UsesFinalDeclarations();</code></example>
    [Fact]
    public void Build_ChangedSubscriptions_UsesFinalDeclarations()
    {
        // Arrange
        var services = new ServiceCollection();
        Subscribe(services);
        var context = services.AddQueueing().AliveEnabled(false)
            .WithSubscription<TestQueueMessage, FirstTestQueueMessageHandler>()
            .WithSubscription<TestQueueMessage, SecondTestQueueMessageHandler>();
        var customers = Substitute.For<IModule>();
        ModuleContractInfo[] contracts = [
            new(typeof(TestQueueMessage), ModuleContractKind.Push, customers, null, []),
            new(typeof(AliveQueueMessage), ModuleContractKind.Push, customers, null, [])
        ];

        // Act
        var conflicting = ModuleContractConsumerDiscovery.Build(contracts, services, []);
        context.RegistrationStore.Remove(typeof(TestQueueMessage), typeof(FirstTestQueueMessageHandler));
        var sut = ModuleContractConsumerDiscovery.Build(contracts, services, []);

        // Assert
        conflicting[0].Consumers.Count.ShouldBe(2);
        sut[0].Consumers.ShouldBe([new(null, typeof(SecondTestQueueMessageHandler))]);
        sut[1].Consumers.ShouldBeEmpty();
    }

    private static void RegisterCustomers(IServiceCollection services, IModule customers)
    {
        services.AddModules().WithModule(customers);
        services.AddModuleContracts<TestQueueMessage, ModuleQueueContractTests>(customers);
    }

    private static void Subscribe(IServiceCollection services) =>
        services.AddQueueing().WithSubscription<TestQueueMessage, FirstTestQueueMessageHandler>();
}
