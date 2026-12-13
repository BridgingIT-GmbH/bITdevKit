// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Metrics;

using System.Net;
using System.Text.RegularExpressions;
using BridgingIT.DevKit.Presentation;
using BridgingIT.DevKit.Presentation.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

/// <summary>Exercises the shared Metrics health indicator and the routed operational reports.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~MetricsHealthDashboardTests</code></example>
public sealed class MetricsHealthDashboardTests
{
    private const string Root = "/tenant/ops/observability";
    private const string Fragment = Root + "/current?view=health";
    private static readonly Guid Run = Guid.Parse("12002537-2302-4830-af71-40330fe6db7c");
    private static readonly string Query = "nodeId=worker_a&runId=" + Run.ToString("N");
    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 11, 12, 30, 0, TimeSpan.Zero));
    private readonly IMetricsHealthQueryService health = Substitute.For<IMetricsHealthQueryService>();

    /// <summary>A custom base carries selection, encoded owner labels and one report to the full page and partial.</summary>
    /// <example><code>await tests.Map_PinnedHealth_UsesSingleReportPerRequest();</code></example>
    [Fact]
    public async Task Map_PinnedHealth_UsesSingleReportPerRequest()
    {
        this.Return(this.Page(MetricsHealthState.Degraded));
        await using var app = await this.StartAsync();
        using var sut = app.GetTestClient();

        var page = await sut.GetStringAsync(Root + "/health?" + Query);
        var fragment = await sut.GetStringAsync(Fragment + "&" + Query);

        page.ShouldContain(Root + "/health?nodeId=worker_a&amp;runId=" + Run.ToString("N"));
        page.ShouldContain(Fragment + "&amp;nodeId=worker_a&amp;runId=" + Run.ToString("N"));
        page.ShouldContain("aria-current=\"page\"");
        page.ShouldContain("metrics-tools");
        page.ShouldContain(Root + "/control/collection");
        page.ShouldContain("aria-label=\"Health needs attention\"");
        fragment.ShouldNotContain("metrics-tools");
        foreach (var html in new[] { page, fragment })
        {
            html.ShouldContain("metrics-collection-heading");
            html.ShouldContain("metrics-storage-heading");
            html.ShouldContain("metrics-recording-heading");
            html.ShouldContain("data-attention=\"true\"");
            html.ShouldContain("data-preserve-key=\"nodeId=worker_a&amp;runId=");
            html.ShouldContain("worker_a / " + Run.ToString("N")[..8]);
            html.ShouldContain("Billing &amp; Orders");
            html.ShouldContain("Reported 2026-12-11 12:30:00 UTC");
            html.ShouldContain("2026-12-11 12:29:55");
            html.ShouldContain("1 MiB");
            html.ShouldContain("3 KiB");
            html.ShouldContain("definition conflict");
            html.ShouldNotContain("App Success");
            html.ShouldNotContain("leaseToken");
            html.ShouldNotContain("private connection");
        }

        await this.health.Received(2).ReadAsync(new("worker_a", Run), Arg.Any<CancellationToken>());
    }

    /// <summary>Unknown owners and an empty catalog preserve sections and a concise empty state.</summary>
    /// <example><code>await tests.Map_EmptyCatalog_LeavesAllSectionsUsable();</code></example>
    [Fact]
    public async Task Map_EmptyCatalog_LeavesAllSectionsUsable()
    {
        this.Return(new(1, [], true, false, null));
        await using var app = await this.StartAsync();
        using var sut = app.GetTestClient();

        var fragment = await sut.GetStringAsync(Fragment + "&" + Query);

        fragment.ShouldContain("No collectors reported");
        fragment.ShouldContain("No writer reports");
        fragment.ShouldContain("No recording activity");
        fragment.ShouldContain("data-attention=\"false\"");
        fragment.ShouldContain("data-collection-enabled=\"true\"");
    }

    /// <summary>The Metrics route group enforces the same access policy for both health responses.</summary>
    /// <example><code>await tests.Map_RestrictedDashboard_RequiresAuthentication();</code></example>
    [Fact]
    public async Task Map_RestrictedDashboard_RequiresAuthentication()
    {
        await using var app = await this.StartAsync(authorize: true);
        using var sut = app.GetTestClient();

        (await sut.GetAsync(Root + "/health")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await sut.GetAsync(Fragment)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        await this.health.DidNotReceive().ReadAsync(Arg.Any<MetricsViewSelection>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Each tab displays exactly one badge and accepts a recovered fragment without a second navigation.</summary>
    /// <example><code>await tests.Map_AllTabs_ShareOneCurrentIndicator();</code></example>
    [Fact]
    public async Task Map_AllTabs_ShareOneCurrentIndicator()
    {
        this.Return(this.Page(MetricsHealthState.Stale));
        await using var app = await this.StartAsync();
        using var sut = app.GetTestClient();

        foreach (var view in new[] { "", "/dotnet", "/aspnet", "/routes", "/database", "/health" })
        {
            var html = await sut.GetStringAsync(Root + view + "?" + Query);
            var indicator = Regex.Matches(html, "<span id=\"metrics-health-attention\"[^>]*>").Single();
            indicator.Value.ShouldNotContain("hidden");
            html.ShouldContain("data-attention=\"true\"");
        }

        this.Return(this.Page(MetricsHealthState.Healthy));
        var recovered = await sut.GetStringAsync(Fragment + "&" + Query);
        recovered.ShouldContain("data-attention=\"false\"");
        recovered.ShouldContain("definition conflict");
    }

    /// <summary>Intentional pauses, capabilities, warmup and historical incidents remain visible without an alert.</summary>
    /// <example><code>await tests.Map_NonCurrentFailures_DoNotAlert(MetricsHealthState.Stale, true);</code></example>
    [Theory]
    [InlineData(MetricsHealthState.WarmingUp, false)]
    [InlineData(MetricsHealthState.Unavailable, false)]
    [InlineData(MetricsHealthState.Paused, false)]
    [InlineData(MetricsHealthState.Stale, true)]
    public async Task Map_NonCurrentFailures_DoNotAlert(MetricsHealthState state, bool historical)
    {
        this.Return(this.Page(state, historical));
        await using var app = await this.StartAsync();
        using var sut = app.GetTestClient();

        var html = await sut.GetStringAsync(Root + "/health?" + Query);

        Regex.Matches(html, "<span id=\"metrics-health-attention\"[^>]*>").Single().Value.ShouldContain("hidden");
        html.ShouldContain("data-attention=\"false\"");
        if (historical) html.ShouldContain("historical");
    }

    /// <summary>Polling reads only the health view and cannot mutate recording activity or invoke ordinary queries.</summary>
    /// <example><code>await tests.Refresh_HealthOnly_LeavesActivityAndHistoryUntouched();</code></example>
    [Fact]
    public async Task Refresh_HealthOnly_LeavesActivityAndHistoryUntouched()
    {
        this.Return(this.Page(MetricsHealthState.Healthy));
        var storage = Substitute.For<IMetricsStorageQueryService>();
        await using var app = await this.StartAsync(storage: storage);
        using var sut = app.GetTestClient();
        var registry = app.Services.GetRequiredService<MetricsHealthRegistry>();
        var before = registry.Snapshot().Recordings;

        for (var i = 0; i < 100; i++)
        {
            var html = await sut.GetStringAsync(Fragment + "&" + Query);
            html.ShouldContain("metrics-recording-heading");
        }

        await this.health.Received(100).ReadAsync(new("worker_a", Run), Arg.Any<CancellationToken>());
        storage.ReceivedCalls().ShouldBeEmpty();
        registry.Snapshot().Recordings.ShouldBe(before);
    }

    private void Return(MetricsHealthView view) => this.health.ReadAsync(Arg.Any<MetricsViewSelection>(), Arg.Any<CancellationToken>())
        .Returns(Result<MetricsHealthView>.Success(view));

    private MetricsHealthView Page(MetricsHealthState state, bool historical = false)
    {
        var now = this.clock.GetUtcNow();
        var status = new MetricsStorageStatus("memory", "ready", 1, 2, 1_048_576, 3, now, null, 1, 1, 1, 1, 3072)
        {
            Health = MetricsHealthState.Healthy,
            OldestPendingAtUtc = now.AddSeconds(-1)
        };
        var group = new MetricsGroupHealth(new("system", "runtime"), "Billing & Orders", TimeSpan.FromSeconds(10),
            now.AddMinutes(-1), now, now.AddSeconds(-5), now.AddSeconds(10), state, state == MetricsHealthState.Degraded ? "timeout" : null);
        var recording = new MetricsRecordingHealth("messaging", now, 1, now.AddMinutes(-1), "definition-conflict", null);
        var report = new MetricsHealthReport("worker_a", Run, 1, null, 0, now, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(10), 2, true, true, 1, 1, [group], [recording], new(status, TimeSpan.FromSeconds(10)));
        return new(1, [new("worker_a", Run, null, null, 0, !historical, report)], true, false, null);
    }

    private async Task<WebApplication> StartAsync(bool authorize = false, IMetricsStorageQueryService storage = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(this.clock);
        builder.Services.AddSingleton(this.health);
        if (storage is not null) builder.Services.AddSingleton(storage);
        builder.Services.AddMetricsStorage();
        if (authorize)
        {
            builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, DashboardMetricClearTests.AnonymousHandler>("test", _ => { });
            builder.Services.AddAuthorization();
        }

        builder.Services.AddDashboard(options =>
        {
            options.WithGroupPath("/ops");
            if (authorize) options.Authorize();
            else options.AllowAnonymous();
            var paths = options.Build().EndpointPaths;
            paths.Metrics = "/observability";
            paths.MetricsContent = "/observability/current";
        });
        var app = builder.Build();
        app.UsePathBase("/tenant");
        app.UseRouting();
        if (authorize)
        {
            app.UseAuthentication();
            app.UseAuthorization();
        }

        app.MapEndpoints();
        await app.StartAsync();
        return app;
    }
}
