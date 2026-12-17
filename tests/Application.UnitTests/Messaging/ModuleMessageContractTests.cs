// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.UnitTests.Messaging;

using System.Transactions;
using BridgingIT.DevKit.Application.Messaging;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Exercises the shared broker and the module registry against the same startup subscriptions.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ModuleMessageContractTests</code></example>
[Collection(ProcessWideStateTestCollection.Name)]
public sealed class ModuleMessageContractTests : IDisposable
{
    private readonly bool aliveEnabled = ServiceCollectionMessagingExtensions.GetSubscriptions()
        .Contains((typeof(AliveMessage), typeof(AliveMessageHandler)));

    /// <summary>Only explicitly subscribed handlers receive the committed snapshot.</summary>
    /// <example><code>await tests.Publish_CommittedChange_ReachesEachSubscriberOnce(2);</code></example>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Publish_CommittedChange_ReachesEachSubscriberOnce(int count)
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();
        var messaging = services.AddMessaging();
        var orders = new OrdersHandler();
        var billing = new BillingHandler();
        var unsubscribed = new UnsubscribedHandler();
        services.AddSingleton(orders).AddSingleton(billing).AddSingleton(unsubscribed);
        if (count > 0) messaging.WithSubscription<CustomerChangedMessage, OrdersHandler>();
        if (count > 1) messaging.WithSubscription<CustomerChangedMessage, BillingHandler>();
        messaging.WithInProcessBroker(new InProcessMessageBrokerConfiguration { ProcessDelay = 0 });
        using var host = services.BuildServiceProvider();
        var sut = host.GetRequiredService<IMessageBroker>();
        var customer = new CustomerInfo(Guid.NewGuid(), "Ada");
        using var transaction = new CommittableTransaction();

        // Act
        await CommitAndPublishAsync(transaction, sut, customer);

        // Assert
        orders.Received.ShouldBe(count > 0 ? [customer] : Array.Empty<CustomerInfo>());
        billing.Received.ShouldBe(count > 1 ? [customer] : Array.Empty<CustomerInfo>());
        unsubscribed.Received.ShouldBeEmpty();
    }

    /// <summary>Exercises the publisher's explicit commit boundary with a transaction that must abort.</summary>
    /// <example><code>await tests.Publish_AbortedCommit_SkipsPublication();</code></example>
    [Fact]
    public async Task Publish_AbortedCommit_SkipsPublication()
    {
        var sut = Substitute.For<IMessageBroker>();
        using var transaction = new CommittableTransaction();
        using var pending = transaction.DependentClone(DependentCloneOption.RollbackIfNotComplete);

        await Should.ThrowAsync<TransactionAbortedException>(() =>
            CommitAndPublishAsync(transaction, sut, new CustomerInfo(Guid.NewGuid(), "Ada")));

        await sut.DidNotReceiveWithAnyArgs().Publish(default);
    }

    /// <summary>Finds only the two declared handlers, independent of registration order and other hosts.</summary>
    /// <example><code>tests.Contracts_HostSubscriptions_IdentifyDirectConsumers(true);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Contracts_HostSubscriptions_IdentifyDirectConsumers(bool messagingFirst)
    {
        var services = new ServiceCollection();
        var customers = Substitute.For<IModule>();
        customers.Name.Returns("Customers");
        var orders = Substitute.For<IModule>();
        var billing = Substitute.For<IModule>();
        var accessor = Substitute.For<IModuleContextAccessor>();
        accessor.Find(typeof(OrdersHandler)).Returns(orders);
        accessor.Find(typeof(BillingHandler)).Returns(billing);
        services.AddSingleton(accessor);
        if (messagingFirst) Subscribe(services);
        RegisterCustomers(services, customers);
        if (!messagingFirst) Subscribe(services);
        services.AddSingleton<IMessageBroker>(_ => throw new InvalidOperationException("Do not start the broker."));
        using var host = services.BuildServiceProvider();

        var sut = host.GetRequiredService<IModuleRegistry>().Contracts.Single(c => c.ContractType == typeof(CustomerChangedMessage));

        sut.Provider.ShouldBeSameAs(customers);
        sut.Kind.ShouldBe(ModuleContractKind.Push);
        sut.ImplementationType.ShouldBeNull();
        sut.Consumers.ShouldBe([new(billing, typeof(BillingHandler)), new(orders, typeof(OrdersHandler))]);

        var otherServices = new ServiceCollection();
        RegisterCustomers(otherServices, customers);
        otherServices.AddTransient<OrdersHandler>();
        using var other = otherServices.BuildServiceProvider();
        other.GetRequiredService<IModuleRegistry>().Contracts.Single(c => c.ContractType == typeof(CustomerChangedMessage))
            .Consumers.ShouldBeEmpty();
    }

    /// <summary>Preserves unknown consumers once and ignores subscriptions to unrelated messages.</summary>
    /// <example><code>tests.Build_RepeatedDeclarations_ListsUnattributedSubscriberOnce();</code></example>
    [Fact]
    public void Build_RepeatedDeclarations_ListsUnattributedSubscriberOnce()
    {
        var services = new ServiceCollection();
        var subscription = new MessageSubscriptionRegistration(typeof(CustomerChangedMessage), typeof(OrdersHandler));
        services.AddSingleton(subscription).AddSingleton(subscription);
        services.AddSingleton(new MessageSubscriptionRegistration(typeof(AliveMessage), typeof(AliveMessageHandler)));
        var contract = new ModuleContractInfo(typeof(CustomerChangedMessage), ModuleContractKind.Push, Substitute.For<IModule>(), null, []);

        var sut = ModuleContractConsumerDiscovery.Build([contract], services, []);

        sut.Single().Consumers.Single().ShouldBe(new ModuleContractConsumerInfo(null, typeof(OrdersHandler)));
    }

    /// <summary>Restores the process-wide broker declarations after each isolated case.</summary>
    /// <example><code>tests.Dispose();</code></example>
    public void Dispose()
    {
        ServiceCollectionMessagingExtensions.SetSubscription(typeof(CustomerChangedMessage), typeof(OrdersHandler), false);
        ServiceCollectionMessagingExtensions.SetSubscription(typeof(CustomerChangedMessage), typeof(BillingHandler), false);
        ServiceCollectionMessagingExtensions.SetSubscription(typeof(AliveMessage), typeof(AliveMessageHandler), this.aliveEnabled);
    }

    private static async Task CommitAndPublishAsync(CommittableTransaction transaction, IMessageBroker broker, CustomerInfo customer)
    {
        transaction.Commit();
        await broker.Publish(new CustomerChangedMessage(customer));
    }

    private static void RegisterCustomers(IServiceCollection services, IModule customers)
    {
        services.AddModules().WithModule(customers);
        services.AddModuleContracts<CustomerChangedMessage, ModuleMessageContractTests>(customers);
    }

    private static void Subscribe(IServiceCollection services)
    {
        services.AddMessaging()
            .WithSubscription<CustomerChangedMessage, OrdersHandler>()
            .WithSubscription<CustomerChangedMessage, BillingHandler>();
        services.AddTransient<UnsubscribedHandler>();
    }

    /// <summary>Public customer snapshot.</summary>
    /// <example><code>new CustomerInfo(id, "Ada")</code></example>
    public sealed record CustomerInfo(Guid Id, string Name);

    /// <summary>Reports a committed change to the customer.</summary>
    /// <example><code>new CustomerChangedMessage(customer)</code></example>
    public sealed class CustomerChangedMessage(CustomerInfo customer) : MessageBase
    {
        /// <summary>Gets the snapshot at commit time.</summary>
        /// <example><code>var name = message.Customer.Name;</code></example>
        public CustomerInfo Customer { get; } = customer;
    }

    /// <summary>Collects deliveries in the handler instance owned by each test.</summary>
    /// <example><code>orders.Received.Single().ShouldBe(customer);</code></example>
    public abstract class RecordingHandler : IMessageHandler<CustomerChangedMessage>
    {
        /// <summary>Gets the snapshots seen by this subscriber.</summary>
        /// <example><code>billing.Received.ShouldBeEmpty();</code></example>
        public List<CustomerInfo> Received { get; } = [];

        /// <inheritdoc/>
        public Task Handle(CustomerChangedMessage message, CancellationToken cancellationToken)
        {
            this.Received.Add(message.Customer);
            return Task.CompletedTask;
        }
    }

    /// <summary>Receives changes for Orders.</summary>
    /// <example><code>new OrdersHandler()</code></example>
    public sealed class OrdersHandler : RecordingHandler;

    /// <summary>Receives changes for Billing.</summary>
    /// <example><code>new BillingHandler()</code></example>
    public sealed class BillingHandler : RecordingHandler;

    /// <summary>A registered handler with no subscription.</summary>
    /// <example><code>new UnsubscribedHandler()</code></example>
    public sealed class UnsubscribedHandler : RecordingHandler;
}
