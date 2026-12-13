// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Dashboard;

using BridgingIT.DevKit.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MetricsRoutes = Metrics.Dashboard.DashboardEndpoints;

/// <summary>Resolves incident destinations inside the current dashboard group.</summary>
/// <example><code>var path = DashboardIncidentLinks.BuildTarget(context, page.Url);</code></example>
public static class DashboardIncidentLinks
{
    /// <summary>Adds the application's base path to a local dashboard route.</summary>
    /// <example><code>var local = DashboardIncidentLinks.BuildTarget(context, page.Url);</code></example>
    public static string BuildTarget(HttpContext context, string path)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '/' || path.StartsWith("//", StringComparison.Ordinal) ||
            path.Contains('\\') || path.Contains('#') || path.Contains('?') || path.Contains("..", StringComparison.Ordinal) ||
            path.Any(char.IsControl)) return null;
        return DashboardPath.Combine(context.Request.PathBase, path);
    }

    /// <summary>Rebuilds an incident query using the original interval, owner and supported resource fields.</summary>
    /// <example><code>var query = DashboardIncidentLinks.ReturnQuery(context.Request.Query);</code></example>
    public static string ReturnQuery(IQueryCollection input)
    {
        if (input["nodeId"].Count > 1 || input["runId"].Count > 1 || input["allNodes"].Count > 1 ||
            input["allNodes"].FirstOrDefault() is not (null or "true")) return null;
        var node = input["nodeId"].FirstOrDefault();
        var run = input["runId"].FirstOrDefault();
        if (run != null && !Guid.TryParseExact(run, "N", out _)) return null;
        var owner = new MetricsViewSelection(node, run == null ? null : Guid.ParseExact(run, "N"), node == null || input.ContainsKey("allNodes"));
        owner.Validate();
        var bounds = input.ContainsKey("from") ? new QueryCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
        {
            ["fromUtc"] = input["from"], ["toUtc"] = input["to"]
        }) : input;
        if (!bounds.ContainsKey("fromUtc")) return null;
        var range = DashboardIncidentRange.Parse(bounds, TimeProvider.System);
        var query = range.WriteQuery(true) + "&" + MetricsDashboardSelection.Query(owner);
        foreach (var key in new[] { "resourceId", "clientId", "provider", "collection", "scope", "store", "container" })
        {
            var values = input["origin_" + key];
            if (values.Count == 0) continue;
            if (values.Count != 1 || values[0] is not { Length: > 0 and <= 512 } value || value.Any(char.IsControl)) return null;
            query += "&" + key + "=" + Uri.EscapeDataString(value);
        }

        return query;
    }

    /// <summary>Maps a known source and view to its registered route. Arbitrary return URLs are never accepted.</summary>
    /// <example><code>var back = DashboardIncidentLinks.BuildReturn(context, "documents", "usage");</code></example>
    public static string BuildReturn(HttpContext context, string origin, string view = null)
    {
        var key = origin switch
        {
            "app" or "dotnet" or "aspnet" or "database" or "routes" => "metrics",
            "system" or "messaging" or "jobs" or "queueing" or "orchestrations" => origin,
            "blobs" or "documents" or "files" when view is "diagnostics" or "usage" => "storage." + origin,
            "caching" => "application.caching",
            _ => null
        };
        if (key == null || view != null && !key.StartsWith("storage.", StringComparison.Ordinal)) return null;
        var page = context.GetDashboardPages().FirstOrDefault(p => p.Key == key);
        if (page == null) return null;
        var url = key == "metrics"
            ? MetricsRoutes.BuildMetricsPath(context.RequestServices.GetRequiredService<DashboardEndpointsOptions>(), origin)
            : page.RememberedViews?.GetValueOrDefault(view ?? "diagnostics") ?? page.Url;
        return BuildTarget(context, url);
    }
}
