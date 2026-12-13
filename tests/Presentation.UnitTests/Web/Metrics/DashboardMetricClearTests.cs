// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Metrics;

using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using BridgingIT.DevKit.Presentation;
using BridgingIT.DevKit.Presentation.Web;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

/// <summary>Verifies Metrics clear actions honor access, origin, custom paths, and reset all local dashboard stores.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~DashboardMetricClearTests</code></example>
public class DashboardMetricClearTests
{
    /// <summary>A same-origin clear resets retained values and charts and existing instruments keep recording.</summary>
    /// <example><code>await client.PostAsync("/ops/measurements/clear", null);</code></example>
    [Fact]
    public async Task Clear_CustomPaths_ResetsMetricsAndAllowsNewMeasurements()
    {
        var clock = new FakeTimeProvider();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        MetricsServiceCollectionExtensions.AddMetrics(builder.Services);
        builder.Services.AddSingleton(provider => new DashboardSystemHistory(
            provider.GetService<IDotNetMetricsSnapshotService>(), provider.GetService<IAspNetMetricsSnapshotService>(), clock));
        builder.Services.AddDashboard(options =>
        {
            options.AllowAnonymous().WithGroupPath("/ops");
            options.Build().EndpointPaths.Metrics = "/measurements";
        });
        await using var app = builder.Build();
        app.MapEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();
        var metrics = app.Services.GetRequiredService<IMetricsService>();
        var snapshots = app.Services.GetRequiredService<IMetricsSnapshotService>();
        var requests = app.Services.GetRequiredService<AspNetMetricsTracker>();
        var history = app.Services.GetRequiredService<DashboardSystemHistory>();
        var name = "bdk_blobstorage_clear_" + Guid.NewGuid().ToString("N");
        metrics.AddCounter(name, 10);
        var receipt = requests.BeginRequest();
        requests.CompleteRequest("GET", "/orders", 200, 15, DateTimeOffset.UtcNow, receipt);
        clock.Advance(TimeSpan.FromSeconds(1));
        var html = await client.GetStringAsync("/ops/measurements");
        html.ShouldContain("data-clear-url=\"/ops/measurements/clear\"");
        JsonSerializer.SerializeToElement(history.Snapshot()).GetProperty("samples").GetArrayLength().ShouldBeGreaterThan(0);

        client.DefaultRequestHeaders.Add("X-Requested-With", "fetch");
        var response = await client.PostAsync("/ops/measurements/clear", null);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        snapshots.GetSnapshot().AvailableMetrics.ShouldNotContain(metric => metric.Name == name);
        requests.CreateSnapshot(DateTimeOffset.UtcNow.AddMinutes(-1)).TotalRequests.ShouldBe(0);
        requests.CreateRouteSnapshot(DateTimeOffset.UtcNow.AddMinutes(-1)).Routes.ShouldBeEmpty();
        JsonSerializer.SerializeToElement(history.Snapshot()).GetProperty("samples").GetArrayLength().ShouldBe(0);
        metrics.AddCounter(name, 2);
        snapshots.GetSnapshot().Features["blobstorage"].Counters[name].ShouldBe(2);
        clock.Advance(TimeSpan.FromSeconds(1));
        JsonSerializer.SerializeToElement(history.Snapshot()).GetProperty("samples").GetArrayLength().ShouldBe(1);
    }

    /// <summary>Missing action headers and foreign origins cannot clear metric data.</summary>
    /// <example><code>await client.PostAsync("/ops/metrics/clear", null);</code></example>
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "https://foreign.invalid")]
    public async Task Clear_InvalidOriginOrHeader_RejectsWithoutMutation(bool fetchHeader, string origin)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        MetricsServiceCollectionExtensions.AddMetrics(builder.Services);
        builder.Services.AddDashboard(options => options.AllowAnonymous().WithGroupPath("/ops"));
        await using var app = builder.Build();
        app.MapEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();
        var metrics = app.Services.GetRequiredService<IMetricsService>();
        var snapshots = app.Services.GetRequiredService<IMetricsSnapshotService>();
        var name = "bdk_blobstorage_protected_" + Guid.NewGuid().ToString("N");
        metrics.AddCounter(name, 7);
        snapshots.GetSnapshot().Features["blobstorage"].Counters[name].ShouldBe(7);
        if (fetchHeader) client.DefaultRequestHeaders.Add("X-Requested-With", "fetch");
        if (origin is not null) client.DefaultRequestHeaders.Add("Origin", origin);

        var response = await client.PostAsync("/ops/metrics/clear", null);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        snapshots.GetSnapshot().Features["blobstorage"].Counters[name].ShouldBe(7);
    }

    /// <summary>The clear route inherits dashboard authentication requirements.</summary>
    /// <example><code>await client.PostAsync("/ops/metrics/clear", null);</code></example>
    [Fact]
    public async Task Clear_UnauthenticatedUser_RequiresDashboardAuthorization()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, AnonymousHandler>("test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddDashboard(options => options.WithGroupPath("/ops").Authorize());
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Requested-With", "fetch");

        var response = await client.PostAsync("/ops/metrics/clear", null);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    /// <summary>Unsupported custom sources are reported before any other source is cleared.</summary>
    /// <example><code>services.AddSingleton&lt;IMetricsSnapshotService&gt;(customSnapshots);</code></example>
    [Fact]
    public async Task Clear_UnsupportedCustomSource_DoesNotPartiallyResetMetrics()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(Substitute.For<IMetricsSnapshotService>());
        MetricsServiceCollectionExtensions.AddMetrics(builder.Services);
        builder.Services.AddDashboard(options => options.AllowAnonymous().WithGroupPath("/ops"));
        await using var app = builder.Build();
        app.MapEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Requested-With", "fetch");
        var requests = app.Services.GetRequiredService<AspNetMetricsTracker>();
        var receipt = requests.BeginRequest();
        requests.CompleteRequest("GET", "/orders", 200, 10, DateTimeOffset.UtcNow, receipt);

        var response = await client.PostAsync("/ops/metrics/clear", null);

        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        requests.CreateSnapshot(DateTimeOffset.UtcNow.AddMinutes(-1)).TotalRequests.ShouldBe(1);
    }

    /// <summary>Supplies an unauthenticated principal for dashboard authorization tests.</summary>
    /// <example><code>services.AddAuthentication("test").AddScheme&lt;AuthenticationSchemeOptions, AnonymousHandler&gt;("test", _ => { });</code></example>
    public sealed class AnonymousHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        /// <inheritdoc />
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.NoResult());
    }
}
