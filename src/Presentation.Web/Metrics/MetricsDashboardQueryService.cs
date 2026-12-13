// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web;

using System.Text.Json;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Http;

/// <summary>Builds detached dashboard views exclusively from bounded durable provider queries.</summary>
/// <param name="queries">The provider-backed read service.</param>
/// <example><code>var result = await dashboard.ReadAsync(new("worker_a"), token);</code></example>
public sealed class MetricsDashboardQueryService(IMetricsStorageQueryService queries)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Builds the overview from already selected, weighted durable aggregates.</summary>
    /// <example><code>var overview = MetricsDashboardQueryService.BuildOverview(snapshot);</code></example>
    public static MetricsOverviewSnapshotModel BuildOverview(MetricsSnapshotModel snapshot)
    {
        snapshot ??= new MetricsSnapshotModel();

        var overview = new MetricsOverviewSnapshotModel
        {
            CapturedAtUtc = snapshot.CapturedAtUtc,
            ProcessStartedAtUtc = snapshot.ProcessStartedAtUtc,
            UptimeSeconds = snapshot.UptimeSeconds,
            TopFailures = snapshot.TopFailures ?? [],
            TopThroughput = snapshot.TopThroughput ?? [],
            TopCurrent = snapshot.TopCurrent ?? [],
            LatencyHighlights = snapshot.LatencyHighlights ?? [],
            SummaryCards = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["totalSuccess"] = snapshot.Features.Values.Sum(feature => feature.SuccessTotal),
                ["totalFailure"] = snapshot.Features.Values.Sum(feature => feature.FailureTotal),
                ["featureCount"] = snapshot.Features.Count,
                ["latencySeriesCount"] = snapshot.Features.Values.Sum(feature => feature.Durations.Count)
            }
        };

        if (snapshot.Features.Values.All(feature => feature.CurrentTotal.HasValue))
            overview.SummaryCards["totalCurrent"] = snapshot.Features.Values.Sum(feature => feature.CurrentTotal.GetValueOrDefault());

        foreach (var feature in snapshot.Features.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            overview.Features[feature.Key] = new MetricsOverviewFeatureModel
            {
                Name = string.IsNullOrWhiteSpace(feature.Value.Name) ? feature.Key : feature.Value.Name,
                SuccessTotal = feature.Value.SuccessTotal,
                FailureTotal = feature.Value.FailureTotal,
                CurrentTotal = feature.Value.CurrentTotal,
                TopThroughput = feature.Value.TopThroughput.FirstOrDefault(),
                TopCurrent = feature.Value.TopCurrent.FirstOrDefault(),
                SlowestSeries = feature.Value.LatencyHighlights.FirstOrDefault()
            };
        }

        return overview;
    }

    /// <summary>Reads aggregate contributions and separate per-run runtime values.</summary>
    /// <example><code>var view = await dashboard.ReadAsync(selection, token);</code></example>
    public async Task<Result<MetricsDashboardSnapshot>> ReadAsync(MetricsViewSelection selection, CancellationToken cancellationToken = default)
    {
        var result = await queries.ReadAsync(new(selection, ["app_metrics", "http_metrics", "system_metrics", "storage_usage"]), cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess) return Result<MetricsDashboardSnapshot>.Failure(result);
        var records = result.Value.Checkpoints;
        var resourceMetrics = new List<MetricsStorageRecord>();
        var freshness = new List<MetricsDisplayedValue>();
        var malformed = 0;
        foreach (var record in records.Where(record => record.SourceKey == "storage_usage" && record.MetricName == "usage_source"))
        {
            try
            {
                using var payload = JsonDocument.Parse(record.PayloadJson);
                var root = payload.RootElement;
                var fields = new Dictionary<string, (string Path, string Unit)>
                {
                    ["items"] = ("Totals.ItemCount.Value", "{item}"), ["directories"] = ("Totals.DirectoryCount.Value", "{item}"),
                    ["original_bytes"] = ("Totals.OriginalBytes.Value", "By"), ["stored_bytes"] = ("Totals.StoredBytes.Value", "By"), ["payload_bytes"] = ("Totals.PayloadBytes.Value", "By"),
                    ["compression_ratio"] = ("Totals.CompressionRatio", ""), ["physical_data_bytes"] = ("PhysicalSize.DataBytes", "By"),
                    ["physical_dimensions_bytes"] = ("PhysicalSize.DimensionsBytes", "By"), ["physical_directories_bytes"] = ("PhysicalSize.DirectoriesBytes", "By"), ["physical_total_bytes"] = ("PhysicalSize.TotalBytes", "By")
                };

                foreach (var field in fields)
                {
                    var value = root; var found = true;
                    foreach (var key in field.Value.Path.Split('.')) { if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(key, out value)) { found = false; break; } }

                    if (!found || value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) || !double.IsFinite(number)) continue;
                    var name = "bdk_" + record.Feature + "_usage_" + field.Key;
                    freshness.Add(new(record.RunId, record.ResourceId, name, "usage", UsageObservation(root, field.Value.Path)));
                    resourceMetrics.Add(record with { SourceKey = "app_metrics", MetricName = name, PayloadJson = JsonSerializer.Serialize(new { Name = name, Kind = 3, Unit = field.Value.Unit, Count = 0, Sum = number, Max = 0 }) });
                }
            }
            catch (JsonException) { malformed++; }
        }

        var app = MetricsSnapshotService.Project(records.Concat(resourceMetrics).ToArray(), out var malformedApp);
        malformed += malformedApp;
        var http = new AspNetMetricsSnapshotModel();
        var runtimes = new List<MetricsRunRuntime>();
        var routes = new Dictionary<(string Method, string Route), AspNetRouteMetricsModel>();
        var requests = new List<MetricsRunRequests>();
        foreach (var record in records)
        {
            try
            {
                if (record.SourceKey == "system_metrics" && record.MetricName == "runtime_snapshot")
                {
                    var value = JsonSerializer.Deserialize<DotNetMetricsSnapshotModel>(record.PayloadJson, Json);
                    if (value is not null) runtimes.Add(new(record.NodeId, record.RunId, value));
                }
                else if (record.SourceKey == "http_metrics" && record.ScopeKind != MetricsStorageScopeKind.Route)
                {
                    using var payload = JsonDocument.Parse(record.PayloadJson);
                    var value = payload.RootElement.GetProperty("Snapshot").Deserialize<AspNetMetricsSnapshotModel>(Json);
                    if (value is null) continue;
                    requests.Add(new(record.NodeId, record.RunId, value.ActiveRequests, value.MaxObservedConcurrentRequests, value.CapturedAtUtc, value.RequestsPerMinute));
                    http.TotalRequests += value.TotalRequests; http.FailedRequests += value.FailedRequests; http.TotalLatencyMs += value.TotalLatencyMs;
                    http.Status1xx += value.Status1xx; http.Status2xx += value.Status2xx; http.Status3xx += value.Status3xx; http.Status4xx += value.Status4xx; http.Status5xx += value.Status5xx;
                    http.MeasurementSeconds += value.MeasurementSeconds;
                    if (value.LastRequestAtUtc is { } at && (http.LastRequestAtUtc is null || at > http.LastRequestAtUtc)) http.LastRequestAtUtc = at;
                    if (value.CapturedAtUtc > http.CapturedAtUtc) http.CapturedAtUtc = value.CapturedAtUtc;
                }
                else if (record.SourceKey == "http_metrics")
                {
                    var value = JsonSerializer.Deserialize<AspNetRouteMetricsModel>(record.PayloadJson, Json);
                    if (value is null) continue;
                    if (!routes.TryGetValue((value.Method, value.Route), out var route)) routes[(value.Method, value.Route)] = route = new() { Method = value.Method, Route = value.Route };

                    route.RequestCount += value.RequestCount; route.FailureCount += value.FailureCount; route.TotalLatencyMs += value.TotalLatencyMs;
                    route.Status1xx += value.Status1xx; route.Status2xx += value.Status2xx; route.Status3xx += value.Status3xx; route.Status4xx += value.Status4xx; route.Status5xx += value.Status5xx;
                    if (value.LastRequestAtUtc is { } at && (route.LastRequestAtUtc is null || at > route.LastRequestAtUtc)) route.LastRequestAtUtc = at;
                }
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException) { malformed++; }
        }

        var completed = http.Status1xx + http.Status2xx + http.Status3xx + http.Status4xx + http.Status5xx;
        http.AverageLatencyMs = completed > 0 ? (double)http.TotalLatencyMs / completed : 0;
        http.FailureRatePercent = completed > 0 ? 100d * http.FailedRequests / completed : 0;
        http.RequestsPerMinute = http.MeasurementSeconds > 0 ? 60d * completed / http.MeasurementSeconds : 0;
        if (requests.Count == 1) { http.ActiveRequests = requests[0].Active; http.MaxObservedConcurrentRequests = requests[0].Maximum; }

        foreach (var route in routes.Values)
        {
            route.AverageLatencyMs = route.RequestCount > 0 ? (double)route.TotalLatencyMs / route.RequestCount : 0;
            route.FailureRatePercent = route.RequestCount > 0 ? 100d * route.FailureCount / route.RequestCount : 0;
        }

        http.TrackedRouteCount = routes.Count;
        var totals = new MetricsHttpTotals(http.TotalRequests, http.FailedRequests, http.TotalLatencyMs, completed > 0 ? (double)http.TotalLatencyMs / completed : null,
            completed > 0 ? 100d * http.FailedRequests / completed : null, http.Status1xx, http.Status2xx, http.Status3xx, http.Status4xx, http.Status5xx, routes.Count, http.LastRequestAtUtc, http.CapturedAtUtc);
        freshness.AddRange(runtimes.Select(run => new MetricsDisplayedValue(run.RunId, null, "runtime_snapshot", "runtime",
            run.Snapshot.CapturedAtUtc == default ? null : run.Snapshot.CapturedAtUtc)));
        freshness.AddRange(requests.Select(run => new MetricsDisplayedValue(run.RunId, null, "http_snapshot", "http",
            run.ObservedAt == default ? null : run.ObservedAt)));
        return Result<MetricsDashboardSnapshot>.Success(new(app, totals, new() { Routes = routes.Values.OrderByDescending(route => route.RequestCount).ToList(), TrackedRouteCount = routes.Count, CapturedAtUtc = http.CapturedAtUtc }, runtimes, requests, malformed > 0 ? result.Value with { Complete = false, Status = "partial" } : result.Value)
        {
            Freshness = freshness.ToArray()
        });
    }

    private static DateTimeOffset? UsageObservation(JsonElement root, string path)
    {
        static DateTimeOffset? Time(JsonElement item, string field) =>
            item.ValueKind == JsonValueKind.Object && item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String &&
            value.TryGetDateTimeOffset(out var time) && time != default ? time : null;

        var parts = path.Split('.');
        var parent = root.GetProperty(parts[0]);
        if (parts[0] == "Totals")
        {
            if (parts[1] != "CompressionRatio") return Time(parent.GetProperty(parts[1]), "CapturedAt");
            var original = parent.TryGetProperty("OriginalBytes", out var originalBytes) ? Time(originalBytes, "CapturedAt") : null;
            var stored = parent.TryGetProperty("StoredBytes", out var storedBytes) ? Time(storedBytes, "CapturedAt") : null;
            return original == stored ? original : null;
        }

        var data = Time(parent, "DataCapturedAt");
        var dimensions = Time(parent, "DimensionsCapturedAt");
        var directories = Time(parent, "DirectoriesCapturedAt");
        if (data is null && dimensions is null && directories is null) return Time(parent, "CapturedAt");
        return parts[1] switch
        {
            "DataBytes" => data,
            "DimensionsBytes" => dimensions,
            "DirectoriesBytes" => directories,
            _ => Time(parent, "CapturedAt")
        };
    }

    /// <summary>Returns independent field axes so a retained peak in one metric cannot invent a value in another.</summary>
    /// <example><code>var result = await dashboard.ReadWindowAsync(selection, "system_metrics", token);</code></example>
    public async Task<Result<object>> ReadWindowAsync(DashboardIncidentSelection selection, string source, CancellationToken cancellationToken = default)
    {
        var request = new MetricsStorageReadQuery(selection.Owner, [source], [source])
        {
            Window = new(selection.Range.From, selection.Range.To)
        };
        var result = await queries.ReadAsync(request, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess) return Result<object>.Failure(result);

        var data = result.Value;
        var traces = MetricsHistorySeries.MergeSlices(data, MetricsHistoryField.Chart, out var partial);
        var owners = data.Checkpoints.DistinctBy(r => r.StreamKey).ToDictionary(r => r.StreamKey);
        var series = traces.GroupBy(t => t.Stream).Select(group => new
        {
            nodeId = owners[group.Key].NodeId,
            fields = group.ToDictionary(t => t.Name, t => t.Points.Select(p => new double?[] { p.At, p.Value }).ToArray()),
            samples = Array.Empty<object>()
        }).ToArray();
        var complete = data.Complete && data.HistoryComplete && !partial;
        var coverage = data.Coverage.WithStatus(partial, false);
        return Result<object>.Success(new
        {
            enabled = owners.Count > 0, observed = series.Length > 0, bucketSeconds = coverage.ResolutionSeconds,
            samples = Array.Empty<object>(), ownerSeries = series, complete, stale = data.Stale, coverage,
            sourceStatus = data.Stale ? "Stale measurements" : !complete ? "Partial history" : series.Length == 0 ? "No samples" : null
        });
    }

    /// <summary>Reads actual one-second points as separate owner/epoch traces with gaps.</summary>
    /// <example><code>var charts = await dashboard.ReadHistoryAsync(selection, "system_metrics", token);</code></example>
    public async Task<Result<object>> ReadHistoryAsync(MetricsViewSelection selection, string source, CancellationToken cancellationToken = default)
    {
        var result = await queries.ReadAsync(new(selection, [source], [source]), cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess) return Result<object>.Failure(result);
        var malformed = 0;
        var series = result.Value.History.GroupBy(record => (record.OwnerKey, record.NodeId, record.RunId, record.StreamKey)).Select(group =>
        {
            var points = new List<Dictionary<string, object>>();
            foreach (var record in group.OrderBy(record => record.ObservedAt))
            {
                try
                {
                    var payload = JsonSerializer.Deserialize<JsonElement>(record.PayloadJson);
                    var point = payload.EnumerateObject().ToDictionary(property => char.ToLowerInvariant(property.Name[0]) + property.Name[1..], property => (object)property.Value);
                    point["at"] = DateTimeOffset.FromUnixTimeMilliseconds(record.ObservedAt); point["collectionVersion"] = record.CollectionVersion;
                    points.Add(point);
                }
                catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException) { malformed++; }
            }

            return new { nodeId = group.Key.NodeId, label = group.Key.NodeId + "/" + group.Key.RunId.ToString("N"), samples = MetricsStorageHistory.WithGaps(points) };
        }).ToArray();
        return Result<object>.Success(new { enabled = result.Value.Checkpoints.Count > 0, observed = series.Any(owner => owner.samples.Length > 0), sourceStatus = malformed > 0 ? "Partial history" : result.Value.Checkpoints.Count == 0 ? "Measurements unavailable" : result.Value.Status == "ready" ? null : result.Value.Status, bucketSeconds = 1,
            samples = series.Length == 1 ? series[0].samples : [], ownerSeries = series, complete = result.Value.Complete && result.Value.HistoryComplete && malformed == 0, stale = result.Value.Stale });
    }
}

/// <summary>Contains selected durable aggregates and separate non-additive process values.</summary>
/// <param name="App">Additive counters and weighted histograms.</param>
/// <param name="Http">Combined completed HTTP totals.</param>
/// <param name="Routes">Combined route totals.</param>
/// <param name="Runtimes">Independent runtime snapshots.</param>
/// <param name="Requests">Independent active-request observations.</param>
/// <param name="Coverage">Durable freshness and coverage.</param>
/// <example><code>foreach (var runtime in view.Runtimes) Show(runtime);</code></example>
public sealed record MetricsDashboardSnapshot(MetricsSnapshotModel App, MetricsHttpTotals Http, AspNetRouteMetricsSnapshotModel Routes,
    IReadOnlyList<MetricsRunRuntime> Runtimes, IReadOnlyList<MetricsRunRequests> Requests, MetricsStorageReadResult Coverage)
{
    /// <summary>Gets each source timestamp before aggregate projection and delivery.</summary>
    /// <example><code>var samples = view.Freshness;</code></example>
    public IReadOnlyList<MetricsDisplayedValue> Freshness { get; init; } = [];
}

/// <summary>Identifies the producer, schedule, and original observation of a displayed measurement.</summary>
/// <example><code>var observation = value.ObservedAtUtc;</code></example>
public sealed record MetricsDisplayedValue(Guid RunId, string ResourceId, string Name, string Group, DateTimeOffset? ObservedAtUtc);

/// <summary>Preserves the producer of a non-additive runtime observation.</summary>
/// <param name="NodeId">The logical node.</param>
/// <param name="RunId">The full process run.</param>
/// <param name="Snapshot">The original runtime sample.</param>
/// <example><code>var cpu = runtime.Snapshot.CpuUsagePercent;</code></example>
public sealed record MetricsRunRuntime(string NodeId, Guid RunId, DotNetMetricsSnapshotModel Snapshot);

/// <summary>Preserves current request concurrency per run.</summary>
/// <param name="NodeId">The logical node.</param>
/// <param name="RunId">The process run.</param>
/// <param name="Active">The last observed active count.</param>
/// <param name="Maximum">The run maximum.</param>
/// <param name="ObservedAt">The actual measurement time.</param>
/// <param name="RequestsPerMinute">The rate within this run's own measured time.</param>
/// <example><code>var active = requests.Active;</code></example>
public sealed record MetricsRunRequests(string NodeId, Guid RunId, long Active, long Maximum, DateTimeOffset ObservedAt, double RequestsPerMinute = 0);

/// <summary>Validates and pins node/run selection independently of the serving process.</summary>
/// <example><code>var selection = MetricsDashboardSelection.Resolve(context, identities);</code></example>
public static class MetricsDashboardSelection
{
    /// <summary>Resolves the current logical node only when an explicit selection is absent.</summary>
    /// <example><code>var selection = MetricsDashboardSelection.Resolve(context, identities);</code></example>
    public static MetricsViewSelection Resolve(HttpContext context, INodeIdentityProvider identities)
    {
        var node = context.Request.Query["nodeId"].FirstOrDefault();
        var run = context.Request.Query["runId"].FirstOrDefault();
        var all = context.Request.Query["allNodes"].FirstOrDefault();
        if (context.Request.Query["nodeId"].Count > 1 || context.Request.Query["runId"].Count > 1 || context.Request.Query["allNodes"].Count > 1
            || all is not null && all != "true" || run is not null && !Guid.TryParseExact(run, "N", out _)) throw new ArgumentException("Invalid metrics selection.");
        var selection = new MetricsViewSelection(all == "true" ? node : node ?? identities.GetCurrent().NodeId, run is null ? null : Guid.ParseExact(run, "N"), all == "true");
        selection.Validate(); return selection;
    }

    /// <summary>Validates incident owners without silently guessing the node of an explicit run.</summary>
    /// <example><code>if (!MetricsDashboardSelection.TryResolve(context, identity, out var owner)) return Results.BadRequest();</code></example>
    public static bool TryResolve(HttpContext context, INodeIdentityProvider identities, out MetricsViewSelection selection)
    {
        selection = null;
        if (context.Request.Query.ContainsKey("runId") && !context.Request.Query.ContainsKey("nodeId")) return false;
        try
        {
            selection = Resolve(context, identities);
            return true;
        }
        catch (ArgumentException) { return false; }
    }

    /// <summary>Builds an explicit query string for links, tabs and refresh requests.</summary>
    /// <example><code>var query = MetricsDashboardSelection.Query(selection);</code></example>
    public static string Query(MetricsViewSelection selection) => selection.AllNodes ? "allNodes=true" : "nodeId=" + Uri.EscapeDataString(selection.NodeId) + (selection.RunId is { } run ? "&runId=" + run.ToString("N") : string.Empty);
}

/// <summary>Contains additive HTTP totals and weighted means without non-additive process values.</summary>
/// <param name="TotalRequests">The selected started requests.</param>
/// <param name="FailedRequests">The selected failed requests.</param>
/// <param name="TotalLatencyMs">The sum of completed request durations.</param>
/// <param name="AverageLatencyMs">The weighted completed mean, or unavailable without completions.</param>
/// <param name="FailureRatePercent">The completed failure percentage, or unavailable.</param>
/// <param name="Status1xx">Informational responses.</param>
/// <param name="Status2xx">Successful responses.</param>
/// <param name="Status3xx">Redirect responses.</param>
/// <param name="Status4xx">Client-error responses.</param>
/// <param name="Status5xx">Server-error responses.</param>
/// <param name="TrackedRouteCount">Distinct routes in the admitted view.</param>
/// <param name="LastRequestAtUtc">The latest selected completion.</param>
/// <param name="CapturedAtUtc">The latest actual observation time.</param>
/// <example><code>var mean = totals.AverageLatencyMs;</code></example>
public sealed record MetricsHttpTotals(long TotalRequests = 0, long FailedRequests = 0, long TotalLatencyMs = 0, double? AverageLatencyMs = null,
    double? FailureRatePercent = null, long Status1xx = 0, long Status2xx = 0, long Status3xx = 0, long Status4xx = 0, long Status5xx = 0,
    long TrackedRouteCount = 0, DateTimeOffset? LastRequestAtUtc = null, DateTimeOffset? CapturedAtUtc = null);
