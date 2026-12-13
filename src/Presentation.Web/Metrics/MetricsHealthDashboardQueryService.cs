// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web;

using BridgingIT.DevKit.Common;

/// <summary>Combines bounded owner reports with live diagnostics for the exact local process and its verified resources.</summary>
/// <example><code>var dashboard = await health.ReadAsync(new("ledger"), token);</code></example>
public sealed class MetricsHealthDashboardQueryService(IMetricsHealthQueryService queries, MetricsHealthRegistry registry,
    MetricsStorageCoordinator writer, MetricsResourceCoordinator resources, MetricsStorageOptions options, TimeProvider clock)
{
    /// <summary>Loads one selection, preserving the reporting owner's clock and the independence of shared collectors.</summary>
    /// <example><code>var dashboard = await health.ReadAsync(new(AllNodes: true));</code></example>
    public async Task<MetricsHealthDashboard> ReadAsync(MetricsViewSelection selection, CancellationToken cancellationToken = default)
    {
        selection.Validate();
        var result = await queries.ReadAsync(selection, cancellationToken).ConfigureAwait(false);
        var view = result.IsSuccess ? result.Value : null;
        var local = registry.RunReport(writer.GetStatus());
        var reports = new List<MetricsHealthReport>();
        if (selection.AllNodes || local.NodeId == selection.NodeId && (selection.RunId == null || selection.RunId == local.RunId))
            reports.Add(local);

        foreach (var id in registry.GetResourceIds())
        {
            if (resources.GetHealthReport(id) is { } report) reports.Add(report);
        }

        return Project(view, reports, clock.GetUtcNow(), options.QueryCacheDuration);
    }

    /// <summary>Separates historical evidence and uncertain coverage from current failures. No provider access occurs during projection.</summary>
    /// <example><code>var view = MetricsHealthDashboardQueryService.Project(page, [local], now, cacheDuration);</code></example>
    public static MetricsHealthDashboard Project(MetricsHealthView view, IEnumerable<MetricsHealthReport> local,
        DateTimeOffset now, TimeSpan cacheDuration)
    {
        var owners = new Dictionary<string, MetricsHealthOwner>(StringComparer.Ordinal);
        var complete = view?.Complete == true;
        var stale = view?.Stale == true;
        foreach (var entry in view?.Owners ?? [])
        {
            var report = entry.Report;
            if (report is not null && (report.NodeId != entry.NodeId || report.RunId != entry.RunId || report.ResourceId != entry.ResourceId ||
                report.Fence != entry.Fence || report.Generation != view.Generation)) report = null;
            var historical = !entry.Active && !stale;
            var unknown = stale || !historical && (report is null || MetricsHealthPolicy.IsDisplayedValueStale(report.ReportedAtUtc, now,
                report.RenewalInterval, 1, report.CaptureInterval, cacheDuration) == true);
            owners[entry.ResourceId ?? entry.RunId.ToString("N")] =
                new(entry.NodeId, entry.RunId, entry.ResourceId, entry.Feature, report, historical, unknown);
        }

        foreach (var report in local)
        {
            var key = report.ResourceId ?? report.RunId.ToString("N");
            if (view is not null && !stale && report.Generation != view.Generation && report.Generation != 0)
            {
                complete = false;
                continue;
            }

            var prior = owners.GetValueOrDefault(key);
            if (report.ResourceId is not null && prior is not null && !stale && prior.RunId != report.RunId &&
                !prior.Historical && (prior.Report is null || prior.Report.Fence >= report.Fence)) continue;
            owners[key] = new(report.NodeId, report.RunId, report.ResourceId, prior?.Feature ?? report.Groups.FirstOrDefault()?.Key.Collector,
                report, false, false);
        }

        var rows = owners.Values.ToArray();
        complete &= !rows.Any(row => row.Unknown);
        var attention = !complete || rows.Any(row => !row.Historical && !row.Unknown && row.Report is { } report &&
            (report.Groups.Any(g => g.State is MetricsHealthState.Stale or MetricsHealthState.Degraded) ||
                report.CollectionEnabled && report.Recordings.Any(r => r.Failure is not null) ||
                report.Writer?.Status.Health is MetricsHealthState.Unavailable or MetricsHealthState.Degraded));
        return new(rows, complete, stale, attention) { Now = now, CacheDuration = cacheDuration };
    }
}

/// <summary>Identifies the reporting process separately from the optional shared resource it observed.</summary>
/// <example><code>var seen = owner.Report?.ReportedAtUtc;</code></example>
public sealed record MetricsHealthOwner(string NodeId, Guid RunId, string ResourceId, string Feature,
    MetricsHealthReport Report, bool Historical, bool Unknown);

/// <summary>Reports selected health and evaluates source observations independently of publication time.</summary>
/// <example><code>var warn = dashboard.NeedsAttention;</code></example>
public sealed record MetricsHealthDashboard(IReadOnlyList<MetricsHealthOwner> Owners, bool Complete, bool Stale, bool NeedsAttention)
{
    /// <summary>Gets the dashboard observation clock shared by the rendered values.</summary>
    /// <example><code>var now = dashboard.Now;</code></example>
    public DateTimeOffset Now { get; init; }

    /// <summary>Gets the delay allowed for this dashboard's query cache.</summary>
    /// <example><code>var delay = dashboard.CacheDuration;</code></example>
    public TimeSpan CacheDuration { get; init; }

    /// <summary>Checks age against the producer schedule. Returns null when the schedule or source time is unknown.</summary>
    /// <example><code>var stale = dashboard.IsStale(runId, null, "runtime", time);</code></example>
    public bool? IsStale(Guid? runId, string resourceId, string group, DateTimeOffset? observedAtUtc)
    {
        var owner = this.Owners.FirstOrDefault(x => resourceId is not null ? x.ResourceId == resourceId : x.ResourceId is null && x.RunId == runId);
        if (owner is not { Historical: false, Unknown: false, Report: { } report }) return null;
        var schedule = report.Groups.FirstOrDefault(x => x.Key.Group == group);
        if (schedule is null || schedule.Interval <= TimeSpan.Zero ||
            schedule.State is MetricsHealthState.Unavailable or MetricsHealthState.Paused or MetricsHealthState.Inactive) return null;
        return MetricsHealthPolicy.IsDisplayedValueStale(observedAtUtc, this.Now, schedule.Interval, report.StaleIntervalMultiplier,
            report.FlushInterval, this.CacheDuration);
    }
}
