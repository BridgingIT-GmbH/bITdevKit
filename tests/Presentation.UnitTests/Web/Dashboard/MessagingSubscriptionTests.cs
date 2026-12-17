// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Dashboard;

using System.Net;
using BridgingIT.DevKit.Application.Messaging;
using BridgingIT.DevKit.Presentation;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using BridgingIT.DevKit.Presentation.Web.Messaging.Dashboard.Pages;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using RazorSlices;
using MessagingPageProvider = BridgingIT.DevKit.Presentation.Web.Messaging.Dashboard.DashboardPageProvider;

/// <summary>Exercises the Messaging Overview with and without a retained message store or modules.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~MessagingSubscriptionTests</code></example>
[Collection(ProcessWideStateTestCollection.Name)]
public sealed class MessagingSubscriptionTests
{
    /// <summary>One host can inspect its in-process subscriptions before publishing a message.</summary>
    /// <example><code>await tests.Overview_InProcessWithoutModules_GroupsSubscribedHandlers();</code></example>
    [Fact]
    public async Task Overview_InProcessWithoutModules_GroupsSubscribedHandlers()
    {
        var aliveEnabled = ServiceCollectionMessagingExtensions.GetSubscriptions()
            .Contains((typeof(AliveMessage), typeof(AliveMessageHandler)));
        try
        {
            var services = Services();
            services.AddMessaging().AliveEnabled(false)
                .WithSubscription<CustomerChangedMessage, OrderHandler>()
                .WithSubscription<CustomerChangedMessage, InvoiceHandler>()
                .WithInProcessBroker();
            using var provider = services.BuildServiceProvider();

            var html = await RenderAsync(provider);
            var context = new DefaultHttpContext { RequestServices = provider };
            var page = new MessagingPageProvider(provider.GetRequiredService<DashboardEndpointsOptions>()).GetPages(context).Single();
            var card = await page.Card(context);

            html.Split("data-subscription-row").Length.ShouldBe(2);
            html.ShouldContain("2 handlers");
            html.ShouldContain(nameof(CustomerChangedMessage));
            html.ShouldContain(nameof(OrderHandler));
            html.ShouldContain(nameof(InvoiceHandler));
            html.ShouldNotContain("Unknown module");
            html.ShouldNotContain("Pause message type");
            html.ShouldNotContain("Messaging is not registered");
            html.ShouldNotContain("dashboard-history-summary");
            card.Value.ShouldBe("2");
            card.Subtitle.ShouldBe("Subscriptions");
            (await RenderAsync(provider, messages: true)).ShouldContain("Retained messages are unavailable");
        }
        finally
        {
            ServiceCollectionMessagingExtensions.SetSubscription(typeof(CustomerChangedMessage), typeof(OrderHandler), false);
            ServiceCollectionMessagingExtensions.SetSubscription(typeof(CustomerChangedMessage), typeof(InvoiceHandler), false);
            ServiceCollectionMessagingExtensions.SetSubscription(typeof(AliveMessage), typeof(AliveMessageHandler), aliveEnabled);
        }
    }

    /// <summary>Handler ownership and broker controls enrich the same group without duplicating handlers.</summary>
    /// <example><code>await tests.Overview_BrokerSubscriptions_ShowsModulesAndOneAction(true, true);</code></example>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task Overview_BrokerSubscriptions_ShowsModulesAndOneAction(bool supportsPause, bool paused)
    {
        var services = Services();
        var orders = Substitute.For<IModule>();
        orders.Name.Returns("Orders");
        var billing = Substitute.For<IModule>();
        billing.Name.Returns("Billing");
        var accessor = Substitute.For<IModuleContextAccessor>();
        accessor.Find(typeof(OrderHandler)).Returns(orders);
        accessor.Find(typeof(InvoiceHandler)).Returns(billing);
        services.AddSingleton(accessor);
        var order = new MessageSubscriptionRegistration(typeof(CustomerChangedMessage), typeof(OrderHandler));
        var invoice = new MessageSubscriptionRegistration(typeof(CustomerChangedMessage), typeof(InvoiceHandler));
        services.AddSingleton(order).AddSingleton(invoice).AddSingleton(invoice);
        var broker = Substitute.For<IMessageBrokerService>();
        broker.GetMessageStatsAsync().ReturnsForAnyArgs(new BrokerMessageStats());
        broker.GetSummaryAsync().ReturnsForAnyArgs(new BrokerMessageBrokerSummary { Capabilities = new() { SupportsPauseResume = supportsPause } });
        broker.GetSubscriptionsAsync().ReturnsForAnyArgs(new[] { invoice, order }.Select(pair => new BrokerMessageSubscriptionInfo
        {
            MessageType = pair.MessageType.PrettyName(false),
            HandlerType = pair.HandlerType.FullName,
            IsMessageTypePaused = paused
        }));
        services.AddSingleton(broker);
        using var provider = services.BuildServiceProvider();

        var html = await RenderAsync(provider);

        html.ShouldContain("2 handlers");
        html.ShouldContain("Orders");
        html.ShouldContain("Billing");
        html.Split("data-subscription-row").Length.ShouldBe(2);
        html.Split("/ops/messaging/types/CustomerChangedMessage/").Length.ShouldBe(supportsPause ? 2 : 1);
        if (supportsPause)
        {
            html.ShouldContain(paused ? "/resume" : "/pause");
        }
    }

    /// <summary>Legacy brokers can supply subscriptions without typed declarations.</summary>
    /// <example><code>await tests.Overview_BrokerOnly_PreservesHandlerNames();</code></example>
    [Fact]
    public async Task Overview_BrokerOnly_PreservesHandlerNames()
    {
        var services = Services();
        var broker = Substitute.For<IMessageBrokerService>();
        broker.GetMessageStatsAsync().ReturnsForAnyArgs(new BrokerMessageStats());
        broker.GetSubscriptionsAsync().ReturnsForAnyArgs(new[]
        {
            new BrokerMessageSubscriptionInfo { MessageType = "OrderPlaced", HandlerType = "Orders.OrderPlacedHandler" }
        });
        services.AddSingleton(broker);
        using var provider = services.BuildServiceProvider();

        var html = await RenderAsync(provider);

        html.ShouldContain("1 handler");
        html.ShouldContain("Orders.OrderPlacedHandler");
    }

    /// <summary>A host can inspect an empty subscription list without starting its broker.</summary>
    /// <example><code>await tests.Overview_EmptyBroker_HidesStorageActions();</code></example>
    [Fact]
    public async Task Overview_EmptyBroker_HidesStorageActions()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDashboard(options => options.AllowAnonymous().WithGroupPath("/ops")
            .WithPluginAssemblyContaining<MessagingPageProvider>());
        builder.Services.AddSingleton<IMessageBroker>(_ => throw new InvalidOperationException("Do not start the broker."));
        await using var app = builder.Build();
        app.MapEndpoints();
        await app.StartAsync();

        var html = await app.GetTestClient().GetStringAsync("/ops/messaging");

        html.ShouldContain("No message subscriptions are registered.");
        html.ShouldNotContain("title=\"Purge broker messages\"");
        html.ShouldNotContain("Messaging is not registered");
    }

    /// <summary>Store failures leave the host's own registration list available without stale controls.</summary>
    /// <example><code>await tests.Overview_BrokerUnavailable_ShowsDeclaredHandlers();</code></example>
    [Fact]
    public async Task Overview_BrokerUnavailable_ShowsDeclaredHandlers()
    {
        var services = Services();
        services.AddSingleton(new MessageSubscriptionRegistration(typeof(CustomerChangedMessage), typeof(OrderHandler)));
        var service = Substitute.For<IMessageBrokerService>();
        service.GetMessageStatsAsync().ReturnsForAnyArgs(Task.FromException<BrokerMessageStats>(new InvalidOperationException()));
        service.GetSubscriptionsAsync().ReturnsForAnyArgs(
            Task.FromException<IEnumerable<BrokerMessageSubscriptionInfo>>(new InvalidOperationException()));
        services.AddSingleton(service);
        using var provider = services.BuildServiceProvider();

        var html = await RenderAsync(provider);

        html.ShouldContain("Message statistics could not be loaded.");
        html.ShouldContain(nameof(OrderHandler));
        html.ShouldNotContain("dashboard-history-summary");
        html.ShouldNotContain("Pause message type");
    }

    private static IServiceCollection Services() => new ServiceCollection()
        .AddLogging().AddSingleton(new DashboardEndpointsOptions { GroupPath = "/ops" });

    private static async Task<string> RenderAsync(IServiceProvider provider, bool messages = false)
    {
        await using var body = new MemoryStream();
        var context = new DefaultHttpContext { RequestServices = provider };
        context.Request.Path = "/ops/messaging/content";
        if (messages) context.Request.QueryString = new("?view=messages");
        context.Response.Body = body;
        var sut = Results.RazorSlice<Data>();
        await sut.ExecuteAsync(context);
        body.Position = 0;
        return WebUtility.HtmlDecode(await new StreamReader(body).ReadToEndAsync());
    }

    /// <summary>A public message independent of module contracts.</summary>
    /// <example><code>new CustomerChangedMessage()</code></example>
    public sealed class CustomerChangedMessage : MessageBase;

    /// <summary>Records the Orders subscription without allowing message handling during inspection.</summary>
    /// <example><code>typeof(OrderHandler)</code></example>
    public sealed class OrderHandler : IMessageHandler<CustomerChangedMessage>
    {
        /// <inheritdoc/>
        public Task Handle(CustomerChangedMessage message, CancellationToken cancellationToken) => throw new InvalidOperationException();
    }

    /// <summary>Records the Billing subscription without allowing message handling during inspection.</summary>
    /// <example><code>typeof(InvoiceHandler)</code></example>
    public sealed class InvoiceHandler : IMessageHandler<CustomerChangedMessage>
    {
        /// <inheritdoc/>
        public Task Handle(CustomerChangedMessage message, CancellationToken cancellationToken) => throw new InvalidOperationException();
    }
}
