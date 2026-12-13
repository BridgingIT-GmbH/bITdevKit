// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Profiling.Dashboard;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Http;

/// <summary>Constrains a profiling investigation to a fixed UTC interval and verified process identity.</summary>
/// <example><code>var incident = ProfilingIncident.Read(context.Request.Query);</code></example>
public sealed record ProfilingIncident(DateTimeOffset From, DateTimeOffset To, MetricsViewSelection Owner)
{
    /// <summary>Parses an incident link independently of remembered profiling filters.</summary>
    /// <example><code>var incident = ProfilingIncident.Read(request.Query);</code></example>
    public static ProfilingIncident Read(IQueryCollection query)
    {
        if (!query.ContainsKey("incident")) return null;
        if (query["incident"].ToString() != "true" || !query.ContainsKey("fromUtc") || query.ContainsKey("allNodes") ||
            query["nodeId"].Count > 1 || query["runId"].Count > 1 || query["session"].Count > 1 || query["run"].Count > 1)
            throw new ArgumentException("Invalid incident selection.");
        var range = DashboardIncidentRange.Parse(query, TimeProvider.System);
        var node = query["nodeId"].FirstOrDefault();
        var run = query["runId"].FirstOrDefault();
        if (run != null && !Guid.TryParseExact(run, "N", out _)) throw new ArgumentException("Invalid run.");
        var selection = new MetricsViewSelection(node, run == null ? null : Guid.ParseExact(run, "N"), node == null);
        selection.Validate();
        return new(DateTimeOffset.FromUnixTimeMilliseconds(range.From), DateTimeOffset.FromUnixTimeMilliseconds(range.To), selection);
    }

    /// <summary>Tests session overlap before loading any participations.</summary>
    /// <example><code>var candidates = sessions.Where(incident.Overlaps);</code></example>
    public bool Overlaps(RuntimeProfilingSession session) =>
        session.StartedUtc < this.To && (session.CompletedUtc ?? session.EndsUtc) > this.From;

    /// <summary>Limits the run chooser to processes participating during the incident.</summary>
    /// <example><code>var scoped = incident.Scope(session);</code></example>
    public RuntimeProfilingSessionData Scope(RuntimeProfilingSessionData session)
    {
        var nodes = session.Nodes.Where(node =>
            (this.Owner.AllNodes || node.NodeId == this.Owner.NodeId) &&
            (this.Owner.RunId == null || node.Identity.Id == this.Owner.RunId) &&
            (session.Participations.Any(p => p.RunId == node.Identity.Id && p.JoinedUtc < this.To && (p.CompletedUtc == null || p.CompletedUtc > this.From)) ||
             session.Snapshots.Any(s => s.RunId == node.Identity.Id && this.Contains(s.TimestampUtc)))).ToArray();
        var runs = nodes.Select(n => n.Identity.Id).ToHashSet();
        return session with
        {
            Nodes = nodes,
            Participations = session.Participations.Where(p => runs.Contains(p.RunId)).ToArray(),
            Snapshots = session.Snapshots.Where(s => runs.Contains(s.RunId) && this.Contains(s.TimestampUtc)).ToArray()
        };
    }

    /// <summary>Clips chart inputs without changing recorded session totals or segment durations.</summary>
    /// <example><code>var clipped = incident.Clip(nodeSession);</code></example>
    public RuntimeProfilingNodeSessionData Clip(RuntimeProfilingNodeSessionData data)
    {
        var samples = data.Snapshots.Where(s => this.Contains(s.TimestampUtc)).ToArray();
        return data with
        {
            Snapshots = samples,
            LatestSnapshot = samples.MaxBy(s => s.TimestampUtc),
            Markers = data.Markers.Where(m => this.Contains(m.TimestampUtc)).ToArray(),
            MetricObservations = data.MetricObservations.Where(m => this.Contains(m.TimestampUtc)).ToArray(),
            Segments = data.Segments.Where(s => s.StartedUtc < this.To && (s.EndedUtc == null || s.EndedUtc > this.From)).ToArray()
        };
    }

    private bool Contains(DateTimeOffset time) => time >= this.From && time < this.To;
}
