// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Presentation.Web.Metrics.Dashboard.Pages;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Represents the server-rendered dashboard metrics page state.
/// </summary>
/// <example>
/// <code>
/// var model = new DashboardMetricsViewModel
/// {
///     ContentPath = "/_bdk/dashboard/metrics/content",
///     App = durableView.App
/// };
/// </code>
/// </example>
public class DashboardMetricsViewModel
{
    /// <summary>Gets or sets the independently queried run and resource reports used by all tabs.</summary>
    /// <example><code>var attention = model.Health.NeedsAttention;</code></example>
    public MetricsHealthDashboard Health { get; set; } = new([], false, false, true);

    /// <summary>Gets or sets the pinned selection that identifies this report during refresh.</summary>
    /// <example><code>var selection = model.HealthSelection;</code></example>
    public string HealthSelection { get; set; }

    /// <summary>Gets or sets the profiling link with the Routes tab's fixed time window and process selection.</summary>
    /// <example><code>var canOpenRequests = model.RequestsUrl != null;</code></example>
    public string RequestsUrl { get; set; }

    /// <summary>Gets or sets displayed values for which freshness is unknown or delayed.</summary>
    /// <example><code>var delayed = model.ValueWarnings.Where(x => x.Stale == true);</code></example>
    public IReadOnlyList<(MetricsDisplayedValue Value, bool? Stale)> ValueWarnings { get; set; } = [];

    /// <summary>Resolves health once for a full page and its embedded content, or for a fragment request.</summary>
    /// <example><code>var report = await DashboardMetricsViewModel.ReadHealthAsync(context, selection);</code></example>
    public static async Task<MetricsHealthDashboard> ReadHealthAsync(HttpContext context, MetricsViewSelection selection)
    {
        if (context.Items[typeof(MetricsHealthDashboard)] is MetricsHealthDashboard cached) return cached;
        MetricsHealthDashboard health = null;
        try
        {
            var service = context.RequestServices.GetService<MetricsHealthDashboardQueryService>();
            if (service is not null) health = await service.ReadAsync(selection, context.RequestAborted);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException)
            && !context.RequestAborted.IsCancellationRequested)
        {
            // Keep the measurements and controls usable when coverage cannot be verified.
        }

        health ??= new([], false, false, true);
        context.Items[typeof(MetricsHealthDashboard)] = health;
        return health;
    }

    /// <summary>Gets or sets the selected database and related instance independently of app metrics.</summary>
    /// <example><code>var scopes = model.Database?.Scopes;</code></example>
    public DatabaseMetricsSelection Database { get; set; }

    /// <summary>Gets or sets explicit durable query coverage and freshness.</summary>
    /// <example><code>var partial = !model.Coverage.Complete;</code></example>
    public BridgingIT.DevKit.Common.MetricsStorageReadResult Coverage { get; set; }

    /// <summary>Gets or sets independently observed runtime values.</summary>
    /// <example><code>var runs = model.Runtimes.Count;</code></example>
    public IReadOnlyList<MetricsRunRuntime> Runtimes { get; set; } = [];

    /// <summary>Gets or sets non-additive request concurrency per run.</summary>
    /// <example><code>var active = model.Requests[0].Active;</code></example>
    public IReadOnlyList<MetricsRunRequests> Requests { get; set; } = [];

    /// <summary>Gets or sets the effective runtime collection and storage controls.</summary>
    /// <example><code>var enabled = model.Control?.CollectionEnabled;</code></example>
    public BridgingIT.DevKit.Common.MetricsControlState Control { get; set; }

    /// <summary>Gets or sets the cached persistence and restart-recovery status.</summary>
    /// <example><code>var state = model.Persistence?.Restoration;</code></example>
    public BridgingIT.DevKit.Common.MetricsStorageStatus Persistence { get; set; }

    /// <summary>
    /// Gets or sets the dashboard-local endpoint path used to refresh the metrics content fragment.
    /// </summary>
    public string ContentPath { get; set; } = "/_bdk/dashboard/metrics/content";

    /// <summary>
    /// Gets or sets the UTC timestamp when this dashboard model was captured.
    /// </summary>
    public DateTimeOffset CapturedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// Gets or sets the full devkit metrics snapshot.
    /// </summary>
    public MetricsSnapshotModel App { get; set; } = new();

    /// <summary>
    /// Gets or sets the dashboard-oriented devkit metrics overview.
    /// </summary>
    public MetricsOverviewSnapshotModel Overview { get; set; } = new();

    /// <summary>
    /// Gets or sets the .NET runtime metrics snapshot.
    /// </summary>
    public DotNetMetricsSnapshotModel DotNet { get; set; } = new();

    /// <summary>
    /// Gets or sets the ASP.NET request metrics snapshot.
    /// </summary>
    /// <example><code>var aspNet = model.AspNet;</code></example>
    public MetricsHttpTotals AspNet { get; set; } = new();

    /// <summary>
    /// Gets or sets the ASP.NET route metrics snapshot.
    /// </summary>
    public AspNetRouteMetricsSnapshotModel AspNetRoutes { get; set; } = new();

    /// <summary>
    /// Gets the names of metrics services that are not registered.
    /// </summary>
    public List<string> UnavailableServices { get; } = [];

    /// <summary>
    /// Gets the snapshot retrieval errors that should be shown on the dashboard.
    /// </summary>
    public List<string> Errors { get; } = [];

    /// <summary>
    /// Gets a value indicating whether at least one snapshot source is available.
    /// </summary>
    public bool HasAnyMetrics =>
        this.UnavailableServices.Count < 3 || this.App.Features.Count > 0 || this.AspNet.TotalRequests > 0;
}
