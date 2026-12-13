// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Metrics;

using System.Net;
using System.Net.Http.Json;
using BridgingIT.DevKit.Presentation;
using BridgingIT.DevKit.Presentation.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Verifies runtime controls across Metrics tabs and request-pipeline activation.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~DashboardMetricsControlTests</code></example>
public sealed class DashboardMetricsControlTests
{
    /// <summary>Configured catalog limits apply to initial selectors and subsequent catalog pages on every tab.</summary>
    /// <example><code>await tests.NodeSelectors_SmallConfiguredPage_RemainAvailableOnAllTabs();</code></example>
    [Fact]
    public async Task NodeSelectors_SmallConfiguredPage_RemainAvailableOnAllTabs()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddMetrics(o => o.Enabled().WithStorage(configure: storage => storage.NodePageSize(1)));
        builder.Services.AddDashboard(o => o.AllowAnonymous().WithGroupPath("/ops"));
        await using var app = builder.Build();
        var node = app.Services.GetRequiredService<INodeIdentityProvider>().GetCurrent();
        var provider = app.Services.GetRequiredService<IMetricsStorageProvider>();
        for (var index = 0; index < 2; index++)
        {
            var run = node with { RunId = Guid.NewGuid() };
            (await provider.OpenAsync(new(run.RunId, run, Guid.NewGuid()))).IsSuccess.ShouldBeTrue();
        }

        app.MapEndpoints();
        await app.StartAsync();
        using var sut = app.GetTestClient();

        var page = await sut.GetFromJsonAsync<MetricsRunPage>("/ops/metrics/runs?nodeId=" + node.NodeId);
        page.Runs.ShouldHaveSingleItem();
        page.HasMore.ShouldBeTrue();
        foreach (var suffix in new[] { "", "/dotnet", "/aspnet", "/routes" })
        {
            var html = await sut.GetStringAsync("/ops/metrics" + suffix);
            var moreRuns = System.Text.RegularExpressions.Regex.Match(html, "<button[^>]*id=\"metrics-more-runs\"[^>]*>").Value;
            moreRuns.ShouldNotBeEmpty();
            moreRuns.ShouldNotContain("disabled");
        }
    }

    /// <summary>The control action inherits dashboard authorization before accessing runtime state.</summary>
    /// <example><code>await tests.Control_UnauthenticatedUser_RequiresDashboardAuthorization();</code></example>
    [Fact]
    public async Task Control_UnauthenticatedUser_RequiresDashboardAuthorization()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, DashboardMetricClearTests.AnonymousHandler>("test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddMetrics(o => o.Enabled().WithBroadcastingControls());
        builder.Services.AddDashboard(options => options.WithGroupPath("/ops").Authorize());
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Requested-With", "fetch");

        var response = await client.PostAsync("/ops/metrics/control/collection/false", null);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        app.Services.GetRequiredService<IMetricsControl>().IsCollectionEnabled.ShouldBeTrue();
    }

    /// <summary>All views share custom-path tools and reflect both code and dashboard state changes.</summary>
    /// <example><code>await tests.Controls_AllTabsAndCode_UseSharedRuntimeState();</code></example>
    [Fact]
    public async Task Controls_AllTabsAndCode_UseSharedRuntimeState()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddMetrics(o => o.Enabled().WithBroadcastingControls());
        builder.Services.AddDashboard(o =>
        {
            o.AllowAnonymous().WithGroupPath("/ops");
            o.Build().EndpointPaths.Metrics = "/measurements";
        });
        await using var app = builder.Build();
        app.MapEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();
        foreach (var suffix in new[] { "", "/dotnet", "/aspnet", "/routes", "/database" })
        {
            var html = await client.GetStringAsync("/ops/measurements" + suffix);
            html.ShouldContain("data-control-url=\"/ops/measurements/control/collection\"");
            html.ShouldContain("data-control-url=\"/ops/measurements/control/storage\"");
            html.ShouldNotContain("Serving process");
            html.ShouldContain("data-storage-enabled=\"true\"");
            html.ShouldContain("data-collection-enabled=\"true\"");
            html.ShouldNotContain(">Collection paused");
            html.ShouldNotContain(">Storage paused");
        }

        var metrics = app.Services.GetRequiredService<IMetricsService>();
        client.DefaultRequestHeaders.Add("X-Requested-With", "fetch");
        (await client.PostAsync("/ops/measurements/control/collection/false", null)).EnsureSuccessStatusCode();
        await WaitUntilAsync(() => metrics.GetState().GlobalCollection is false);
        metrics.IsCollectionEnabled.ShouldBeFalse();
        metrics.IsStorageEnabled.ShouldBeTrue();
        metrics.Disable(MetricsActivity.Storage);
        var paused = await client.GetStringAsync("/ops/measurements");
        paused.ShouldContain("data-storage-enabled=\"false\"");
        paused.ShouldContain(">Collection paused</span>");
        paused.ShouldContain(">Storage paused locally</span>");
        (await client.PostAsync("/ops/measurements/clear", null)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        using (metrics.Suspend())
        {
            var enabled = await client.PostAsync("/ops/measurements/control/all/true", null);
            enabled.EnsureSuccessStatusCode();
            await WaitUntilAsync(() => metrics.GetState() is { GlobalCollection: true, GlobalStorage: true });
            var state = metrics.GetState();
            state.CollectionEnabled.ShouldBeFalse();
            state.StorageEnabled.ShouldBeFalse();
            state.CollectionSuspensions.ShouldBe(1);
        }

        await WaitUntilAsync(() => metrics.GetState().GlobalCollection is true);
        metrics.IsCollectionEnabled.ShouldBeTrue();
        metrics.IsStorageEnabled.ShouldBeFalse();
        metrics.Enable(MetricsActivity.Storage);
        metrics.IsStorageEnabled.ShouldBeTrue();
    }

    private static async Task WaitUntilAsync(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!ready()) await Task.Delay(20, timeout.Token);
    }

    /// <summary>Invalid action headers, origins, and selectors cannot change runtime flags.</summary>
    /// <example><code>await tests.Control_InvalidRequest_DoesNotMutateState(false, null, "collection/false", HttpStatusCode.Forbidden);</code></example>
    [Theory]
    [InlineData(false, null, "collection/false", HttpStatusCode.Forbidden)]
    [InlineData(true, "https://foreign.invalid", "collection/false", HttpStatusCode.Forbidden)]
    [InlineData(true, null, "unknown/false", HttpStatusCode.BadRequest)]
    [InlineData(true, null, "collection/invalid", HttpStatusCode.BadRequest)]
    public async Task Control_InvalidRequest_DoesNotMutateState(bool header, string origin, string action, HttpStatusCode expected)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddMetrics(o => o.Enabled().WithBroadcastingControls());
        builder.Services.AddDashboard(o => o.AllowAnonymous().WithGroupPath("/ops"));
        await using var app = builder.Build();
        app.MapEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();
        if (header) client.DefaultRequestHeaders.Add("X-Requested-With", "fetch");
        if (origin is not null) client.DefaultRequestHeaders.Add("Origin", origin);

        var response = await client.PostAsync("/ops/metrics/control/" + action, null);

        response.StatusCode.ShouldBe(expected);
        app.Services.GetRequiredService<IMetricsControl>().IsCollectionEnabled.ShouldBeTrue();
        app.Services.GetRequiredService<IMetricsControl>().IsStorageEnabled.ShouldBeTrue();
    }

    /// <summary>Middleware installed with initially disabled metrics starts recording after runtime enable.</summary>
    /// <example><code>await tests.UseRequestMetrics_InitiallyDisabled_ResumesWithoutRestart();</code></example>
    [Fact]
    public async Task UseRequestMetrics_InitiallyDisabled_ResumesWithoutRestart()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddMetrics(o => o.Enabled(false));
        await using var app = builder.Build();
        app.UseRequestMetrics();
        app.MapGet("/invoices", () => "ready");
        await app.StartAsync();
        using var client = app.GetTestClient();
        var tracker = app.Services.GetRequiredService<AspNetMetricsTracker>();
        var control = app.Services.GetRequiredService<IMetricsControl>();
        await client.GetAsync("/invoices");
        tracker.CreateSnapshot(DateTimeOffset.UtcNow).TotalRequests.ShouldBe(0);

        control.Enable(MetricsActivity.Collection);
        await client.GetAsync("/invoices");
        tracker.CreateSnapshot(DateTimeOffset.UtcNow).TotalRequests.ShouldBe(1);
        control.Disable(MetricsActivity.Collection);
        await client.GetAsync("/invoices");
        tracker.CreateSnapshot(DateTimeOffset.UtcNow).TotalRequests.ShouldBe(1);
    }
}
