// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Presentation.Web.Metrics.Dashboard;

using BridgingIT.DevKit.Presentation.Web.Dashboard;
using BridgingIT.DevKit.Common;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Maps the metrics dashboard plugin endpoints.
/// </summary>
/// <example>
/// <code>
/// services.AddDashboard(options => options.WithPluginAssemblyContaining&lt;DashboardEndpoints&gt;());
/// </code>
/// </example>
public class DashboardEndpoints(DashboardEndpointsOptions options) : EndpointsBase, IDashboardEndpoints
{
    /// <summary>
    /// Gets the metrics view keys in tab order. The first view is served at the metrics root path.
    /// </summary>
    /// <example>
    /// <code>
    /// var isView = DashboardEndpoints.Views.Contains("dotnet");
    /// </code>
    /// </example>
    public static IReadOnlyList<string> Views { get; } = ["app", "dotnet", "aspnet", "routes", "database", "health"];

    /// <summary>
    /// Builds the full metrics page path for a view.
    /// </summary>
    /// <param name="options">The dashboard options.</param>
    /// <param name="view">The view key, for example <c>dotnet</c>. Unknown keys and <c>app</c> return the metrics root path.</param>
    /// <returns>The metrics page path.</returns>
    /// <example>
    /// <code>
    /// var path = DashboardEndpoints.BuildMetricsPath(options, "routes"); // /_bdk/dashboard/metrics/routes
    /// </code>
    /// </example>
    public static string BuildMetricsPath(DashboardEndpointsOptions options, string view = "app")
    {
        var root = DashboardPath.Combine(options.GroupPath, options.EndpointPaths.Metrics);

        return view is null || view == Views[0] || !Views.Contains(view) ? root : DashboardPath.Combine(root, view);
    }

    /// <inheritdoc />
    /// <example><code>endpoints.Map(app);</code></example>
    public override void Map(IEndpointRouteBuilder app)
    {
        options ??= new DashboardEndpointsOptions();

        if (!options.Enabled)
        {
            return;
        }

        var group = this.MapGroup(app, options)
            .WithTags("_bdk.Dashboard");
        var paths = options.EndpointPaths;

        group.MapDashboardPage<Pages.Index>(
            paths.Metrics,
            "_bdk.Dashboard.Metrics",
            "Dashboard Metrics",
            "Shows the dashboard metrics page.").AddEndpointFilter(ValidateResourceId);

        foreach (var view in Views.Skip(1))
        {
            group.MapDashboardPage<Pages.Index>(
                DashboardPath.Combine(paths.Metrics, view),
                $"_bdk.Dashboard.Metrics.{view}",
                $"Dashboard Metrics {view}",
                $"Shows the dashboard metrics {view} view.").AddEndpointFilter(ValidateResourceId);
        }

        group.MapDashboardPage<Pages.Content>(
            paths.MetricsContent,
            "_bdk.Dashboard.MetricsContent",
            "Dashboard Metrics Content",
            "Shows the dashboard metrics content fragment.").AddEndpointFilter(ValidateResourceId);

        group.MapGet(DashboardPath.Combine(paths.Metrics, "database", "resources"), (Delegate)ReadResourcesAsync)
            .WithName("_bdk.Dashboard.Metrics.Database.Resources").ExcludeFromDescription();
        group.MapPost(DashboardPath.Combine(paths.Metrics, "database", "collect"), (Delegate)CollectAsync)
            .WithName("_bdk.Dashboard.Metrics.Database.Collect").ExcludeFromDescription();

        group.MapGet(DashboardPath.Combine(paths.Metrics, "history"), (Delegate)((HttpContext context) =>
            MetricsDurableEndpoints.ReadHistoryAsync(context, "system_metrics"))).ExcludeFromDescription();
        group.MapGet(DashboardPath.Combine(paths.Metrics, "runs"), async (HttpContext context) =>
        {
            var query = context.RequestServices.GetRequiredService<IMetricsStorageQueryService>();
            var pageSize = context.RequestServices.GetRequiredService<MetricsStorageOptions>().NodePageSize;
            var node = context.Request.Query["nodeId"].FirstOrDefault();
            var cursor = context.Request.Query["cursor"].FirstOrDefault();
            var page = await query.ReadRunsAsync(new(MetricsStorageStateKind.RunWriter, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), pageSize, NodeId: node, Cursor: cursor), context.RequestAborted);
            return page.IsSuccess ? Results.Json(page.Value) : Results.BadRequest("Run catalog unavailable or selection invalid.");
        }).ExcludeFromDescription();

        group.MapPost(DashboardPath.Combine(paths.Metrics, "control/{activity}/{enabled}"),
            async (HttpContext context, string activity, string enabled) =>
        {
            if (!IsActionRequest(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            var selected = activity switch
            {
                "collection" => MetricsActivity.Collection,
                "storage" => MetricsActivity.Storage,
                "all" => MetricsActivity.All,
                _ => MetricsActivity.None
            };

            if (selected == MetricsActivity.None || !bool.TryParse(enabled, out var value))
                return Results.BadRequest("Select collection, storage, or all and a boolean enabled value.");
            var broadcasts = context.RequestServices.GetService<MetricsControlBroadcastService>();
            if (broadcasts is null) return Results.Problem("Application-wide metrics controls require WithBroadcastingControls().", statusCode: StatusCodes.Status503ServiceUnavailable);
            var targets = await broadcasts.PrepareTargetsAsync(cancellationToken: context.RequestAborted);
            if (!targets.IsSuccess) return Results.Problem("Active application processes could not be resolved.", statusCode: StatusCodes.Status503ServiceUnavailable);
            var delivered = await broadcasts.PublishAsync(new MetricsControlBroadcast(selected, value), targets.Value, cancellationToken: context.RequestAborted);
            return delivered.IsSuccess ? Results.Json(new { delivery = delivered.Value, drained = false }) : Results.Problem("Metrics command delivery failed.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }).WithName("_bdk.Dashboard.MetricsControl").ExcludeFromDescription();

        group.MapPost(DashboardPath.Combine(paths.Metrics, "clear"), async (HttpContext context) =>
        {
            if (!IsActionRequest(context))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (!context.RequestServices.GetRequiredService<IMetricsControl>().IsStorageEnabled)
                return Results.Problem("Resume metrics storage before clearing retained measurements.", statusCode: StatusCodes.Status409Conflict);

            object[] sources = [context.RequestServices.GetService<IMetricsSnapshotService>(), context.RequestServices.GetService<IAspNetMetricsSnapshotService>()];
            if (sources.Any(source => source is not null and not IClearableMetricsSnapshotService))
                return Results.Problem("A registered metrics source does not support clearing.", statusCode: StatusCodes.Status503ServiceUnavailable);
            var broadcasts = context.RequestServices.GetService<MetricsControlBroadcastService>();
            MetricsControlBroadcastTargetSnapshot targets = null;
            if (broadcasts is not null)
            {
                var prepared = await broadcasts.PrepareTargetsAsync(cancellationToken: context.RequestAborted);
                if (prepared.IsSuccess) targets = prepared.Value;
            }

            if (targets?.TargetCount > 1 && !context.RequestServices.GetRequiredService<IMetricsStorageProvider>().Capabilities.SharedCoordination)
                return Results.Problem("Clearing multiple local metrics stores requires a shared provider.", statusCode: StatusCodes.Status503ServiceUnavailable);
            var coordinator = context.RequestServices.GetRequiredService<MetricsStorageCoordinator>();
            var cleared = await coordinator.ClearAsync(Guid.NewGuid(), context.RequestAborted);
            if (!cleared.IsSuccess) return Results.Problem("Metrics storage is temporarily unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable);
            foreach (var source in sources.OfType<IClearableMetricsSnapshotService>().Where(source => source is not IMetricsStorageSource).Distinct()) source.Clear();
            context.RequestServices.GetRequiredService<IMetricsStorageQueryService>().Invalidate();
            if (broadcasts is null || targets is null) return Results.Json(new { cleared = true, notification = "Broadcasting unavailable; writers reset when they reconcile.", generation = coordinator.GetStatus().Generation });
            var delivery = await broadcasts.PublishAsync(new MetricsControlBroadcast(MetricsActivity.All, null, coordinator.GetStatus().Generation), targets, cancellationToken: context.RequestAborted);
            return Results.Json(new { cleared = true, generation = coordinator.GetStatus().Generation, delivery = delivery.IsSuccess ? delivery.Value : null, notification = delivery.IsSuccess ? null : "Partial reset delivery; writers reset when they reconcile." });
        }).WithName("_bdk.Dashboard.MetricsClear").ExcludeFromDescription();
    }

    private static ValueTask<object> ValidateResourceId(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var query = context.HttpContext.Request.Query;
        return query.TryGetValue("resourceId", out var ids) && (ids.Count != 1 || !MetricsStorageIdentity.IsKey(ids[0]))
            ? ValueTask.FromResult<object>(Results.BadRequest("Invalid resource ID."))
            : next(context);
    }

    private static async Task<Microsoft.AspNetCore.Http.IResult> ReadResourcesAsync(HttpContext context)
    {
        var cursors = context.Request.Query["cursor"];
        if (cursors.Count > 1) return Results.BadRequest("Invalid resource cursor.");
        var dashboard = context.RequestServices.GetRequiredService<DatabaseMetricsDashboardQueryService>();
        var result = await dashboard.ReadCatalogAsync(cursors.FirstOrDefault(), context.RequestAborted);
        if (!result.IsSuccess) return DatabaseFailure(result.Messages.FirstOrDefault());

        var page = result.Value;
        return Results.Json(new
        {
            resources = page.Resources.Select(item => new { item.Descriptor.ResourceId, item.Label, item.Group, item.Active }),
            page.Cursor, page.HasMore, page.Complete, page.Stale
        });
    }

    private static async Task<Microsoft.AspNetCore.Http.IResult> CollectAsync(HttpContext context)
    {
        if (!IsActionRequest(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var request = context.Request;
        var ids = request.Query["resourceId"];
        if (request.Query.Count != 1 || ids.Count != 1 || !MetricsStorageIdentity.IsKey(ids[0])
            || request.ContentLength > 0 || request.Headers.ContainsKey("Transfer-Encoding"))
            return Results.BadRequest("Select one resource ID.");

        var dashboard = context.RequestServices.GetRequiredService<DatabaseMetricsDashboardQueryService>();
        var result = await dashboard.RequestCollectionAsync(ids[0], context.RequestAborted);
        if (!result.IsSuccess) return DatabaseFailure(result.Messages.FirstOrDefault());

        return Results.Json(new { queued = result.Value.AcceptedResources, rejected = result.Value.RejectedResources },
            statusCode: StatusCodes.Status202Accepted);
    }

    private static Microsoft.AspNetCore.Http.IResult DatabaseFailure(string reason) => reason switch
    {
        "invalid-resource-selection" => Results.BadRequest("Invalid resource selection."),
        "unknown-resource" => Results.NotFound("The selected resource has no retained measurements."),
        "metrics-storage-paused" or "metrics-collection-disabled" or "no-eligible-resource" =>
            Results.Conflict("Collection is paused or the selected resource is inactive."),
        _ => Results.Problem("Metrics storage is temporarily unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable)
    };

    private static bool IsActionRequest(HttpContext context)
    {
        var origin = context.Request.Headers.Origin.ToString();
        return string.Equals(context.Request.Headers["X-Requested-With"], "fetch", StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrEmpty(origin) || string.Equals(origin, context.Request.Scheme + "://" + context.Request.Host, StringComparison.OrdinalIgnoreCase));
    }
}
