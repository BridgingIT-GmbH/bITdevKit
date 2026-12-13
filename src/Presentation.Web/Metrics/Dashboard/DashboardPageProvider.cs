// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Presentation.Web.Metrics.Dashboard;

using System.Globalization;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Provides metrics dashboard page descriptors.
/// </summary>
/// <example>
/// <code>
/// var pages = provider.GetPages(httpContext);
/// </code>
/// </example>
public sealed class DashboardPageProvider(DashboardEndpointsOptions options) : IDashboardPageProvider
{
    /// <inheritdoc />
    public IEnumerable<DashboardPage> GetPages(HttpContext httpContext)
    {
        yield return new DashboardPage("metrics", "Metrics", "people", DashboardPath.Combine(options.GroupPath, options.EndpointPaths.Metrics))
        {
            Group = "bdk",
            GroupOrder = 0,
            Order = 20,
            Description = "Application and runtime metrics",
            RememberedViews = DashboardEndpoints.Views.ToDictionary(view => view, view => DashboardEndpoints.BuildMetricsPath(options, view)),
            Card = async context =>
            {
                var identity = context.RequestServices.GetRequiredService<INodeIdentityProvider>();
                var query = await context.RequestServices.GetRequiredService<MetricsDashboardQueryService>().ReadAsync(new(identity.GetCurrent().NodeId), context.RequestAborted);
                var requests = query.IsSuccess ? (long?)query.Value.Http.TotalRequests : null;
                var cpu = query.IsSuccess && query.Value.Runtimes.Count == 1 ? (double?)query.Value.Runtimes[0].Snapshot.CpuUsagePercent : null;

                return new DashboardPageCard("Metrics", "Runtime and request metrics", requests?.ToString("N0", CultureInfo.InvariantCulture) ?? "-")
                {
                    Detail = cpu.HasValue ? $"{cpu.Value.ToString("N2", CultureInfo.InvariantCulture)}% CPU" : "Metrics not available",
                    Icon = "people",
                    Url = DashboardPath.Combine(options.GroupPath, options.EndpointPaths.Metrics),
                    Group = "bdk",
                    GroupOrder = 0,
                    Order = 20
                };
            }
        };
    }
}
