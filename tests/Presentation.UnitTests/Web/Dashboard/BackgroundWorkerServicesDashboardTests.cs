// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Dashboard;

using System.Net;
using BridgingIT.DevKit.Application.Utilities;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;

/// <summary>Verifies the Services catalog, worker-dialog routes, and Health card.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~BackgroundWorkerServicesDashboardTests</code></example>
public class BackgroundWorkerServicesDashboardTests
{
    /// <summary>Checks that normal and direct entry points render the overview and load worker details separately.</summary>
    /// <example><code>GET /monitor/ops/services/1</code></example>
    [Fact]
    public async Task Routes_WorkerRegistered_OverviewHostsDialogAndDetailsAreAFragment()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDashboard(options => options.AllowAnonymous().WithGroupPath("/ops"));
        builder.Services.AddHostedService<ReportWorker>();
        builder.Services.AddHostedService<CleanupWorker>();
        await using var app = builder.Build();
        app.UsePathBase("/monitor");
        app.MapEndpoints();
        await app.StartAsync();
        using var sut = app.GetTestClient();
        const string ServicesPath = "/monitor/ops/services";
        var workers = app.Services.GetServices<IHostedService>().OfType<BackgroundWorkerService>().ToArray();
        var reportId = Array.FindIndex(workers, worker => worker is ReportWorker) + 1;
        var cleanupId = Array.FindIndex(workers, worker => worker is CleanupWorker) + 1;
        var missingId = workers.Length + 1;
        var workerPath = ServicesPath + "/" + reportId;

        // Act
        var overview = await sut.GetStringAsync(ServicesPath);
        var catalog = await sut.GetStringAsync(ServicesPath + "/content");
        var directLink = await sut.GetStringAsync(workerPath);
        var details = await sut.GetStringAsync(workerPath + "/content");
        var detailsWithoutDescription = await sut.GetStringAsync(ServicesPath + "/" + cleanupId + "/content");
        using var missingWorker = await sut.GetAsync(ServicesPath + "/" + missingId);
        using var missingFragment = await sut.GetAsync(ServicesPath + "/" + missingId + "/content");

        // Assert
        overview.ShouldContain(">Background workers</h2>");
        overview.ShouldContain("id=\"services-details-modal\"");
        overview.ShouldNotContain("aria-label=\"Worker status\"");
        catalog.ShouldContain($"href=\"{workerPath}\"");
        catalog.ShouldContain("aria-haspopup=\"dialog\"");
        catalog.ShouldContain($"data-services-details-url=\"{workerPath}/content\"");
        catalog.ShouldNotContain("id=\"services-details-modal\"");
        catalog.ShouldNotContain("id=\"services-worker-description\"");
        directLink.ShouldContain(">Background workers</h2>");
        directLink.ShouldContain($"data-selected-worker-id=\"{reportId}\"");
        directLink.ShouldContain($"data-content-url=\"{ServicesPath}/content\"");
        details.ShouldContain("data-services-worker-details");
        details.ShouldContain("Prepares reports from &lt;draft&gt; &amp; approved records.");
        details.ShouldNotContain("<draft>");
        details.ShouldContain("Active and pending work");
        details.ShouldContain("Recent work");
        details.ShouldNotContain("id=\"services-details-modal\"");
        detailsWithoutDescription.ShouldContain("data-services-worker-details");
        detailsWithoutDescription.ShouldNotContain("id=\"services-worker-description\"");
        missingWorker.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        missingFragment.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    /// <summary>Checks that the aggregate worker health result has a Services label in the dashboard.</summary>
    /// <example><code>GET /ops/health/content</code></example>
    [Fact]
    public async Task Health_WorkerCheckRegistered_DisplaysServicesAndPreservesReportKey()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDashboard(options => options.AllowAnonymous().WithGroupPath("/ops"));
        builder.Services.AddHostedService<ReportWorker>();
        builder.Services.TryAddBackgroundWorkerHealthCheck();
        builder.Services.AddHealthChecks().AddCheck("Report storage", () => HealthCheckResult.Healthy());
        await using var app = builder.Build();
        app.MapEndpoints();
        await app.StartAsync();
        using var sut = app.GetTestClient();

        // Act
        var html = await sut.GetStringAsync("/ops/health/content");
        var report = await app.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync();

        // Assert
        html.ShouldContain(">Services</h6>");
        html.ShouldContain(">Report storage</h6>");
        html.ShouldNotContain(">BackgroundWorkers</h6>");
        report.Entries.Keys.ShouldContain("BackgroundWorkers");
    }

    /// <summary>Shows copyable IDs and links stored logs from the operation's start time.</summary>
    /// <example><code>GET /monitor/ops/services/1/content</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Details_CompletedOperation_ShowsCorrelation(bool hasLogStore)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDashboard(options => options.AllowAnonymous().WithGroupPath("/ops"));
        builder.Services.AddHostedService<CompletedWorker>();
        if (hasLogStore)
        {
            builder.Services.AddSingleton(Substitute.For<ILogEntryService>());
        }

        await using var app = builder.Build();
        app.UsePathBase("/monitor");
        app.MapEndpoints();
        await app.StartAsync();
        using var sut = app.GetTestClient();
        var worker = app.Services.GetServices<IHostedService>().OfType<CompletedWorker>().Single();
        await worker.ExecuteTask.WaitAsync(TimeSpan.FromSeconds(5));
        var operation = worker.GetWorkSnapshot().Recent.Single();

        var workers = app.Services.GetServices<IHostedService>().OfType<BackgroundWorkerService>().ToArray();
        var workerId = Array.FindIndex(workers, candidate => ReferenceEquals(candidate, worker)) + 1;
        var html = WebUtility.HtmlDecode(await sut.GetStringAsync($"/monitor/ops/services/{workerId}/content"));

        html.ShouldContain($"data-dashboard-copy=\"{operation.CorrelationId}\"");
        var logsPath = "href=\"/monitor/ops/logentries?";
        if (hasLogStore)
        {
            html.ShouldContain(logsPath);
            html.ShouldContain($"correlationId={operation.CorrelationId}");
            html.ShouldContain("from=2025-01-02T03%3A04%3A05");
        }
        else
        {
            html.ShouldNotContain(logsPath);
        }
    }

    private sealed class CompletedWorker(IHostApplicationLifetime lifetime)
        : BackgroundWorkerService(BackgroundWorkerServiceOptions.StartupOnly(), lifetime, new FixedClock())
    {
        protected override Task ExecuteIterationAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2025, 1, 2, 3, 4, 5, TimeSpan.Zero);
    }

    private sealed class ReportWorker(IHostApplicationLifetime lifetime)
        : BackgroundWorkerService(new() { Schedule = BackgroundWorkerSchedule.None }, lifetime)
    {
        /// <inheritdoc />
        /// <example><code>var description = worker.Description;</code></example>
        public override string Description => "Prepares reports from <draft> & approved records.";
    }

    private sealed class CleanupWorker(IHostApplicationLifetime lifetime)
        : BackgroundWorkerService(new() { Schedule = BackgroundWorkerSchedule.None }, lifetime);
}
