// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Dashboard;

using BridgingIT.DevKit.Common;
using Microsoft.AspNetCore.Http;

/// <summary>Combines the applied chart interval with a validated application owner and return destination.</summary>
/// <example><code>var pinned = DashboardIncidentSelection.Read(context, identity, clock).Freeze();</code></example>
public sealed record DashboardIncidentSelection(DashboardIncidentRange Range, MetricsViewSelection Owner, string Origin, string OriginView)
{
    /// <summary>Parses a typed incident context before any history or log access.</summary>
    /// <example><code>var selection = DashboardIncidentSelection.Read(context, identity, clock);</code></example>
    public static DashboardIncidentSelection Read(HttpContext context, INodeIdentityProvider identity, TimeProvider clock, string defaultRange = "15m")
    {
        var query = context.Request.Query;
        var origin = query["origin"].FirstOrDefault();
        var view = query["originView"].FirstOrDefault();
        if (query["origin"].Count > 1 || query["originView"].Count > 1 ||
            origin is not (null or "dotnet" or "aspnet" or "app" or "routes" or "database" or "system" or "jobs" or "messaging"
                or "queueing" or "orchestrations" or "blobs" or "documents" or "files" or "caching") ||
            view != null && (view is not ("diagnostics" or "usage") || origin is not ("blobs" or "documents" or "files")) ||
            !MetricsDashboardSelection.TryResolve(context, identity, out var owner))
            throw new ArgumentException("Invalid investigation selection.");

        return new(DashboardIncidentRange.Parse(query, clock, defaultRange), owner, origin, view);
    }

    /// <summary>Stops a rolling window at its last resolved bounds.</summary>
    /// <example><code>var pinned = selection.Freeze();</code></example>
    public DashboardIncidentSelection Freeze() => this with { Range = this.Range.IntersectZoom(this.Range.From, this.Range.To) };

    /// <summary>Serializes only validated fields for a dashboard link.</summary>
    /// <example><code>var url = path + "?" + pinned.ToRouteValues();</code></example>
    public string ToRouteValues() => this.Range.WriteQuery() + "&" + MetricsDashboardSelection.Query(this.Owner)
        + (this.Origin == null ? "" : "&origin=" + Uri.EscapeDataString(this.Origin))
        + (this.OriginView == null ? "" : "&originView=" + Uri.EscapeDataString(this.OriginView));
}
