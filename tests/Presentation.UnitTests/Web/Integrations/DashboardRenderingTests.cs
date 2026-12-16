// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Integrations;

using System.Net;
using Microsoft.Extensions.DependencyInjection;
using static DashboardTests;

/// <summary>Verifies server-rendered navigation, responsive controls and encoded metadata without a browser dependency.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~DashboardRenderingTests</code></example>
[Trait("IntegrationPhase", "11")]
public sealed class DashboardRenderingTests
{
    /// <summary>Checks both pages inherit the theme palette and expose keyboard-accessible dialog controls for long names.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Rendering_Encodes</code></example>
    [Theory]
    [InlineData("secrets")]
    [InlineData("integrations")]
    public async Task Rendering_EncodesIdentifiersAndUsesResponsiveTheme(string page)
    {
        var name = new string('a', 150) + "\"<&'data-unsafe>";
        await using var app = await StartAsync(services =>
        {
            services.AddSecrets(s => s.WithInMemory([SecretRecord.FromText(name, "hidden-content")]).AllowSecretOperations()
                .WithDashboard(d => d.WithManagementPolicy("Manage")));
            services.AddCertificates(c => c.Add(name, b => b.FromSecret(name).OnDemand()))
                .WithDashboard(d => d.AllowOperations().WithOperationsPolicy("Manage"));
        });
        using var sut = Client(app, "manager");

        var html = await sut.GetStringAsync("/ops/" + page + "?name=" + Uri.EscapeDataString(name));

        html.ShouldNotContain(name);
        html.ShouldNotContain("hidden-content");
        WebUtility.HtmlDecode(html).ShouldContain(name);
        html.ShouldContain("mode: \"light\"");
        html.ShouldContain("mode: \"dark\"");
        html.ShouldContain("monochrome");
        html.ShouldContain("var(--bs-secondary-color)");
        html.ShouldContain("table-responsive");
        html.ShouldContain("overflow-wrap: anywhere");
        html.ShouldContain("@media(max-width: 575px)");
        html.ShouldContain("aria-haspopup=\"dialog\"");
        html.ShouldContain("id=\"integration-details\" tabindex=\"-1\" aria-labelledby=");
        html.ShouldContain("aria-label=\"Close\"");
        html.ShouldContain("type=\"submit\"");
        html.ShouldContain("aria-live=\"polite\"");
        html.ShouldContain("aria-label=\"Refresh interval\"");
        if (page == "secrets")
        {
            html.ShouldContain("for=\"replacement\"");
            html.ShouldContain("autocomplete=\"new-password\"");
            html.ShouldNotContain("name=\"value\" value=");
        }
    }

    /// <summary>Checks that integration filters and refreshed column headings expose their explanations to keyboard users.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~RegistrationHelp</code></example>
    [Fact]
    public async Task RegistrationHelp_RendersOnFiltersAndRefreshedTables()
    {
        await using var app = await StartAsync(services =>
        {
            services.AddCertificates(c => c.Add("client", b => b.FromSecret("tls-key").OnDemand())).WithDashboard();
            services.AddAccessTokens(t => t.Add("ticket", b => b.Enabled(false))).WithDashboard();
            services.AddHttpClient("orders").Configure(c => c.WithBaseAddress("https://orders.invalid")).WithDashboard();
        });
        using var sut = Client(app, "manager");

        var certificates = await sut.GetStringAsync("/ops/integrations");
        var tokens = await sut.GetStringAsync("/ops/integrations/access-tokens/content");
        var clients = await sut.GetStringAsync("/ops/integrations/http-clients/content");
        var health = await sut.GetStringAsync("/ops/integrations/health/content");

        certificates.ShouldContain("aria-label=\"If certificate validation fails");
        tokens.ShouldContain("aria-label=\"The time shows when renewal can start.");
        clients.ShouldContain("aria-label=\"Retries count extra attempts.");
        health.ShouldContain("aria-label=\"Neutral means this registration");
    }

    /// <summary>Ensures charts are scoped to active diagnostics and retain the shared Plotly lifecycle.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Charts_AreScoped</code></example>
    [Fact]
    public async Task Charts_AreScopedToDiagnostics()
    {
        await using var app = await StartAsync(services => services.AddHttpClient("orders").WithDashboard());
        using var sut = Client(app);

        var page = await sut.GetStringAsync("/ops/integrations/diagnostics");

        page.ShouldContain("/ops/integrations/diagnostics/data");
        page.ShouldContain("bdk-dashboard-theme-changed");
        page.ShouldContain("plotly.react(");
        page.ShouldContain("Plotly?.purge(");
        page.ShouldContain("Last 15 minutes");
        (await sut.GetStringAsync("/ops/integrations/diagnostics/content")).ShouldNotContain("data-dashboard-plot");
        (await sut.GetStringAsync("/ops/integrations/health")).ShouldNotContain("/ops/integrations/diagnostics/data");
    }
}
