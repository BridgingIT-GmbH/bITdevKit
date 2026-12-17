// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Dashboard;

using System.Xml.Linq;
using BridgingIT.DevKit.Application.Auditing;
using BridgingIT.DevKit.Presentation.Web;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Verifies feature selection, resource packaging, and decorative SVG markup.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~DashboardFeatureIconTests</code></example>
[UnitTest("Presentation")]
public sealed class DashboardFeatureIconTests
{
    /// <summary>Checks that each built-in page resolves its own embedded feature asset.</summary>
    /// <example><code>GetSvg_KnownPage_ReturnsDecorativeFeatureIcon("jobs", "jobs");</code></example>
    [Theory]
    [InlineData("dashboard.overview", "dashboard")]
    [InlineData("dashboard.system", "system")]
    [InlineData("modules", "modules")]
    [InlineData("metrics", "metrics")]
    [InlineData("profiling", "profiling")]
    [InlineData("profiling.operations", "profiling-operations")]
    [InlineData("profiling.requests", "profiling-requests")]
    [InlineData("health", "health")]
    [InlineData("integrations", "integrations")]
    [InlineData("secrets", "secrets")]
    [InlineData("identity", "identity")]
    [InlineData("logging.logs", "log-entries")]
    [InlineData("logging.errors", "errors")]
    [InlineData("logging.stream", "streams")]
    [InlineData("console", "console-commands")]
    [InlineData("mcp", "mcp")]
    [InlineData("broadcasting", "broadcasting")]
    [InlineData("jobs", "jobs")]
    [InlineData("orchestrations", "orchestrations")]
    [InlineData("messaging", "messaging")]
    [InlineData("queueing", "queueing")]
    [InlineData("application.caching", "application-caching")]
    [InlineData("storage.files", "storage-files")]
    [InlineData("storage.documents", "storage-documents")]
    [InlineData("storage.blobs", "storage-blobs")]
    [InlineData("storage.permalinks", "storage-permalinks")]
    [InlineData("change-history", "change-history")]
    [InlineData("auditing", "auditing")]
    [InlineData("entities", "entities")]
    public void GetSvg_KnownPage_ReturnsDecorativeFeatureIcon(string key, string featureId)
    {
        // Act
        var markup = DashboardFeatureIcons.GetSvg(key);

        // Assert
        markup.ShouldNotBeNull();
        var svg = XElement.Parse(markup.Value);
        svg.Attribute("data-dashboard-icon")?.Value.ShouldBe(featureId);
        svg.Attribute("viewBox")?.Value.ShouldBe("0 0 32 32");
        svg.Attribute("aria-hidden")?.Value.ShouldBe("true");
        svg.Attribute("focusable")?.Value.ShouldBe("false");
        svg.Attribute("aria-labelledby").ShouldBeNull();
        svg.Elements(svg.Name.Namespace + "title").ShouldBeEmpty();
    }

    /// <summary>Uses the canonical Auditing icon for both dashboard entry points.</summary>
    /// <example><code>await suite.Overview_Auditing_RendersCanonicalSidebarAndCardIcons();</code></example>
    [Fact]
    public async Task Overview_Auditing_RendersCanonicalSidebarAndCardIcons()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuditing();
        builder.Services.AddDashboard(options => options.AllowAnonymous().WithGroupPath("/ops"));
        await using var app = builder.Build();
        app.MapEndpoints();
        await app.StartAsync();

        var html = await app.GetTestClient().GetStringAsync("/ops");

        System.Text.RegularExpressions.Regex.Matches(html, "data-dashboard-icon=\"auditing\"").Count.ShouldBe(2);
        html.ShouldContain("data-dashboard-feature=\"auditing\"");
    }

    /// <summary>Checks both sidebar icons and the single shared Integrations card.</summary>
    /// <example><code>await suite.Overview_IntegrationsAndSecrets_RendersBothNavigationIconsAndOneIntegrationCard();</code></example>
    [Fact]
    public async Task Overview_IntegrationsAndSecrets_RendersBothNavigationIconsAndOneIntegrationCard()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddHttpClient("shipping").WithDashboard();
        builder.Services.AddSecrets(s => s.WithInMemory().WithDashboard());
        builder.Services.AddDashboard(options => options.AllowAnonymous().WithGroupPath("/ops"));
        await using var sut = builder.Build();
        sut.MapEndpoints();
        await sut.StartAsync();

        // Act
        var html = await sut.GetTestClient().GetStringAsync("/ops");

        // Assert
        System.Text.RegularExpressions.Regex.Matches(html, "data-dashboard-icon=\"integrations\"").Count.ShouldBe(2);
        System.Text.RegularExpressions.Regex.Matches(html, "data-dashboard-icon=\"secrets\"").Count.ShouldBe(1);
        html.ShouldContain("data-dashboard-feature=\"integrations\"");
    }

    /// <summary>Leaves custom and legacy items on their configured Bootstrap icon.</summary>
    /// <example><code>GetSvg_CustomOrLegacyPage_ReturnsNull("weatherfiesta.cities");</code></example>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("weatherfiesta.cities")]
    public void GetSvg_CustomOrLegacyPage_ReturnsNull(string key)
    {
        // Act
        var markup = DashboardFeatureIcons.GetSvg(key);

        // Assert
        markup.ShouldBeNull();
    }
}