// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Integrations;

using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using BridgingIT.DevKit.Presentation;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>Exercises the dashboard through real routing, Razor rendering, policies and antiforgery.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~DashboardTests</code></example>
[Trait("IntegrationPhase", "10")]
public sealed class DashboardTests
{
    /// <summary>Shows protection metadata without a key read, unwrap, probe or management operation.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Secrets_Certificate</code></example>
    [Fact]
    [Trait("Feature", "SecretsEncryption")]
    public async Task Secrets_Certificate_ShowsPassiveStatus()
    {
        var repository = Substitute.For<IManagedSecretRepository, ISecretKeyRepository>();
        repository.CheckReady().Returns(Result.Success());
        repository.ListAsync(Arg.Any<SecretQuery>(), Arg.Any<CancellationToken>()).Returns(Result<SecretPage>.Success(new([])));
        repository.GetEncryptionSummaryAsync(Arg.Any<CancellationToken>()).Returns(Result<SecretEncryptionSummary>.Success(new(true, 0, new Dictionary<string, long>())));
        var settings = new ManagedSecretsOptions();
        settings.SelectCertificate("shipping-key", []);
        await using var app = await StartAsync(services => services.AddSecrets(s => s.WithManagedStore("Test", _ => repository, settings, "store")
            .WithDashboard(d => d.WithReadPolicy("ReadSecrets"))));
        using var sut = Client(app, "secret-reader");
        var page = await sut.GetStringAsync("/ops/secrets/content");
        page.ShouldContain("shipping-key");
        page.ShouldContain("Certificate");
        page.ShouldContain("Not checked");
        page.ShouldNotContain("/rewrap");
        await ((ISecretKeyRepository)repository).DidNotReceiveWithAnyArgs().ReadKeyAsync(default);
        await ((ISecretKeyRepository)repository).DidNotReceiveWithAnyArgs().TryCreateKeyAsync(default, default, default);
    }

    /// <summary>Enables each page separately and confirms repeated registrations leave a single navigation entry.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Pages_AreIndependent</code></example>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Pages_AreIndependent(bool integrations, bool secrets)
    {
        await using var app = await StartAsync(services =>
        {
            if (integrations)
            {
                services.AddCertificates().WithDashboard().WithDashboard();
                services.AddAccessTokens().WithDashboard();
            }

            if (secrets)
            {
                services.AddSecrets(s => s.WithInMemory().WithDashboard().WithDashboard());
            }
        });
        using var sut = Client(app);
        var context = new DefaultHttpContext { RequestServices = app.Services };

        var pages = context.GetDashboardPages();
        pages.Count(p => p.Key == "integrations").ShouldBe(integrations ? 1 : 0);
        pages.Count(p => p.Key == "secrets").ShouldBe(secrets ? 1 : 0);
        var cards = await sut.GetStringAsync("/ops/content");
        Regex.Matches(cards, ">Integrations</h6>").Count.ShouldBe(integrations ? 1 : 0);
        (await sut.GetAsync("/ops/secrets")).StatusCode.ShouldBe(secrets ? HttpStatusCode.OK : HttpStatusCode.NotFound);
        (await sut.GetAsync("/ops/integrations")).StatusCode.ShouldBe(integrations ? HttpStatusCode.OK : HttpStatusCode.NotFound);
        if (integrations)
        {
            pages.Single(p => p.Key == "integrations").RememberedViews.Count.ShouldBe(5);
            foreach (var path in new[] { "", "/access-tokens", "/http-clients", "/diagnostics", "/health" })
            {
                var response = await sut.GetAsync("/ops/integrations" + path + "?filter=part%20one");
                response.EnsureSuccessStatusCode();
                response.Headers.CacheControl.NoStore.ShouldBeTrue();
                var html = await response.Content.ReadAsStringAsync();
                html.ShouldContain("/ops/integrations" + path + "/content?filter=part%20one");
                html.ShouldContain("aria-label=\"Integration views\"");
                html.Contains("id=\"integration-charts\"").ShouldBe(path == "/diagnostics");
                (await sut.GetStringAsync("/ops/integrations" + path + "/content")).ShouldNotContain("Integration views");
            }

            (await sut.GetStringAsync("/ops/integrations/http-clients/content")).ShouldContain("Not configured");
            (await sut.GetStringAsync("/ops/integrations/content")).ShouldContain("No registrations");
        }
    }

    /// <summary>Traverses declared dependencies without resolving a credential, acquiring a token or testing a connection.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Links_ArePassive</code></example>
    [Fact]
    public async Task Links_ArePassiveAndPreserveFilters()
    {
        var secrets = Substitute.For<ISecretProvider>();
        var tokens = Substitute.For<IAccessTokenProvider>();
        var certificates = Substitute.For<ICertificateOperations>();
        var checks = Substitute.For<IExternalApiCheck>();
        checks.GetStatus("orders").Returns(Result<ExternalApiStatus>.Success(new("orders", "Not tested", true, false, "Optional")));
        await using var app = await StartAsync(services =>
        {
            services.AddSecrets(s => s.WithInMemory([SecretRecord.FromText("tls-key", "private")])
                .WithDashboard(d => d.WithReadPolicy("ReadSecrets")));
            services.AddCertificates(c => c.Add("client", b => b.FromSecret("tls-key").OnDemand())).WithDashboard();
            services.AddAccessTokens(t => t.Add("ticket", b => b.Enabled(false))).WithDashboard();
            services.AddHttpClient("orders").Configure(c => c.WithBaseAddress("https://orders.invalid")
                .WithClientCertificate("client").WithAccessToken("ticket")).WithDashboard();
            services.AddSingleton(secrets);
            services.AddSingleton(tokens);
            services.AddSingleton(certificates);
            services.AddSingleton(checks);
        });
        using var sut = Client(app, "manager");

        const string filters = "filter=client&prefix=tls";
        var certificate = WebUtility.HtmlDecode(await sut.GetStringAsync("/ops/integrations?" + filters + "&name=client"));
        certificate.ShouldContain("/ops/secrets?" + filters + "&name=tls-key");
        certificate.ShouldContain("/ops/integrations/http-clients?" + filters + "&name=orders");
        var key = WebUtility.HtmlDecode(await sut.GetStringAsync("/ops/secrets?" + filters + "&name=tls-key"));
        key.ShouldContain("/ops/integrations?" + filters + "&name=client");
        var client = await sut.GetStringAsync("/ops/integrations/http-clients?name=orders");
        client.ShouldContain("Not tested");
        client.ShouldContain("Disabled");
        client.ShouldContain("/ops/integrations/access-tokens?name=ticket");
        var health = await sut.GetStringAsync("/ops/integrations/health/content");
        Regex.Matches(health, ">Secrets provider</a>").Count.ShouldBe(1);
        await sut.GetStringAsync("/ops/integrations/diagnostics/data");
        await sut.GetStringAsync("/ops/secrets/content?prefix=tls");

        using var reader = Client(app, "reader");
        (await reader.GetAsync("/ops/secrets/content")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await reader.GetStringAsync("/ops/integrations?name=client")).ShouldNotContain("tls-key");
        secrets.ReceivedCalls().ShouldBeEmpty();
        tokens.ReceivedCalls().ShouldBeEmpty();
        certificates.ReceivedCalls().ShouldBeEmpty();
        await checks.DidNotReceiveWithAnyArgs().TestAsync(default, default);
    }

    /// <summary>Verifies disabled page keys suppress both operations and cross-page destinations.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~DisabledPage</code></example>
    [Fact]
    public async Task DisabledPage_HasNoRoutesOrLinks()
    {
        await using var app = await StartAsync(services =>
        {
            services.AddCertificates(c => c.Add("client", b => b.FromSecret("unused-material").OnDemand())).WithDashboard();
            services.AddSecrets(s => s.WithInMemory().WithDashboard());
        }, options => options.DisablePages("secrets"));
        using var sut = Client(app, "manager");

        (await sut.GetStringAsync("/ops/integrations?name=client")).ShouldNotContain("unused-material");
        (await sut.GetAsync("/ops/secrets")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await PostAsync(sut, "/ops/secrets/refresh", null, ("name", "unused-material"))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    /// <summary>Shows all traffic in the configured window while bounding only per-client history.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~TrafficWindow</code></example>
    [Fact]
    public async Task TrafficWindow_OutlivesHistory()
    {
        await using var app = await StartAsync(services =>
        {
            foreach (var name in new[] { "orders", "other" })
            {
                services.AddHttpClient(name).Configure(c => c.WithBaseAddress("https://orders.invalid").WithMetrics(false))
                    .ConfigurePrimaryHttpMessageHandler(() => new Partner()).WithDashboard();
            }
        });
        var factory = app.Services.GetRequiredService<IHttpClientFactory>();
        using var partner = factory.CreateClient("orders");
        using var other = factory.CreateClient("other");
        await other.GetStringAsync("/first");
        for (var index = 0; index < 51; index++)
        {
            await partner.GetStringAsync("/" + index);
        }

        using var sut = Client(app);
        var html = await sut.GetStringAsync("/ops/integrations/http-clients?name=orders");
        html.ShouldContain("51 requests");
        html.ShouldContain("Recent requests · 50");
        var provider = app.Services.GetRequiredService<IHttpClientStatusProvider>();
        provider.GetStatus("other").Value.History.Count.ShouldBe(1);
        var status = provider.GetStatus("orders").Value;
        status.History.Count.ShouldBe(50);
        status.Traffic.Requests.ShouldBe(51);
        status.Traffic.SuccessRate.ShouldBe(1d);
    }

    /// <summary>Requires each authorization gate before calling operations, then verifies a successful audit.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Operations_Require</code></example>
    [Theory]
    [InlineData(null, true, "Manage", false)]
    [InlineData("reader", true, "Manage", false)]
    [InlineData("manager", false, "Manage", false)]
    [InlineData("manager", true, null, false)]
    [InlineData("manager", true, "Unknown", false)]
    [InlineData("manager", true, "Manage", true)]
    public async Task Operations_RequireEveryGate(string role, bool enabled, string policy, bool allowed)
    {
        var audit = Substitute.For<ILogger<IntegrationOperationFilter>>();
        var operations = Substitute.For<ICertificateOperations>();
        await using var app = await StartAsync(services =>
        {
            services.AddCertificates(c => c.Add("client", b => b.FromSecret("material").OnDemand()))
                .WithDashboard(d => d.AllowOperations(enabled).WithOperationsPolicy(policy));
            services.AddSingleton(audit);
            services.AddSingleton(operations);
        });
        var status = app.Services.GetRequiredService<ICertificateStatusProvider>().GetStatus("client");
        operations.LoadAsync("client", Arg.Any<CancellationToken>()).Returns(status);
        using var sut = Client(app, role);
        const string path = "/ops/integrations/certificates/load";

        var rejected = await PostAsync(sut, path, null, ("name", "client"));
        rejected.StatusCode.ShouldBe(allowed ? HttpStatusCode.BadRequest : HttpStatusCode.Forbidden);
        rejected.Headers.CacheControl.NoStore.ShouldBeTrue();
        operations.ReceivedCalls().ShouldBeEmpty();
        Audit(audit).ShouldContain("Denied");
        if (!allowed)
        {
            (await sut.GetStringAsync("/ops/integrations?name=client")).ShouldNotContain("action=\"" + path + "\"");
            return;
        }

        var token = await TokenAsync(sut, "/ops/integrations?name=client");
        (await PostAsync(sut, path, "invalid", ("name", "client"))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await PostAsync(sut, "/ops/integrations/certificates/reload", token, ("name", "client"))).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await PostAsync(sut, "/ops/integrations/certificates/reload-all", token)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        operations.ReceivedCalls().ShouldBeEmpty();
        (await PostAsync(sut, path, token, ("name", "client"))).EnsureSuccessStatusCode();
        await operations.Received(1).LoadAsync("client", Arg.Any<CancellationToken>());
        Audit(audit).ShouldContain("Succeeded");
        Audit(audit).ShouldContain("manager");
        Audit(audit).ShouldContain("client");
    }

    /// <summary>Prevents an unconditional write from masquerading as a create-only operation.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Create_RequiresConditionalWrite</code></example>
    [Fact]
    public async Task Create_RequiresConditionalWrite()
    {
        var store = Substitute.For<ISecretStore>();
        store.Capabilities.Returns(new SecretCapabilities(Write: true, Probe: false));
        await using var app = await StartAsync(services => services.AddSecrets(s => s.WithStore("Custom", _ => store)
            .AllowSecretOperations().WithDashboard(d => d.WithManagementPolicy("Manage"))));
        using var sut = Client(app, "manager");
        var token = await TokenAsync(sut, "/ops/secrets");

        var page = await sut.GetStringAsync("/ops/secrets?create=true");
        var response = await PostAsync(sut, "/ops/secrets/create", token, ("name", "shipping"), ("value", "value"));

        page.ShouldNotContain(">Create</a>");
        page.ShouldNotContain("/ops/secrets/create");
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        await store.DidNotReceiveWithAnyArgs().SetAsync(default, default, default);
    }

    /// <summary>Allows explicit cache management independently from write access and enforces host-wide confirmation.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~CacheActions</code></example>
    [Fact]
    public async Task CacheActions_RequirePolicyAndHostConfirmation()
    {
        await using var app = await StartAsync(services => services.AddSecrets(s => s.WithInMemory([SecretRecord.FromText("key", "text")])
            .WithDashboard(d => d.WithManagementPolicy("Manage"))));
        using var sut = Client(app, "manager");
        var token = await TokenAsync(sut, "/ops/secrets?name=key");

        (await PostAsync(sut, "/ops/secrets/create", token, ("name", "new"), ("value", "value"))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await PostAsync(sut, "/ops/secrets/refresh", token, ("name", "key"))).EnsureSuccessStatusCode();
        (await PostAsync(sut, "/ops/secrets/invalidate", token, ("name", "key"))).EnsureSuccessStatusCode();
        (await PostAsync(sut, "/ops/secrets/invalidate-all", token)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await PostAsync(sut, "/ops/secrets/invalidate-all", token, ("confirm", "true"))).EnsureSuccessStatusCode();

        using var reader = Client(app, "reader");
        (await PostAsync(reader, "/ops/secrets/refresh", token, ("name", "key"))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    /// <summary>Confirms a mixed batch once and reports every host registration, including skipped and failed targets.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ReloadAll</code></example>
    [Fact]
    public async Task ReloadAll_ReportsFailuresAndSkippedNames()
    {
        var statuses = Substitute.For<ICertificateStatusProvider>();
        var operations = Substitute.For<ICertificateOperations>();
        await using var app = await StartAsync(services =>
        {
            services.AddCertificates(c => c.Add("unused", b => b.FromSecret("material").OnDemand()))
                .WithDashboard(d => d.AllowOperations().WithOperationsPolicy("Manage"));
            services.AddSingleton(statuses);
            services.AddSingleton(operations);
        });
        var unused = app.Services.GetRequiredService<CertificateProvider>().GetStatus("unused").Value;
        var missing = unused with { Name = "missing", LoadState = CertificateLoadState.Failed, ErrorCode = "CertificateMissing", LastOutcome = "Missing" };
        var active = unused with
        {
            Name = "active", LoadState = CertificateLoadState.Loaded, Validity = CertificateValidity.Valid, IsAvailable = true,
            LastOutcome = "Failed", ErrorCode = "CertificateLoadFailed",
            Details = new("CN=partner", "CN=issuer", "102", "ABC", "api.example.org", DateTimeOffset.UtcNow.AddDays(-40),
                DateTimeOffset.UtcNow.AddDays(40), true, "RSA", 2048, "sha256", "Digital signature", "Client")
        };
        statuses.GetAll().Returns(Result<IReadOnlyList<CertificateStatus>>.Success([unused, missing, active]));
        operations.ReloadAllAsync(Arg.Any<CancellationToken>()).Returns(Result<IReadOnlyList<CertificateStatus>>.Success(
            [unused with { LastOutcome = "Skipped" }, missing, active with { LastOutcome = "Rotated", ErrorCode = null }]));
        using var sut = Client(app, "manager");
        var token = await TokenAsync(sut, "/ops/integrations?filter=active");
        var summary = await sut.GetStringAsync("/ops/integrations/content?status=Failed");
        summary.ShouldContain("Expiration timeline");
        summary.ShouldContain("Valid");
        summary.ShouldContain("active");
        summary.ShouldNotContain("name=unused");

        var response = await PostAsync(sut, "/ops/integrations/certificates/reload-all", token, ("confirm", "true"));

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var report = await response.Content.ReadAsStringAsync();
        report.ShouldContain("unused · Skipped");
        report.ShouldContain("missing · Missing");
        report.ShouldContain("active · Rotated");
        await operations.Received(1).ReloadAllAsync(Arg.Any<CancellationToken>());
    }

    /// <summary>Confirms manual tests are restricted to enabled clients and report safe observations.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ExternalChecks</code></example>
    [Fact]
    public async Task ExternalChecks_OnlyRunOnExplicitEligiblePost()
    {
        var checks = Substitute.For<IExternalApiCheck>();
        var running = new ExternalApiStatus("orders", "Unhealthy", true, false, "Optional", FailureReason: "Timeout");
        checks.GetStatus("orders").Returns(Result<ExternalApiStatus>.Success(running));
        checks.GetStatus("other").Returns(Result<ExternalApiStatus>.Success(new("other", "Disabled", false, false, "None")));
        checks.TestAsync("orders", Arg.Any<CancellationToken>()).Returns(Result<ExternalApiStatus>.Success(
            running with { State = "Healthy", FailureReason = null }));
        await using var app = await StartAsync(services =>
        {
            foreach (var name in new[] { "orders", "other" })
            {
                services.AddHttpClient(name).Configure(c => c.WithBaseAddress("https://orders.invalid"))
                    .WithDashboard(d => d.AllowOperations().WithOperationsPolicy("Manage"));
            }

            services.AddSingleton(checks);
        });
        using var sut = Client(app, "manager");
        var token = await TokenAsync(sut, "/ops/integrations/http-clients?name=orders");
        (await sut.GetStringAsync("/ops/integrations/diagnostics/content")).ShouldContain("Timeout");
        (await PostAsync(sut, "/ops/integrations/http-clients/test", token, ("name", "other"))).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        await checks.DidNotReceiveWithAnyArgs().TestAsync(default, default);

        (await PostAsync(sut, "/ops/integrations/http-clients/test", token, ("name", "orders"))).EnsureSuccessStatusCode();

        await checks.Received(1).TestAsync("orders", Arg.Any<CancellationToken>());
    }

    /// <summary>Verifies the metadata list follows opaque cursors and limits a partial provider to declared names.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Metadata</code></example>
    [Fact]
    public async Task Metadata_PagesAndDisplaysPartialListingsWithoutLookups()
    {
        await using var app = await StartAsync(services => services.AddSecrets(s => s.WithInMemory(Enumerable.Range(1, 51)
            .Select(index => SecretRecord.FromText($"entry-{index:D3}", "unused-value"))).WithDashboard()));
        using var sut = Client(app);
        var first = await sut.GetStringAsync("/ops/secrets/content?prefix=entry");
        var next = Regex.Match(first, "href=\"([^\"]+)\">Next page").Groups[1].Value;
        first.ShouldContain("entry-001");
        first.ShouldNotContain("entry-051");
        next.ShouldContain("prefix=entry");
        (await sut.GetStringAsync(WebUtility.HtmlDecode(next))).ShouldContain("entry-051");

        var reads = 0;
        await using var partial = await StartAsync(services =>
        {
            services.AddSingleton(new SecretConsumer("entry-current", "HttpClients", "shipping"));
            services.AddSecrets(s => s.WithFactory((_, _, _) =>
            {
                reads++;
                return Task.FromResult(SecretFailure.Of<SecretRecord>("SecretMissing"));
            }).WithDashboard());
        });
        using var limited = Client(partial);
        var metadata = await limited.GetStringAsync("/ops/secrets/content");
        metadata.ShouldContain("Partial listing");
        metadata.ShouldContain("entry-current");
        reads.ShouldBe(0);
    }

    internal static async Task<WebApplication> StartAsync(Action<IServiceCollection> configure, Action<DashboardEndpointsOptionsBuilder> dashboard = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddDashboard(options =>
        {
            options.AllowAnonymous().WithGroupPath("/ops");
            dashboard?.Invoke(options);
        });
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy("Manage", p => p.RequireRole("manager"));
            options.AddPolicy("ReadSecrets", p => p.RequireRole("manager", "secret-reader"));
        });
        configure(builder.Services);
        var app = builder.Build();
        app.Use(async (http, next) =>
        {
            if (http.Request.Headers["TestRole"].FirstOrDefault() is { } role)
            {
                http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, role), new Claim(ClaimTypes.Role, role)], "tests"));
            }

            await next();
        });
        app.MapEndpoints();
        await app.StartAsync();
        return app;
    }

    internal static HttpClient Client(WebApplication app, string role = null)
    {
        var client = app.GetTestClient();
        if (role != null)
        {
            client.DefaultRequestHeaders.Add("TestRole", role);
        }

        return client;
    }

    internal static string Audit(ILogger<IntegrationOperationFilter> logger) =>
        string.Join("\n", logger.ReceivedCalls().Where(call => call.GetMethodInfo().Name == "Log").Select(call => call.GetArguments()[2]));

    internal static async Task<string> TokenAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync();
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;
        token.ShouldNotBeEmpty();
        client.DefaultRequestHeaders.Add("Cookie", response.Headers.GetValues("Set-Cookie").Select(cookie => cookie.Split(';')[0]));
        return WebUtility.HtmlDecode(token);
    }

    internal static Task<HttpResponseMessage> PostAsync(HttpClient client, string path, string token, params (string Name, string Value)[] fields)
    {
        var data = fields.ToDictionary(f => f.Name, f => f.Value);
        if (token != null)
        {
            data["__RequestVerificationToken"] = token;
        }

        return client.PostAsync(path, new FormUrlEncodedContent(data));
    }

    private sealed class Partner : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });
    }
}
