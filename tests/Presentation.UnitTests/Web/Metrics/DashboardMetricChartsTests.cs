// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Metrics;

using System.Net.Http.Json;
using System.Text.Json;
using BridgingIT.DevKit.Presentation;
using BridgingIT.DevKit.Presentation.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Verifies runtime and HTTP charts use background history and configured dashboard paths.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~DashboardMetricChartsTests</code></example>
public class DashboardMetricChartsTests
{
    /// <summary>Charts stay outside refreshed metric tables and read the selected background history source.</summary>
    /// <example><code>await suite.Pages_RuntimeAndHttpViews_UseBackgroundHistory("dotnet", "CPU usage", "Memory");</code></example>
    [Theory]
    [InlineData("dotnet", "CPU usage", "Memory")]
    [InlineData("aspnet", "Request rate", "Request latency")]
    public async Task Pages_RuntimeAndHttpViews_UseBackgroundHistory(string view, string firstTitle, string secondTitle)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        MetricsServiceCollectionExtensions.AddMetrics(builder.Services);
        builder.Services.AddDashboard(options =>
        {
            options.AllowAnonymous().WithGroupPath("/ops");
            var paths = options.Build().EndpointPaths;
            paths.Metrics = "/observability";
            paths.MetricsContent = "/observability/current";
            paths.SystemDiagnosticsData = "/runtime/samples";
        });
        await using var app = builder.Build();
        app.MapEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();

        await Task.Delay(1100);
        var coordinator = app.Services.GetRequiredService<MetricsStorageCoordinator>(); await coordinator.CaptureAsync(); await coordinator.FlushAsync();
        app.Services.GetRequiredService<IMetricsStorageQueryService>().Invalidate();
        var html = await client.GetStringAsync("/ops/observability/" + view);
        html.ShouldContain(firstTitle);
        html.ShouldContain(secondTitle);
        html.ShouldContain($"aria-label=\"Expand {firstTitle} chart\"");
        html.ShouldContain($"aria-label=\"Expand {secondTitle} chart\"");
        html.ShouldContain("data-dashboard-help");
        html.ShouldContain("id=\"incident-range\"");
        html.ShouldNotContain("Investigate</button>");
        html.ShouldNotContain("installIncidentActions");
        html.ShouldContain("id=\"metrics-metric-chart-0\"");
        html.ShouldContain("id=\"metrics-metric-chart-1\"");
        html.ShouldContain("id=\"metrics-node\"");
        html.ShouldNotContain("id=\"diagnostics-node\"");
        html.IndexOf("data-workload-charts", StringComparison.Ordinal)
            .ShouldBeLessThan(html.IndexOf("id=\"dashboard-metrics-content\"", StringComparison.Ordinal));
        html.ShouldContain("data-url=\"/ops/observability/history?view=" + view + "&amp;nodeId=");
        html.ShouldContain("/ops/observability/current?view=" + view);
        var fragment = await client.GetStringAsync("/ops/observability/current?view=" + view);
        fragment.ShouldContain("id=\"metrics-" + view + "\"");
        fragment.ShouldNotContain("data-workload-charts");

        var snapshot = await client.GetFromJsonAsync<JsonElement>("/ops/observability/history?view=" + view);
        snapshot.GetProperty("enabled").GetBoolean().ShouldBeTrue();
        snapshot.GetProperty("bucketSeconds").GetInt32().ShouldBe(1);
        snapshot.GetProperty("samples").ValueKind.ShouldBe(JsonValueKind.Array);
        var local = app.Services.GetRequiredService<INodeIdentityProvider>().GetCurrent();
        snapshot.GetProperty("ownerSeries")[0].GetProperty("nodeId").GetString().ShouldBe(local.NodeId);
        var at = snapshot.GetProperty("ownerSeries")[0].GetProperty("samples")[0].GetProperty("at").GetDateTimeOffset();
        var query = $"/ops/observability/history?view={view}&nodeId={local.NodeId}&runId={local.RunId:N}" +
            $"&fromUtc={at.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffZ}&toUtc={at.UtcDateTime.AddMilliseconds(1):yyyy-MM-ddTHH:mm:ss.fffZ}";
        var incident = await client.GetFromJsonAsync<JsonElement>(query);
        var coverage = incident.GetProperty("coverage");
        coverage.GetProperty("fromUtc").GetDateTimeOffset().ShouldBe(at);
        coverage.GetProperty("toUtc").GetDateTimeOffset().ShouldBe(at.AddMilliseconds(1));
        var owner = incident.GetProperty("ownerSeries").EnumerateArray().Single();
        owner.GetProperty("nodeId").GetString().ShouldBe(local.NodeId);
        var fields = owner.GetProperty("fields").EnumerateObject().ToList();
        fields.ShouldNotBeEmpty();
        fields.ShouldAllBe(field => field.Value.GetArrayLength() == 1 && field.Value[0][0].GetInt64() == at.ToUnixTimeMilliseconds());
    }

    /// <summary>Routes and refreshed rows link directly to the selected requests without a chart menu.</summary>
    /// <example><code>await suite.Routes_FixedInterval_RendersRequestLinks();</code></example>
    [Fact]
    public async Task Routes_FixedInterval_RendersRequestLinks()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        MetricsServiceCollectionExtensions.AddMetrics(builder.Services);
        builder.Services.AddProfiling(o => o.Enabled());
        builder.Services.AddDashboard(options => options.AllowAnonymous().WithGroupPath("/ops"));
        await using var app = builder.Build();
        app.UseRouting();
        app.UseRequestMetrics();
        app.MapGet("/orders/{id:int}", (int id) => id);
        app.MapEndpoints();
        await app.StartAsync();
        using var sut = app.GetTestClient();
        await sut.GetStringAsync("/orders/42");
        var coordinator = app.Services.GetRequiredService<MetricsStorageCoordinator>();
        await coordinator.CaptureAsync();
        await coordinator.FlushAsync();
        app.Services.GetRequiredService<IMetricsStorageQueryService>().Invalidate();
        var local = app.Services.GetRequiredService<INodeIdentityProvider>().GetCurrent();
        const string Range = "fromUtc=2026-12-10T09:30:45.123Z&toUtc=2026-12-10T09:35:45.123Z";
        var selection = $"nodeId={local.NodeId}&runId={local.RunId:N}";

        foreach (var path in new[] { "routes?", "content?view=routes&" })
        {
            var html = await sut.GetStringAsync($"/ops/metrics/{path}{Range}&{selection}");
            var link = System.Net.WebUtility.HtmlDecode(html).Split("href=\"")
                .Select(part => part.Split('"')[0]).Single(part => part.StartsWith("/ops/profiling/requests?", StringComparison.Ordinal));
            var parameters = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(sut.BaseAddress, link).Query);
            parameters["origin"].ToString().ShouldBe("routes");
            parameters["nodeId"].ToString().ShouldBe(local.NodeId);
            parameters["runId"].ToString().ShouldBe(local.RunId.ToString("N"));
            parameters["fromUtc"].ToString().ShouldBe("2026-12-10T09:30:45.123Z");
            parameters["toUtc"].ToString().ShouldBe("2026-12-10T09:35:45.123Z");
            parameters["method"].ToString().ShouldBe("GET");
            parameters["route"].ToString().ShouldBe("/orders/{id:int}");
        }
    }

    /// <summary>Diagnostics offer distinct retained nodes and preserve selections beyond the first catalog page.</summary>
    /// <example><code>await suite.Diagnostics_NodeSelection_UsesRetainedCatalog();</code></example>
    [Fact]
    public async Task Diagnostics_NodeSelection_UsesRetainedCatalog()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddMetrics(o => o.Enabled().WithStorage(configure: storage => storage.NodePageSize(2)));
        builder.Services.AddDashboard(options =>
        {
            options.AllowAnonymous().WithGroupPath("/ops");
            options.Build().EndpointPaths.Metrics = "/observability";
        });
        await using var app = builder.Build();
        var node = app.Services.GetRequiredService<INodeIdentityProvider>().GetCurrent();
        var provider = app.Services.GetRequiredService<IMetricsStorageProvider>();
        for (var index = 0; index < 3; index++)
        {
            var run = node with { NodeId = "retained_worker", RunId = Guid.NewGuid() };
            (await provider.OpenAsync(new(run.RunId, run, Guid.NewGuid()))).IsSuccess.ShouldBeTrue();
        }

        app.MapEndpoints();
        await app.StartAsync();
        using var sut = app.GetTestClient();

        var html = await sut.GetStringAsync("/ops/system/diagnostics?nodeId=older_worker");
        html.ShouldContain("id=\"diagnostics-node\"");
        html.ShouldContain($"<option value=\"{node.NodeId}\"");
        html.Split("<option value=\"retained_worker\"").Length.ShouldBe(2);
        html.ShouldContain("<option value=\"older_worker\" selected");
        html.ShouldContain("data-url=\"/ops/system/diagnostics/data?nodeId=older_worker\"");
        html.ShouldContain("data-more-chart-nodes=\"/ops/observability/runs\"");
        var all = await sut.GetStringAsync("/ops/system/diagnostics?allNodes=true");
        all.ShouldContain("<option value=\"\" selected");
        all.ShouldContain("data-url=\"/ops/system/diagnostics/data?allNodes=true\"");
    }

    /// <summary>Each runtime plot has a separate expand action, including before the first sample arrives.</summary>
    /// <example><code>await suite.Profiling_Runtime_OffersOneActionPerChart();</code></example>
    [Fact]
    public async Task Profiling_Runtime_OffersOneActionPerChart()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddProfiling(options => options.Enabled()).WithRuntimeProfiling();
        builder.Services.AddDashboard(options => options.AllowAnonymous().WithGroupPath("/ops"));
        await using var app = builder.Build();
        app.MapEndpoints();
        await app.StartAsync();
        using var sut = app.GetTestClient();

        var html = await sut.GetStringAsync("/ops/profiling/runtime");

        html.ShouldContain("data-dashboard-chart-expand=\"Memory History\"");
        html.ShouldContain("data-dashboard-chart-expand=\"GC Pressure History\"");
        html.ShouldNotContain("profiling-chart-focus-modal");
        html.ShouldNotContain("displayModeBar: true");
    }

    /// <summary>App and route tables retain their existing refresh flow without chart instances.</summary>
    /// <example><code>await suite.Pages_OtherViews_DoNotRenderHistoryCharts("routes");</code></example>
    [Theory]
    [InlineData("app")]
    [InlineData("routes")]
    public async Task Pages_OtherViews_DoNotRenderHistoryCharts(string view)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDashboard(options => options.AllowAnonymous().WithGroupPath("/ops"));
        await using var app = builder.Build();
        app.MapEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();

        var html = await client.GetStringAsync("/ops/metrics" + (view == "app" ? "" : "/" + view));

        html.ShouldNotContain("data-workload-charts");
        html.ShouldContain("id=\"dashboard-metrics-content\"");
    }

    /// <summary>Unavailable sources return an explicit state instead of fabricated measurements.</summary>
    /// <example><code>await suite.History_MissingSources_StayUnavailable("dotnet");</code></example>
    [Theory]
    [InlineData("dotnet")]
    [InlineData("aspnet")]
    public async Task History_MissingSources_StayUnavailable(string view)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDashboard(options => options.AllowAnonymous().WithGroupPath("/ops"));
        await using var app = builder.Build();
        app.MapEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();

        var snapshot = await client.GetFromJsonAsync<JsonElement>("/ops/system/diagnostics/data?view=" + view);

        snapshot.GetProperty("enabled").GetBoolean().ShouldBeFalse();
        snapshot.GetProperty("observed").GetBoolean().ShouldBeFalse();
        snapshot.GetProperty("sourceStatus").GetString().ShouldContain("unavailable");
        foreach (var sample in snapshot.GetProperty("samples").EnumerateArray())
        {
            sample.GetProperty("values").EnumerateObject().ShouldAllBe(value => value.Value.ValueKind == JsonValueKind.Null);
        }
    }
}
