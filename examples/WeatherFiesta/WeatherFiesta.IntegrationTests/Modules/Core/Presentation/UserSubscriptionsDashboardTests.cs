// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Examples.WeatherFiesta.IntegrationTests.Presentation;

using System.Text.RegularExpressions;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Examples.WeatherFiesta.Presentation.Web.Server.Modules.Core;
using BridgingIT.DevKit.Presentation.Web.Dashboard;

/// <summary>Exercises the administrator dashboard through its HTTP routes and the two application modules.</summary>
/// <example><code>await tests.Edit_SelectedUser_UpdatesProfileAndSubscriptionIndependently();</code></example>
[Collection(WeatherFiestaTestCollection.Name)]
public sealed class UserSubscriptionsDashboardTests(WeatherFiestaApplicationFactory factory, ITestOutputHelper output) : IAsyncLifetime
{
    private const string Page = "/_bdk/dashboard/app/subscriptions/users";
    private const string Content = Page + "/content";

    /// <inheritdoc/>
    public Task InitializeAsync()
    {
        factory.SetOutput(output);
        return factory.ResetDatabaseAsync();
    }

    /// <inheritdoc/>
    public Task DisposeAsync()
    {
        // The authorization test starts a child host whose loggers write to this test's output.
        factory.SetOutput(null);
        ActiveEntityConfigurator.SetGlobalServiceProvider(factory.Services);
        Rule.Settings.Logger = new RuleLogger(factory.Services.GetRequiredService<ILogger<RuleLogger>>());
        Result.Settings.Logger = new ResultLogger(factory.Services.GetRequiredService<ILogger<ResultLogger>>());
        return Task.CompletedTask;
    }

    /// <summary>Protects the shell, user data and all editor actions with the dashboard's administrator policy.</summary>
    /// <example><code>await tests.Routes_WithoutAdministratorAccess_DenyReadsAndWrites();</code></example>
    [Fact]
    public async Task Routes_WithoutAdministratorAccess_DenyReadsAndWrites()
    {
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddDashboard(o => o.Enabled().Authorize(auth => auth
                .UseExistingScheme("UsersDashboardTest").RequireRole(Role.Administrators)));
            services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, ProfilingDashboardAuthenticationHandler>(
                "UsersDashboardTest", _ => { });
        }));
        using var sut = host.CreateClient();
        var user = Page + "/" + TestData.TestUserId;
        foreach (var (method, url) in new[]
        {
            (HttpMethod.Get, Page), (HttpMethod.Get, Content), (HttpMethod.Put, user + "/profile"),
            (HttpMethod.Put, user + "/subscription"), (HttpMethod.Delete, user)
        })
        {
            foreach (var role in new[] { "", "user" })
            {
                using var request = new HttpRequestMessage(method, url);
                request.Headers.Add("X-Requested-With", "fetch");
                if (role.Length > 0)
                {
                    request.Headers.Add("X-Test-Dashboard-Role", role);
                }

                using var response = await sut.SendAsync(request);
                response.StatusCode.ShouldBe(role.Length == 0 ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden, url);
            }
        }
    }

    /// <summary>Checks user matching, output encoding, request verification and writes to the selected account.</summary>
    /// <example><code>await tests.Edit_SelectedUser_UpdatesProfileAndSubscriptionIndependently();</code></example>
    [Fact]
    public async Task Edit_SelectedUser_UpdatesProfileAndSubscriptionIndependently()
    {
        var id = Guid.NewGuid().ToString();
        using (var scope = factory.Services.CreateScope())
        {
            var core = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
            var plans = scope.ServiceProvider.GetRequiredService<SubscriptionsDbContext>();
            var email = EmailAddress.Create("lee@example.org").ThrowIfFailed().Value;
            core.UserProfiles.Add(UserProfile.Create(id, email, "Lee <Admin>"));
            plans.UserSubscriptions.Add(UserSubscription.CreateFree(id));
            await core.SaveChangesAsync();
            await plans.SaveChangesAsync();
        }

        using var sut = factory.CreateClient();
        var page = await sut.GetStringAsync(Page);
        page.ShouldContain(Content);
        var html = await sut.GetStringAsync(Content + "?search=LEE%40example&plan=Free&status=Active");
        html.ShouldContain("Lee &lt;Admin&gt;");
        html.ShouldNotContain(TestData.TestUserId);
        var profile = new UserProfileUpdateModel { Name = "Updated Lee", Email = "new@EXAMPLE.ORG" };
        var user = Page + "/" + id;
        var plan = new AdminSubscriptionUpdateModel
        {
            Plan = "Pro", BillingCycle = "Monthly", Status = "Active", EndDate = new DateTime(2099, 6, 1, 12, 0, 0, DateTimeKind.Utc)
        };

        (await sut.PutAsJsonAsync(user + "/profile", profile)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await sut.PutAsJsonAsync(user + "/subscription", plan)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await sut.DeleteAsync(user)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        AddToken(sut, html);
        var invalid = new AdminSubscriptionUpdateModel
        {
            Plan = "Basic", Status = "Active", BillingCycle = "Monthly", EndDate = DateTime.UnixEpoch
        };
        (await sut.PutAsJsonAsync(user + "/subscription", invalid)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await sut.PutAsJsonAsync(user + "/profile", profile)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await sut.GetStringAsync(Content + "?search=" + id + "&plan=Free")).ShouldContain("Updated Lee");
        (await sut.PutAsJsonAsync(user + "/subscription", plan)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var updated = await sut.GetStringAsync(Content + "?plan=Pro&status=Active");
        updated.ShouldContain("Updated Lee");
        updated.ShouldContain("new@example.org");
        updated.ShouldContain("Monthly");
        updated.ShouldContain("2099-06-01 12:00");
        updated.ShouldNotContain(TestData.TestUserId);
        (await sut.GetStringAsync(Content + "?search=" + id + "&plan=Free")).ShouldContain("No users match");
        (await sut.GetStringAsync(Content + "?search=" + TestData.TestUserId)).ShouldContain("test@example.com");

        plan.Status = "Cancelled";
        plan.EndDate = null;
        (await sut.PutAsJsonAsync(user + "/subscription", plan)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await sut.GetStringAsync(Content + "?status=Cancelled")).ShouldContain(id);
        (await sut.DeleteAsync(user)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await sut.GetStringAsync(Content)).ShouldNotContain(id);
    }

    /// <summary>Reading either side of the list does not provision missing subscriptions or profiles.</summary>
    /// <example><code>await tests.Content_UnmatchedUsers_OffersOnlyAvailableActions();</code></example>
    [Fact]
    public async Task Content_UnmatchedUsers_OffersOnlyAvailableActions()
    {
        var profileId = Guid.NewGuid().ToString();
        var subscriptionId = Guid.NewGuid().ToString();
        using var scope = factory.Services.CreateScope();
        var core = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
        var subscriptions = scope.ServiceProvider.GetRequiredService<SubscriptionsDbContext>();
        var email = EmailAddress.Create("pat@example.org").ThrowIfFailed().Value;
        core.UserProfiles.Add(UserProfile.Create(profileId, email, "Pat"));
        subscriptions.UserSubscriptions.Add(UserSubscription.CreateFree(subscriptionId));
        await core.SaveChangesAsync();
        await subscriptions.SaveChangesAsync();
        using var sut = factory.CreateClient();

        var profile = await sut.GetStringAsync(Content + "?search=" + profileId);
        var subscription = await sut.GetStringAsync(Content + "?search=" + subscriptionId);

        profile.ShouldContain("No subscription");
        profile.ShouldContain("data-action=\"profile\"");
        profile.ShouldNotContain("data-action=\"subscription\"");
        subscription.ShouldContain("No profile");
        subscription.ShouldContain("data-action=\"subscription\"");
        subscription.ShouldNotContain("data-action=\"delete\"");
        (await subscriptions.UserSubscriptions.AnyAsync(s => s.UserId == profileId)).ShouldBeFalse();
        (await core.UserProfiles.AnyAsync(p => p.UserId == subscriptionId)).ShouldBeFalse();
    }

    private static void AddToken(HttpClient client, string html)
    {
        var token = Regex.Match(html, "data-token=\"([^\"]+)\"").Groups[1].Value;
        var header = Regex.Match(html, "data-header=\"([^\"]+)\"").Groups[1].Value;
        token.ShouldNotBeNullOrEmpty();
        client.DefaultRequestHeaders.Add(header, token);
    }
}
