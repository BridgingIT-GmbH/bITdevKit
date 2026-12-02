namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Dashboard;

using BridgingIT.DevKit.Presentation;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

/// <summary>Verifies discovery of the host's HTTP probe links on the Health dashboard.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~DashboardHealthTests</code></example>
[UnitTest("Presentation")]
public class DashboardHealthTests
{
    /// <summary>Shows mapped probe URLs with the request path base and omits the links section without probes.</summary>
    /// <example><code>GET /monitor/ops/health</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HealthPage_ShowsMappedFixedProbePaths(bool mapProbes)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDashboard(options => options.AllowAnonymous().WithGroupPath("/ops"));
        builder.Services.AddHealthChecks().AddCheck("Self", () => HealthCheckResult.Healthy());
        await using var app = builder.Build();
        app.UsePathBase("/monitor");
        app.MapEndpoints();
        app.MapGet("/healthz", () => "Application status");
        if (mapProbes)
        {
            app.MapHealthChecks("/readyz");
            app.MapGroup("/probes").MapHealthChecks("/live");
            app.MapHealthChecks("/check/{name}");
            app.MapHealthChecks("/check/hidden").WithMetadata(new SuppressMatchingMetadata());
        }

        await app.StartAsync();
        using var sut = app.GetTestClient();
        var page = await sut.GetStringAsync("/monitor/ops/health");

        page.ShouldContain(">Self</h6>");
        page.ShouldNotContain("href=\"/monitor/healthz\"");
        if (mapProbes)
        {
            page.ShouldContain("aria-label=\"Health endpoints\"");
            page.ShouldContain("href=\"/monitor/readyz\"");
            page.ShouldContain("href=\"/monitor/probes/live\"");
            page.ShouldNotContain("href=\"/monitor/check/");
            (await sut.GetStringAsync("/monitor/readyz")).ShouldBe("Healthy");
        }
        else
        {
            page.ShouldNotContain("aria-label=\"Health endpoints\"");
        }
    }
}
