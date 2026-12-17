// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Dashboard;

using System.Net;
using BridgingIT.DevKit.Application.Queueing;
using BridgingIT.DevKit.Presentation;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using BridgingIT.DevKit.Presentation.Web.Queueing.Dashboard.Pages;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using RazorSlices;
using QueueingPageProvider = BridgingIT.DevKit.Presentation.Web.Queueing.Dashboard.DashboardPageProvider;

/// <summary>Exercises the Queueing Overview independently of module contract registration.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~QueueingSubscriptionTests</code></example>
public sealed class QueueingSubscriptionTests
{
    /// <summary>The in-process broker reports one actionable subscription per message with no module required.</summary>
    /// <example><code>await tests.Overview_InProcessSubscription_PreservesBrokerKeys();</code></example>
    [Fact]
    public async Task Overview_InProcessSubscription_PreservesBrokerKeys()
    {
        var services = Services();
        services.AddQueueing().AliveEnabled(false)
            .WithSubscription<LanguageChanged, PreviewHandler>()
            .WithInProcessBroker(new InProcessQueueBrokerConfiguration { QueueNamePrefix = "jobs-" });
        using var provider = services.BuildServiceProvider();
        var broker = provider.GetRequiredService<IQueueBrokerService>();
        var report = (await broker.GetSubscriptionsAsync()).Single();
        await broker.PauseQueueAsync(report.QueueName);
        await broker.PauseMessageTypeAsync(report.MessageType);

        var html = await RenderAsync(provider);

        html.Split("data-subscription-row").Length.ShouldBe(2);
        html.ShouldContain(nameof(PreviewHandler));
        html.ShouldContain("Queue paused");
        html.ShouldContain("Type paused");
        html.ShouldContain($"/ops/queueing/queues/{report.QueueName}/resume");
        html.ShouldContain("/ops/queueing/types/LanguageChanged/resume");
        html.ShouldContain("/ops/queueing/types/LanguageChanged/circuit/reset");
        html.ShouldNotContain("Unknown module");
        html.ShouldNotContain("Declared only");
    }

    /// <summary>Exact pairs identify handler modules, even when two queue messages share a short name.</summary>
    /// <example><code>await tests.Overview_ConflictingNames_PreservesEachHandlerAndUnmatchedReports();</code></example>
    [Fact]
    public async Task Overview_ConflictingNames_PreservesEachHandlerAndUnmatchedReports()
    {
        var services = Services();
        var accessor = Substitute.For<IModuleContextAccessor>();
        var billing = Substitute.For<IModule>();
        billing.Name.Returns("Billing");
        accessor.Find(typeof(PreviewHandler)).Returns(billing);
        services.AddSingleton(accessor);
        var store = new QueueingRegistrationStore();
        store.Add(typeof(LanguageChanged), typeof(PreviewHandler));
        store.Add(typeof(Other.LanguageChanged), typeof(Other.Handler));
        services.AddSingleton(store);
        var broker = Substitute.For<IQueueBrokerService>();
        broker.GetMessageStatsAsync().ReturnsForAnyArgs(new QueueMessageStats());
        broker.GetSubscriptionsAsync().ReturnsForAnyArgs(new[]
        {
            new QueueSubscriptionInfo { MessageType = "LanguageChanged", HandlerType = typeof(PreviewHandler).FullName, QueueName = "billing" },
            new QueueSubscriptionInfo { MessageType = "Imported", HandlerType = "External.ImportHandler", QueueName = "imports" }
        });
        services.AddSingleton(broker);
        using var provider = services.BuildServiceProvider();

        var html = await RenderAsync(provider);

        var rows = html.Split("data-subscription-row").Skip(1).ToArray();
        rows.Length.ShouldBe(3);
        var match = rows.Single(row => row.Contains(nameof(PreviewHandler)));
        match.ShouldContain("Billing");
        match.ShouldContain("/ops/queueing/queues/billing/pause");
        match.ShouldContain("Conflicting subscriptions");
        var other = rows.Single(row => row.Contains("Declared only"));
        other.ShouldNotContain("Billing");
        other.ShouldNotContain("Pause queue");
        rows.Single(row => row.Contains("External.ImportHandler")).ShouldContain("/ops/queueing/queues/imports/pause");
    }

    /// <summary>Declared subscriptions remain visible during failures and without operational services.</summary>
    /// <example><code>await tests.Overview_MissingReports_ShowsReadOnlyDeclarations(true);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Overview_MissingReports_ShowsReadOnlyDeclarations(bool failingService)
    {
        var services = Services();
        services.AddQueueing().AliveEnabled(false).WithSubscription<LanguageChanged, PreviewHandler>();
        if (failingService)
        {
            var service = Substitute.For<IQueueBrokerService>();
            service.GetMessageStatsAsync().ReturnsForAnyArgs(Task.FromException<QueueMessageStats>(new InvalidOperationException()));
            service.GetSubscriptionsAsync().ReturnsForAnyArgs(
                Task.FromException<IEnumerable<QueueSubscriptionInfo>>(new InvalidOperationException()));
            services.AddSingleton(service);
        }

        using var provider = services.BuildServiceProvider();
        var html = await RenderAsync(provider);

        html.ShouldContain(nameof(PreviewHandler));
        html.ShouldContain("Declared only");
        html.ShouldNotContain("Pause queue");
        html.ShouldNotContain("Reset circuit");
        html.ShouldNotContain("dashboard-history-summary");
        html.ShouldNotContain("data-dashboard-query-error");
        if (failingService)
        {
            html.ShouldContain("Broker subscriptions could not be loaded.");
        }
        else
        {
            var context = new DefaultHttpContext { RequestServices = provider };
            var page = new QueueingPageProvider(provider.GetRequiredService<DashboardEndpointsOptions>()).GetPages(context).Single();
            var card = await page.Card(context);
            card.Subtitle.ShouldBe("Subscriptions");
            card.Value.ShouldBe("1");
            (await RenderAsync(provider, messages: true)).ShouldContain("Retained messages are unavailable");
        }
    }

    /// <summary>An empty registration store offers no actions requiring a broker.</summary>
    /// <example><code>await tests.Overview_NoBroker_ExposesNoOperationalTools();</code></example>
    [Fact]
    public async Task Overview_NoBroker_ExposesNoOperationalTools()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDashboard(options => options.AllowAnonymous().WithGroupPath("/ops")
            .WithPluginAssemblyContaining<QueueingPageProvider>());
        builder.Services.AddQueueing().AliveEnabled(false);
        await using var app = builder.Build();
        app.MapEndpoints();
        await app.StartAsync();

        var html = await app.GetTestClient().GetStringAsync("/ops/queueing");

        html.ShouldContain("No queue subscriptions are registered.");
        html.ShouldNotContain("title=\"Purge queue messages\"");
        html.ShouldNotContain("Queueing is not registered");
    }

    private static IServiceCollection Services() => new ServiceCollection()
        .AddLogging().AddSingleton(new DashboardEndpointsOptions { GroupPath = "/ops" });

    private static async Task<string> RenderAsync(IServiceProvider provider, bool messages = false)
    {
        await using var body = new MemoryStream();
        var context = new DefaultHttpContext { RequestServices = provider };
        context.Request.Path = "/ops/queueing/content";
        if (messages) context.Request.QueryString = new("?view=messages");
        context.Response.Body = body;
        var sut = Results.RazorSlice<Data>();
        await sut.ExecuteAsync(context);
        body.Position = 0;
        return WebUtility.HtmlDecode(await new StreamReader(body).ReadToEndAsync());
    }

    /// <summary>Represents a change queued by Customers.</summary>
    /// <example><code>new LanguageChanged()</code></example>
    public sealed class LanguageChanged : QueueMessageBase;

    /// <summary>Receives the change in Billing.</summary>
    /// <example><code>typeof(PreviewHandler)</code></example>
    public sealed class PreviewHandler : IQueueMessageHandler<LanguageChanged>
    {
        /// <inheritdoc />
        public Task Handle(LanguageChanged message, CancellationToken cancellationToken) => throw new InvalidOperationException();
    }

    /// <summary>Declares another queue subscription with the same broker key.</summary>
    /// <example><code>typeof(Other.LanguageChanged)</code></example>
    public static class Other
    {
        /// <summary>Collides with the Customers message at the broker.</summary>
        /// <example><code>new Other.LanguageChanged()</code></example>
        public sealed class LanguageChanged : QueueMessageBase;

        /// <summary>Identifies the second handler.</summary>
        /// <example><code>typeof(Other.Handler)</code></example>
        public sealed class Handler : IQueueMessageHandler<LanguageChanged>
        {
            /// <inheritdoc />
            public Task Handle(LanguageChanged message, CancellationToken cancellationToken) => throw new InvalidOperationException();
        }
    }
}
