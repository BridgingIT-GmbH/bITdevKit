// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Modules;

using System.Net;
using BridgingIT.DevKit.Application.Messaging;
using BridgingIT.DevKit.Application.Queueing;
using BridgingIT.DevKit.Presentation.UnitTests.ModulesFixtures;
using BridgingIT.DevKit.Presentation.Web;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Exercises the Modules page and its fragments through the dashboard HTTP routes.</summary>
/// <example><code>await tests.Authorization_CoversPagesAndFragments();</code></example>
public sealed class ModulesDashboardTests
{
    /// <summary>Checks navigation, filtering and inspection without activating consumers.</summary>
    /// <example><code>await tests.Dashboard_PreservesRegisteredConsumersAndNeverActivatesThem();</code></example>
    [Fact]
    public async Task Dashboard_PreservesRegisteredConsumersAndNeverActivatesThem()
    {
        await using var app = await Start(services =>
        {
            services.AddModules().WithModule(new FixtureModule<int>("Members", (s, m) => s.AddModuleContracts<ILookup, LookupService>(m)));
            services.AddScoped<NeverActivate>();
        });
        var client = app.GetTestClient();
        var overview = await client.GetStringAsync("/ops/modules?module=Members");
        overview.ShouldContain("Registered dependencies");
        overview.ShouldNotContain("<th>Registration</th>");
        overview.ShouldNotContain("<th>Priority</th>");
        overview.ShouldContain("colspan=\"4\"");
        overview.ShouldContain("Registered · Priority 99");
        overview.ShouldContain("/ops/modules/contracts?contract=");
        overview.ShouldContain(nameof(IDetails));
        var contracts = await client.GetStringAsync("/ops/modules/contracts");
        contracts.ShouldContain("Unknown module");
        contracts.ShouldContain("No known consumers");
        contracts.ShouldContain("/ops/modules?module=Members");
        var selected = Uri.EscapeDataString(typeof(ILookup).AssemblyQualifiedName);
        var filtered = await client.GetStringAsync("/ops/modules/contracts/content?consumer=Unknown%20module&provider=Members&kind=Pull&q=LoOk&contract=" + selected);
        filtered.ShouldContain(nameof(NeverActivate));
        filtered.ShouldContain("open=");
        filtered.ShouldNotContain(nameof(IDetails));
        (await client.GetStringAsync("/ops/modules/contracts?q=missing")).ShouldContain("No matching contracts");
    }

    /// <summary>Both tabs distinguish the three Push mechanisms and keep a single Push filter.</summary>
    /// <example><code>await tests.Contracts_PushFilter_IncludesAllDeliveryMechanisms();</code></example>
    [Fact]
    public async Task Contracts_PushFilter_IncludesAllDeliveryMechanisms()
    {
        var provider = new FixtureModule<int>("Provider");
        var consumer = new FixtureModule<string>("Consumer");
        await using var app = await Start(services =>
        {
            var registry = Substitute.For<IModuleRegistry>();
            registry.Modules.Returns([provider, consumer]);
            registry.Contracts.Returns([
                new(typeof(ILookup), ModuleContractKind.Pull, provider, typeof(LookupService), []),
                new(typeof(Changed), ModuleContractKind.Push, provider, null, []),
                new(typeof(AliveQueueMessage), ModuleContractKind.Push, provider, null, [new(consumer, typeof(AliveQueueMessageHandler))]),
                new(typeof(AliveMessage), ModuleContractKind.Push, provider, null, [new(consumer, typeof(AliveMessageHandler))])
            ]);
            services.AddSingleton(registry);
        });
        var client = app.GetTestClient();

        var push = WebUtility.HtmlDecode(await client.GetStringAsync("/ops/modules/contracts/content?kind=Push"));
        var filtered = await client.GetStringAsync("/ops/modules/contracts/content?kind=Push&consumer=Consumer");
        var overview = WebUtility.HtmlDecode(await client.GetStringAsync("/ops/modules/content?module=Consumer"));

        push.ShouldContain("Push · Notification");
        push.ShouldContain("Push · Message");
        push.ShouldContain("Push · Queue");
        push.ShouldNotContain(nameof(ILookup));
        filtered.ShouldContain(nameof(AliveMessageHandler));
        filtered.ShouldContain(nameof(AliveQueueMessageHandler));
        filtered.ShouldNotContain(typeof(Changed).FullName);
        overview.ShouldContain("Push · Message");
        overview.ShouldContain("Push · Queue");
        overview.ShouldContain(nameof(AliveQueueMessageHandler));
        overview.ShouldContain(nameof(AliveMessageHandler));
    }

    /// <summary>Distinguishes empty registrations from unavailable metadata.</summary>
    /// <example><code>await tests.Catalog_HandlesAvailability("empty", "No modules registered");</code></example>
    [Theory]
    [InlineData("none", "Module information unavailable")]
    [InlineData("empty", "No modules registered")]
    [InlineData("modules", "No public contracts registered")]
    [InlineData("error", "Contract information unavailable")]
    public async Task Catalog_HandlesAvailability(string state, string expected)
    {
        await using var app = await Start(s =>
        {
            if (state == "none") return;
            var context = s.AddModules();
            if (state == "empty") return;
            var owner = new FixtureModule<int>("Members");
            context.WithModule(owner);
            if (state == "error")
            {
                var failing = Substitute.For<IModuleRegistry>();
                failing.Modules.Returns([owner]);
                failing.Contracts.Returns(_ => throw new InvalidOperationException("private data"));
                s.AddSingleton(failing);
            }
        });
        var client = app.GetTestClient();
        var html = await client.GetStringAsync(state == "modules" ? "/ops/modules/contracts/content" : "/ops/modules/content");
        html.ShouldContain(expected);
        if (state == "error")
        {
            html.ShouldContain("Members");
            html.ShouldContain("Unavailable");
            html.ShouldNotContain("private data");
        }
    }

    /// <summary>Checks direct page requests and refresh fragments against the dashboard policy.</summary>
    /// <example><code>await tests.Authorization_CoversPagesAndFragments();</code></example>
    [Fact]
    public async Task Authorization_CoversPagesAndFragments()
    {
        await using var app = await Start(s => s.AddModules(), true);
        var client = app.GetTestClient();
        foreach (var route in new[] { "", "/content", "/contracts", "/contracts/content" })
        {
            var response = await client.GetAsync("/ops/modules" + route);
            response.StatusCode.ShouldBeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.Redirect);
        }
    }

    /// <summary>Keeps ambiguous contract names individually selectable and preserves full consumer identities.</summary>
    /// <example><code>await tests.Contracts_SelectByFullIdentity();</code></example>
    [Fact]
    public async Task Contracts_SelectByFullIdentity()
    {
        var owner = new FixtureModule<int>("Members");
        var first = typeof(First.Changed);
        var second = typeof(Second.Changed);
        var longName = typeof(ConsumerWithAnIntentionallyLongNameThatShouldBeShortenedButRemainAccessibleInTheExpandedDetails);
        await using var app = await Start(services =>
        {
            var registry = Substitute.For<IModuleRegistry>();
            registry.Modules.Returns([owner]);
            registry.Contracts.Returns([
                new(first, ModuleContractKind.Push, owner, null, []),
                new(second, ModuleContractKind.Push, owner, null, [new(null, longName)])
            ]);
            services.AddSingleton(registry);
        });

        var selected = Uri.EscapeDataString(second.AssemblyQualifiedName);
        var html = WebUtility.HtmlDecode(await app.GetTestClient().GetStringAsync(
            "/ops/modules/contracts/content?contract=" + selected));

        html.ShouldContain(first.AssemblyQualifiedName);
        html.ShouldContain(second.AssemblyQualifiedName);
        html.ShouldContain(longName.FullName);
        var selectedRow = html.Split("<details").Single(part => part.Contains("open="));
        selectedRow.ShouldContain(second.AssemblyQualifiedName);
        selectedRow.ShouldNotContain(first.AssemblyQualifiedName);
    }

    /// <summary>First namespace for duplicate names.</summary>
    /// <example><code>typeof(First.Changed)</code></example>
    public static class First
    {
        /// <summary>First public change type.</summary>
        /// <example><code>new First.Changed()</code></example>
        public sealed class Changed : NotificationBase;
    }

    /// <summary>Second namespace for duplicate names.</summary>
    /// <example><code>typeof(Second.Changed)</code></example>
    public static class Second
    {
        /// <summary>Second public change type.</summary>
        /// <example><code>new Second.Changed()</code></example>
        public sealed class Changed : NotificationBase;
    }

    /// <summary>Exercises the shared type name shortener.</summary>
    /// <example>Expand the second change to see the full type in its title.</example>
    public sealed class ConsumerWithAnIntentionallyLongNameThatShouldBeShortenedButRemainAccessibleInTheExpandedDetails;

    private static async Task<WebApplication> Start(Action<IServiceCollection> setup, bool protect = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("test").AddCookie("test");
        builder.Services.AddAuthorization();
        setup(builder.Services);
        builder.Services.AddDashboard(options =>
        {
            options.WithGroupPath("/ops");
            if (protect) options.Authorize();
            else options.AllowAnonymous();
        });
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapEndpoints();
        await app.StartAsync();
        return app;
    }

    public sealed class NeverActivate
    {
        public NeverActivate(ILookup lookup) => throw new InvalidOperationException();
    }
}
