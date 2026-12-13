namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Dashboard;

using System.Net.Http.Json;
using System.Text.Json;
using BridgingIT.DevKit.Presentation;
using BridgingIT.DevKit.Presentation.Web;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

/// <summary>Verifies background runtime and request sampling, retention, and dashboard routes.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~DashboardSystemHistoryTests</code></example>
public class DashboardSystemHistoryTests
{
    /// <summary>Both dashboard registration paths attach the same health registry to the existing one-second timer.</summary>
    /// <example><code>tests.Capture_DashboardOrMetricsRegistration_UsesOneTimer(true);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Capture_DashboardOrMetricsRegistration_UsesOneTimer(bool dashboardFirst)
    {
        var clock = new Clock();
        var runtime = Substitute.For<IDotNetMetricsSnapshotService>();
        var requests = Substitute.For<IAspNetMetricsSnapshotService>();
        runtime.GetSnapshot().Returns(new DotNetMetricsSnapshotModel());
        requests.GetSnapshot().Returns(new AspNetMetricsSnapshotModel());
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(runtime);
        services.AddSingleton(requests);
        if (dashboardFirst) services.AddDashboard(o => o.AllowAnonymous());
        services.AddMetrics(o => o.Enabled());
        using var provider = services.BuildServiceProvider();
        var health = provider.GetRequiredService<MetricsHealthRegistry>();
        var sut = provider.GetRequiredService<DashboardSystemHistory>();
        MetricsGroupHealth Group(string name) => health.Snapshot().Groups.Single(item => item.Key == new MetricsGroupKey("system", name));
        Group("runtime").State.ShouldBe(MetricsHealthState.Healthy);
        Group("http").State.ShouldBe(MetricsHealthState.WarmingUp);
        Group("http").LastSuccessAtUtc.ShouldBeNull();
        var first = clock.GetUtcNow();

        runtime.GetSnapshot().Returns(_ => throw new InvalidOperationException("private details"));
        clock.Advance(TimeSpan.FromSeconds(1));
        for (var index = 0; index < 100; index++) _ = sut.Snapshot();

        clock.TimerCount.ShouldBe(1);
        runtime.Received(2).GetSnapshot();
        requests.Received(2).GetSnapshot();
        Group("runtime").State.ShouldBe(MetricsHealthState.Degraded);
        Group("runtime").Reason.ShouldBe("read-failed");
        Group("runtime").LastSuccessAtUtc.ShouldBe(first);
        Group("http").State.ShouldBe(MetricsHealthState.Healthy);
        Group("http").LastSuccessAtUtc.ShouldBe(clock.GetUtcNow());
        Last(sut).GetProperty("completed").GetDouble().ShouldBe(0);
        Last(sut).GetProperty("latency").ValueKind.ShouldBe(JsonValueKind.Null);

        var control = provider.GetRequiredService<IMetricsControl>();
        control.Disable(MetricsActivity.Collection);
        clock.Advance(TimeSpan.FromMinutes(1));
        requests.Received(2).GetSnapshot();
        control.Enable(MetricsActivity.Collection);
        clock.Advance(TimeSpan.FromSeconds(1));
        Group("http").State.ShouldBe(MetricsHealthState.WarmingUp);
        Group("http").LastSuccessAtUtc.ShouldBe(first.AddSeconds(1));
        Last(sut).GetProperty("completed").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    /// <summary>A missing source is a capability gap, leaving the other source independently measurable.</summary>
    /// <example><code>tests.Capture_MissingSource_IsUnavailable(true);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Capture_MissingSource_IsUnavailable(bool runtimeOnly)
    {
        var clock = new Clock();
        var runtime = Substitute.For<IDotNetMetricsSnapshotService>();
        var requests = Substitute.For<IAspNetMetricsSnapshotService>();
        runtime.GetSnapshot().Returns(new DotNetMetricsSnapshotModel());
        requests.GetSnapshot().Returns(new AspNetMetricsSnapshotModel());
        var health = new MetricsHealthRegistry(new MetricsControl(new(), new(), clock), new(), new(), clock);
        using var sut = new DashboardSystemHistory(runtimeOnly ? runtime : null, runtimeOnly ? null : requests, clock, health: health);

        clock.Advance(TimeSpan.FromSeconds(1));

        var groups = health.Snapshot().Groups;
        groups.Single(item => item.Key.Group == (runtimeOnly ? "runtime" : "http")).State.ShouldBe(MetricsHealthState.Healthy);
        var missing = groups.Single(item => item.Key.Group == (runtimeOnly ? "http" : "runtime"));
        missing.State.ShouldBe(MetricsHealthState.Unavailable);
        missing.LastAttemptAtUtc.ShouldBeNull();
        clock.TimerCount.ShouldBe(1);
    }

    /// <summary>Clearing history resets smoothing and interval baselines while preserving background collection.</summary>
    /// <example><code>history.Clear();</code></example>
    [Fact]
    public void Clear_ExistingHistory_StartsNewSamplesWithoutOldRateOrCpuBaselines()
    {
        var clock = new Clock();
        var runtime = Substitute.For<IDotNetMetricsSnapshotService>();
        runtime.GetSnapshot().Returns(new DotNetMetricsSnapshotModel { CpuUsagePercent = 80 });
        var requests = Substitute.For<IAspNetMetricsSnapshotService>();
        var http = new AspNetMetricsSnapshotModel { TotalRequests = 100, Status2xx = 100, TotalLatencyMs = 1000 };
        requests.GetSnapshot().Returns(_ => http);
        using var sut = new DashboardSystemHistory(runtime, requests, clock);
        clock.Advance(TimeSpan.FromSeconds(2));

        sut.Clear();

        Json(sut).GetProperty("samples").GetArrayLength().ShouldBe(0);
        Json(sut).GetProperty("observed").GetBoolean().ShouldBeFalse();
        runtime.GetSnapshot().Returns(new DotNetMetricsSnapshotModel { CpuUsagePercent = 20 });
        http = new();
        clock.Advance(TimeSpan.FromSeconds(1));
        Last(sut).GetProperty("cpuMean").GetDouble().ShouldBe(20);
        Last(sut).GetProperty("completed").ValueKind.ShouldBe(JsonValueKind.Null);
        http = new() { TotalRequests = 2, Status2xx = 2, TotalLatencyMs = 10 };
        clock.Advance(TimeSpan.FromSeconds(1));
        Last(sut).GetProperty("completed").GetDouble().ShouldBe(2);
        Last(sut).GetProperty("latency").GetDouble().ShouldBe(5);
        Json(sut).GetProperty("samples").GetArrayLength().ShouldBe(2);
    }

    /// <summary>A selected view reports only the availability of its own metric source.</summary>
    /// <example><code>var snapshot = history.Snapshot("dotnet");</code></example>
    [Theory]
    [InlineData("dotnet", "aspnet", "HTTP metrics unavailable")]
    [InlineData("aspnet", "dotnet", "Runtime metrics unavailable")]
    public void Snapshot_SelectedView_IgnoresUnrelatedUnavailableSources(string availableView, string unavailableView, string message)
    {
        var clock = new Clock();
        var runtime = Substitute.For<IDotNetMetricsSnapshotService>();
        runtime.GetSnapshot().Returns(new DotNetMetricsSnapshotModel { CpuUsagePercent = 20 });
        var requests = Substitute.For<IAspNetMetricsSnapshotService>();
        requests.GetSnapshot().Returns(new AspNetMetricsSnapshotModel());
        using var sut = new DashboardSystemHistory(
            availableView == "dotnet" ? runtime : null,
            availableView == "aspnet" ? requests : null, clock);

        var available = Json(sut, availableView);
        available.GetProperty("enabled").GetBoolean().ShouldBeTrue();
        available.GetProperty("observed").GetBoolean().ShouldBeTrue();
        available.GetProperty("sourceStatus").ValueKind.ShouldBe(JsonValueKind.Null);

        var unavailable = Json(sut, unavailableView);
        unavailable.GetProperty("enabled").GetBoolean().ShouldBeFalse();
        unavailable.GetProperty("observed").GetBoolean().ShouldBeFalse();
        unavailable.GetProperty("sourceStatus").GetString().ShouldBe(message);
        Json(sut, availableView).GetRawText().ShouldBe(available.GetRawText());
    }

    [Fact]
    public void Snapshot_ActualIntervals_UseCompletedRequestsAndPreserveIdleLatencyGaps()
    {
        var clock = new Clock();
        var runtime = Substitute.For<IDotNetMetricsSnapshotService>();
        runtime.GetSnapshot().Returns(new DotNetMetricsSnapshotModel { CpuUsagePercent = 20, WorkingSetMb = 100, PrivateMemoryMb = 80, ManagedMemoryMb = 40, HeapSizeMb = 30 });
        var requests = Substitute.For<IAspNetMetricsSnapshotService>();
        var http = new AspNetMetricsSnapshotModel();
        requests.GetSnapshot().Returns(_ => http);
        using var sut = new DashboardSystemHistory(runtime, requests, clock);
        Last(sut).GetProperty("latency").ValueKind.ShouldBe(JsonValueKind.Null);
        Last(sut).GetProperty("started").ValueKind.ShouldBe(JsonValueKind.Null);

        http = new() { TotalRequests = 6, Status2xx = 3, Status5xx = 1, FailedRequests = 1, TotalLatencyMs = 100 };
        clock.Advance(TimeSpan.FromSeconds(2));

        var values = Last(sut);
        values.GetProperty("started").GetDouble().ShouldBe(3);
        values.GetProperty("completed").GetDouble().ShouldBe(2);
        values.GetProperty("failed").GetDouble().ShouldBe(0.5);
        values.GetProperty("latency").GetDouble().ShouldBe(25);
        values.GetProperty("lifetimeLatency").GetDouble().ShouldBe(25);
        values.GetProperty("heap").GetDouble().ShouldBe(30);
        var snapshot = Json(sut).GetRawText();
        Json(sut).GetRawText().ShouldBe(snapshot);
        clock.Advance(TimeSpan.FromSeconds(1));
        Last(sut).GetProperty("completed").GetDouble().ShouldBe(0);
        Last(sut).GetProperty("latency").ValueKind.ShouldBe(JsonValueKind.Null);
        runtime.GetSnapshot().Returns(new DotNetMetricsSnapshotModel { CpuUsagePercent = 40 });
        clock.Advance(TimeSpan.FromSeconds(1));
        Last(sut).GetProperty("cpuMean").GetDouble().ShouldBe(25);
    }

    [Fact]
    public void Snapshot_SourceRecoveryAndReset_StartNewBaselineWithoutNegativeRates()
    {
        var clock = new Clock();
        var requests = Substitute.For<IAspNetMetricsSnapshotService>();
        var http = new AspNetMetricsSnapshotModel { TotalRequests = 10, Status2xx = 10, TotalLatencyMs = 100 };
        requests.GetSnapshot().Returns(_ => http);
        using var sut = new DashboardSystemHistory(requests: requests, timeProvider: clock);
        Json(sut).GetProperty("sourceStatus").GetString().ShouldBe("Runtime metrics unavailable");
        http = new() { TotalRequests = 1, Status2xx = 1, TotalLatencyMs = 5 };
        clock.Advance(TimeSpan.FromSeconds(1));
        Last(sut).GetProperty("completed").ValueKind.ShouldBe(JsonValueKind.Null);
        http = null;
        clock.Advance(TimeSpan.FromSeconds(1));
        Last(sut).GetProperty("latency").ValueKind.ShouldBe(JsonValueKind.Null);
        http = new() { TotalRequests = 20, Status2xx = 20, TotalLatencyMs = 400 };
        clock.Advance(TimeSpan.FromSeconds(1));
        Last(sut).GetProperty("completed").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    /// <summary>A restored HTTP checkpoint starts a fresh derivative baseline even within the same process.</summary>
    /// <example><code>tests.Snapshot_RestoredTotals_DoNotCreateRequestRateSpike();</code></example>
    [Fact]
    public void Snapshot_RestoredTotals_DoNotCreateRequestRateSpike()
    {
        var clock = new Clock();
        var requests = Substitute.For<IAspNetMetricsSnapshotService>();
        var http = new AspNetMetricsSnapshotModel { TotalRequests = 1, Status2xx = 1, TotalLatencyMs = 10 };
        requests.GetSnapshot().Returns(_ => http);
        using var sut = new DashboardSystemHistory(requests: requests, timeProvider: clock);
        http = new() { TotalRequests = 1001, Status2xx = 1001, TotalLatencyMs = 10010, AccumulationVersion = 1 };
        clock.Advance(TimeSpan.FromSeconds(1));
        Last(sut).GetProperty("completed").ValueKind.ShouldBe(JsonValueKind.Null);
        http = new() { TotalRequests = 1003, Status2xx = 1003, TotalLatencyMs = 10050, AccumulationVersion = 1 };
        clock.Advance(TimeSpan.FromSeconds(1));
        Last(sut).GetProperty("completed").GetDouble().ShouldBe(2);
        Last(sut).GetProperty("latency").GetDouble().ShouldBe(20);
    }

    [Fact]
    public void Snapshot_MissingOrFailedSources_KeepValuesUnavailable()
    {
        var clock = new Clock();
        var runtime = Substitute.For<IDotNetMetricsSnapshotService>();
        runtime.GetSnapshot().Returns(_ => throw new InvalidOperationException("unavailable"));
        using var sut = new DashboardSystemHistory(runtime, timeProvider: clock);
        Json(sut).GetProperty("observed").GetBoolean().ShouldBeFalse();
        Last(sut).EnumerateObject().ShouldAllBe(item => item.Value.ValueKind == JsonValueKind.Null);
        using var disabled = new DashboardSystemHistory(timeProvider: new Clock());
        Json(disabled).GetProperty("enabled").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public void Snapshot_RetentionAndDisposal_RetainRecentPointsAndStopSampling()
    {
        var clock = new Clock();
        using var sut = new DashboardSystemHistory(timeProvider: clock);
        for (var i = 0; i < 1000; i++) clock.Advance(TimeSpan.FromSeconds(1));
        Json(sut).GetProperty("samples").GetArrayLength().ShouldBe(900);
        var before = Json(sut).GetProperty("samples")[899].GetProperty("at").GetDateTimeOffset();
        sut.Dispose();
        clock.Advance(TimeSpan.FromHours(1));
        Json(sut).GetProperty("samples").GetArrayLength().ShouldBe(900);
        Json(sut).GetProperty("samples")[899].GetProperty("at").GetDateTimeOffset().ShouldBe(before);
    }

    [Fact]
    public async Task Routes_CustomPaths_SeparateOverviewAndDiagnosticsAndRememberView()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDashboard(options =>
        {
            options.AllowAnonymous().WithGroupPath("/ops");
            options.Build().EndpointPaths.SystemDiagnostics = "/runtime/charts";
            options.Build().EndpointPaths.SystemDiagnosticsData = "/runtime/samples";
        });
        await using var app = builder.Build();
        app.MapEndpoints();
        await app.StartAsync();
        var client = app.GetTestClient();
        var overview = await client.GetStringAsync("/ops/system");
        overview.ShouldContain("Busiest Routes");
        overview.ShouldNotContain("system-cpu-history");
        overview.ShouldNotContain("bdk.dashboard.system.samples");
        overview.ShouldContain("/ops/runtime/charts");
        var html = await client.GetStringAsync("/ops/runtime/charts");
        for (var i = 0; i < 4; i++) html.ShouldContain($"id=\"system-metric-chart-{i}\"");
        html.ShouldContain("/ops/runtime/samples");
        html.ShouldContain("Managed");
        html.ShouldContain("Interval mean");
        var snapshot = await client.GetFromJsonAsync<JsonElement>("/ops/runtime/samples");
        snapshot.GetProperty("enabled").GetBoolean().ShouldBeFalse();
        var provider = app.Services.GetServices<IDashboardPageProvider>().OfType<DashboardPageProvider>().Single();
        provider.GetPages(new Microsoft.AspNetCore.Http.DefaultHttpContext()).Single(page => page.Key == "dashboard.system")
            .RememberedViews["diagnostics"].ShouldBe("/ops/runtime/charts");
    }

    private static JsonElement Json(DashboardSystemHistory history, string view = null) => JsonSerializer.SerializeToElement(history.Snapshot(view), new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static JsonElement Last(DashboardSystemHistory history) => Json(history).GetProperty("samples").EnumerateArray().Last().GetProperty("values");

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 11, 4, 15, 0, 0, TimeSpan.Zero);
        private TimerCallback callback;
        public int TimerCount;

        public override DateTimeOffset GetUtcNow() => this.now;

        public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
        {
            this.TimerCount++;
            this.callback = callback;
            callback(state);
            return new Timer(_ => { }, null, Timeout.Infinite, Timeout.Infinite);
        }

        public void Advance(TimeSpan duration)
        {
            this.now += duration;
            this.callback(null);
        }
    }
}
