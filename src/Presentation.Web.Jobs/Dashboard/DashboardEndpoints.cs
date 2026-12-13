// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Presentation.Web.Jobs.Dashboard;

using BridgingIT.DevKit.Application.Jobs;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

/// <summary>
/// Maps the Jobs dashboard plugin pages, content fragment, and inline action routes.
/// </summary>
/// <example>
/// <code>
/// services.AddDashboard(options => options.WithPluginAssemblyContaining&lt;DashboardEndpoints&gt;());
/// </code>
/// </example>
public sealed class DashboardEndpoints(DashboardEndpointsOptions options) : EndpointsBase, IDashboardEndpoints
{
    internal const string JobsPath = "/jobs";
    internal const string JobsContentPath = "/jobs/content";
    internal const string JobsDataContentPath = "/jobs/data/content";
    internal const string JobsRealtimeDataPath = "/jobs/data/realtime";
    internal const string JobsHistoryDataPath = "/jobs/data/history";

    internal static readonly IReadOnlyList<DashboardWorkloadChart> DiagnosticsCharts =
    [
        new("Execution rate", "executions/s", [new("bdk_jobs_executions_started", "Started"), new("bdk_jobs_executions_completed", "Completed")])
            { Description = "Executions started and completed per second. A gap between the lines can indicate that work is accumulating." },
        new("Outcome rates", "executions/s", [new("bdk_jobs_executions_completed", "Completed"), new("bdk_jobs_executions_failed", "Failed"), new("bdk_jobs_executions_retried", "Retried"), new("bdk_jobs_executions_timedout", "Timed out"), new("bdk_jobs_executions_cancelled", "Cancelled"), new("bdk_jobs_executions_interrupted", "Interrupted")])
            { Description = "Executions per second by outcome. A retried job can contribute more than one attempt." },
        new("Execution duration", "ms", [new("bdk_jobs_execution_duration", "Mean execution", true)])
            { Description = "Mean time spent running a job during each sample interval. Scheduling delay is measured separately." },
        new("Scheduling delay", "ms", [new("bdk_jobs_occurrence_age", "Mean delay after due time", true)])
            { Description = "Mean time between a scheduled occurrence becoming due and its execution starting." }
    ];

    /// <inheritdoc />
    public override void Map(IEndpointRouteBuilder app)
    {
        options ??= new DashboardEndpointsOptions();

        if (!options.Enabled)
        {
            return;
        }

        var group = this.MapGroup(app, options)
            .WithTags("_bdk.Dashboard");

        group.MapDashboardPage<Pages.Index>(
            JobsPath,
            "_bdk.Dashboard.Jobs",
            "Dashboard Jobs",
            "Shows registered jobs with their triggers, occurrences, and management actions.");

        group.MapDashboardPage<Pages.Index>(
            JobsPath + "/diagnostics",
            "_bdk.Dashboard.Jobs.Diagnostics", "Jobs Diagnostics", "Shows jobs diagnostics.");

        group.MapDashboardPage<Pages.Index>(
            JobsPath + "/occurrences",
            "_bdk.Dashboard.Jobs.Occurrences", "Job Occurrences", "Shows retained job occurrences.");

        group.MapDashboardPage<Pages.Content>(
            JobsContentPath,
            "_bdk.Dashboard.JobsContent",
            "Dashboard Jobs Content",
            "Shows the jobs dashboard content fragment.");

        group.MapDashboardPage<Pages.Data>(
            JobsDataContentPath,
            "_bdk.Dashboard.JobsDataContent",
            "Dashboard Jobs Data Content",
            "Shows the refreshable jobs dashboard data fragment.");

        // Graph data endpoints
        var metricHistory = new DashboardMetricsHistory(DiagnosticsCharts.SelectMany(chart => chart.Series), timeProvider: app.ServiceProvider.GetService<TimeProvider>(), feature: "jobs", control: app.ServiceProvider.GetService<IMetricsControl>(), metricsAvailable: app.ServiceProvider.GetService<IMetricsService>() is not null);
        var metricsRegistration = app.ServiceProvider.GetRequiredService<MetricsStorageSourceRegistry>().Register(metricHistory);
        app.ServiceProvider.GetRequiredService<IHostApplicationLifetime>().ApplicationStopped.Register(metricsRegistration.Dispose);
        app.ServiceProvider.GetRequiredService<IHostApplicationLifetime>().ApplicationStopped.Register(metricHistory.Dispose);
        group.MapGet(JobsRealtimeDataPath, (Delegate)((HttpContext context) => MetricsDurableEndpoints.ReadHistoryAsync(context, "diagnostics_jobs")))
            .WithName("_bdk.Dashboard.Jobs.RealtimeData").WithSummary("Measured jobs throughput and latency").ExcludeFromDescription();

        group.MapGet(JobsHistoryDataPath, async (HttpContext ctx, CancellationToken ct) =>
        {
            var query = ctx.RequestServices.GetService<IJobSchedulerQueryService>();
            if (query is null)
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            var window = ctx.Request.Query.TryGetValue("window", out var values)
                ? values.ToString().ToLowerInvariant()
                : "day";

            var (fromUtc, bucketMinutes) = window switch
            {
                "week" => (DateTimeOffset.UtcNow.AddDays(-7), 360),
                "month" => (DateTimeOffset.UtcNow.AddDays(-30), 1440),
                _ => (DateTimeOffset.UtcNow.AddDays(-1), 60),
            };

            var timeline = await query.GetDashboardTimelineAsync(new JobSchedulerTimelineRequest
            {
                Mode = JobSchedulerTimelineMode.Occurrences,
                From = fromUtc,
                To = DateTimeOffset.UtcNow,
                Bucket = bucketMinutes,
            }, ct);

            if (timeline.IsFailure)
            {
                return Results.Problem(timeline.Errors.FirstOrDefault()?.Message ?? "History jobs data could not be loaded.");
            }

            var buckets = timeline.Value.Buckets
                .Select(bucket => new
                {
                    startUtc = bucket.BucketStartUtc,
                    endUtc = bucket.BucketEndUtc,
                    running = GetCount(bucket.CountsByStatus, "Running"),
                    completed = GetCount(bucket.CountsByStatus, "Completed"),
                    failed = GetCount(bucket.CountsByStatus, "Failed"),
                })
                .ToArray();

            return Results.Ok(new
            {
                window,
                fromUtc,
                toUtc = DateTimeOffset.UtcNow,
                bucketMinutes,
                buckets,
            });
        }).WithName("_bdk.Dashboard.Jobs.HistoryData").WithSummary("Jobs history data").ExcludeFromDescription();

        if (IsAliveEnabled(app))
        {
            group.MapPost("/jobs/alive", async (HttpContext ctx, CancellationToken ct) =>
            {
                var svc = ctx.RequestServices.GetService<IJobSchedulerService>();
                if (svc is null)
                {
                    return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                }

                var data = new AliveJobData
                {
                    Source = "dashboard",
                    CorrelationId = CorrelationIdGenerator.Create(),
                };

                var result = await svc.DispatchAsync(
                    AliveJob.JobName,
                    data,
                    new JobDispatchOptions
                    {
                        TriggerName = AliveJob.TriggerName,
                        CorrelationId = data.CorrelationId,
                    },
                    ct);

                return result.IsSuccess
                    ? Results.Ok(new
                    {
                        occurrenceId = result.Value.OccurrenceId,
                        correlationId = result.Value.CorrelationId,
                    })
                    : Results.Problem(result.Errors.FirstOrDefault()?.Message);
            }).WithName("_bdk.Dashboard.Jobs.Alive").WithSummary("Dispatch jobs alive probe").ExcludeFromDescription();
        }

        // Job action endpoints — resolved directly from in-process IJobSchedulerService
        group.MapPost("/jobs/dispatch/{jobName}", async (string jobName, HttpContext ctx, CancellationToken ct) =>
        {
            var svc = ctx.RequestServices.GetService<IJobSchedulerService>();
            if (svc is null) return Results.StatusCode(503);
            var result = await svc.DispatchAsync(jobName, cancellationToken: ct);
            return result.IsSuccess ? Results.Ok() : Results.Problem(result.Errors.FirstOrDefault()?.Message);
        }).WithName("_bdk.Dashboard.Jobs.Dispatch").WithSummary("Dispatch job").ExcludeFromDescription();

        group.MapPost("/jobs/pause/{jobName}", async (string jobName, HttpContext ctx, CancellationToken ct) =>
        {
            var svc = ctx.RequestServices.GetService<IJobSchedulerService>();
            if (svc is null) return Results.StatusCode(503);
            var result = await svc.PauseJobAsync(jobName, cancellationToken: ct);
            return result.IsSuccess ? Results.Ok() : Results.Problem(result.Errors.FirstOrDefault()?.Message);
        }).WithName("_bdk.Dashboard.Jobs.Pause").WithSummary("Pause job").ExcludeFromDescription();

        group.MapPost("/jobs/resume/{jobName}", async (string jobName, HttpContext ctx, CancellationToken ct) =>
        {
            var svc = ctx.RequestServices.GetService<IJobSchedulerService>();
            if (svc is null) return Results.StatusCode(503);
            var result = await svc.ResumeJobAsync(jobName, cancellationToken: ct);
            return result.IsSuccess ? Results.Ok() : Results.Problem(result.Errors.FirstOrDefault()?.Message);
        }).WithName("_bdk.Dashboard.Jobs.Resume").WithSummary("Resume job").ExcludeFromDescription();

        group.MapPost("/jobs/enable/{jobName}", async (string jobName, HttpContext ctx, CancellationToken ct) =>
        {
            var svc = ctx.RequestServices.GetService<IJobSchedulerService>();
            if (svc is null) return Results.StatusCode(503);
            var result = await svc.EnableJobAsync(jobName, cancellationToken: ct);
            return result.IsSuccess ? Results.Ok() : Results.Problem(result.Errors.FirstOrDefault()?.Message);
        }).WithName("_bdk.Dashboard.Jobs.Enable").WithSummary("Enable job").ExcludeFromDescription();

        group.MapPost("/jobs/disable/{jobName}", async (string jobName, HttpContext ctx, CancellationToken ct) =>
        {
            var svc = ctx.RequestServices.GetService<IJobSchedulerService>();
            if (svc is null) return Results.StatusCode(503);
            var result = await svc.DisableJobAsync(jobName, cancellationToken: ct);
            return result.IsSuccess ? Results.Ok() : Results.Problem(result.Errors.FirstOrDefault()?.Message);
        }).WithName("_bdk.Dashboard.Jobs.Disable").WithSummary("Disable job").ExcludeFromDescription();

        // Occurrence action endpoints
        group.MapPost("/jobs/occurrences/{occurrenceId:guid}/cancel", async (Guid occurrenceId, HttpContext ctx, CancellationToken ct) =>
        {
            var svc = ctx.RequestServices.GetService<IJobSchedulerService>();
            if (svc is null) return Results.StatusCode(503);
            var result = await svc.CancelOccurrenceAsync(occurrenceId, cancellationToken: ct);
            return result.IsSuccess ? Results.Ok() : Results.Problem(result.Errors.FirstOrDefault()?.Message);
        }).WithName("_bdk.Dashboard.Jobs.CancelOccurrence").WithSummary("Cancel occurrence").ExcludeFromDescription();

        group.MapPost("/jobs/occurrences/{occurrenceId:guid}/interrupt", async (Guid occurrenceId, HttpContext ctx, CancellationToken ct) =>
        {
            var svc = ctx.RequestServices.GetService<IJobSchedulerService>();
            if (svc is null) return Results.StatusCode(503);
            var result = await svc.InterruptOccurrenceAsync(occurrenceId, cancellationToken: ct);
            return result.IsSuccess ? Results.Ok() : Results.Problem(result.Errors.FirstOrDefault()?.Message);
        }).WithName("_bdk.Dashboard.Jobs.InterruptOccurrence").WithSummary("Interrupt occurrence").ExcludeFromDescription();

        group.MapPost("/jobs/occurrences/{occurrenceId:guid}/retry", async (Guid occurrenceId, HttpContext ctx, CancellationToken ct) =>
        {
            var svc = ctx.RequestServices.GetService<IJobSchedulerService>();
            if (svc is null) return Results.StatusCode(503);
            var result = await svc.RetryOccurrenceAsync(occurrenceId, cancellationToken: ct);
            return result.IsSuccess ? Results.Ok() : Results.Problem(result.Errors.FirstOrDefault()?.Message);
        }).WithName("_bdk.Dashboard.Jobs.RetryOccurrence").WithSummary("Retry occurrence").ExcludeFromDescription();

        group.MapPost("/jobs/purge", async (HttpContext ctx, CancellationToken ct) =>
        {
            var svc = ctx.RequestServices.GetService<IJobSchedulerMaintenanceService>();
            if (svc is null) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

            var report = await svc.PurgeOccurrencesAsync(new JobPurgeOccurrencesRequest
            {
                OlderThan = DateTimeOffset.UtcNow.AddDays(1),
                BatchSize = int.MaxValue,
            }, ct);

            return Results.Ok(report);
        }).WithName("_bdk.Dashboard.Jobs.Purge").WithSummary("Purge job occurrences").ExcludeFromDescription();
    }

    internal static string BuildJobsPath(DashboardEndpointsOptions opts) =>
        DashboardPath.Combine(opts?.GroupPath, JobsPath);

    internal static string BuildJobsContentPath(DashboardEndpointsOptions opts) =>
        DashboardPath.Combine(opts?.GroupPath, JobsContentPath);

    internal static string BuildJobsDataContentPath(DashboardEndpointsOptions opts) =>
        DashboardPath.Combine(opts?.GroupPath, JobsDataContentPath);

    internal static string BuildJobsActionBase(DashboardEndpointsOptions opts) =>
        DashboardPath.Combine(opts?.GroupPath, JobsPath);

    internal static string BuildJobsRealtimeDataPath(DashboardEndpointsOptions opts) =>
        DashboardPath.Combine(opts?.GroupPath, JobsRealtimeDataPath);

    internal static string BuildJobsHistoryDataPath(DashboardEndpointsOptions opts) =>
        DashboardPath.Combine(opts?.GroupPath, JobsHistoryDataPath);

    private static bool IsAliveEnabled(IEndpointRouteBuilder app) =>
        app.ServiceProvider.GetService<JobAliveOptions>()?.Enabled == true;

    private static long GetCount(IReadOnlyDictionary<string, long> countsByStatus, string key)
    {
        if (countsByStatus is null)
        {
            return 0;
        }

        return countsByStatus.TryGetValue(key, out var value) ? value : 0;
    }
}
