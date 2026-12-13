// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web;

using BridgingIT.DevKit.Common;
using static BridgingIT.DevKit.Common.DatabaseMetricCatalog;

/// <summary>Reads the shared database catalog and projects one resource and its related engine from durable observations.</summary>
/// <example><code>var view = await dashboard.ReadSelectionAsync(resourceId, token);</code></example>
public sealed class DatabaseMetricsDashboardQueryService(IMetricsStorageQueryService queries, MetricsResourceCoordinator resources,
    IMetricsControl control, MetricsStorageOptions options)
{
    /// <summary>Returns a single discovery page with validated public labels and opaque identifiers.</summary>
    /// <example><code>var page = await dashboard.ReadCatalogAsync(cursor, token);</code></example>
    public async Task<Result<DatabaseMetricsCatalogPage>> ReadCatalogAsync(string cursor = null, CancellationToken cancellationToken = default)
    {
        var result = await queries.ReadResourcesAsync(SourceKey, Feature, cursor, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess) return Result<DatabaseMetricsCatalogPage>.Failure(result);

        var page = result.Value;
        var choices = new List<DatabaseMetricsChoice>();
        foreach (var item in page.Resources)
        {
            if (item.Checkpoint is { Kind: MetricsStorageRecordKind.Checkpoint, PayloadVersion: 1 } checkpoint
                && checkpoint.Generation == page.Generation && DatabaseMetricsSnapshot.TryRead(checkpoint, out var sample))
            {
                choices.Add(new(sample.Descriptor, page.Stale ? null : item.Active));
            }
        }

        var sorted = Sort(choices);
        return Result<DatabaseMetricsCatalogPage>.Success(new(sorted, page.Cursor, page.HasMore,
            page.Complete && sorted.Length == page.Resources.Count, page.Stale, page.Generation, page.Capabilities));
    }

    /// <summary>Reads only the selected shared histories. An explicit missing ID never selects another resource.</summary>
    /// <example><code>var initial = await dashboard.ReadSelectionAsync(cancellationToken: token);</code></example>
    public async Task<DatabaseMetricsSelection> ReadSelectionAsync(string resourceId = null, CancellationToken cancellationToken = default, MetricsHistoryWindow window = null)
    {
        if (resourceId is not null && !MetricsStorageIdentity.IsKey(resourceId)) return new(null, null, [], "invalid");

        var catalog = await this.ReadCatalogAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!catalog.IsSuccess) return new(null, resourceId, [], FailureState(catalog.Messages));

        var page = catalog.Value;
        if (resourceId is null && page.HasMore && !page.Stale && !page.Resources.Any(IsActiveDatabase))
            page = await this.FindInitialDatabaseAsync(page, cancellationToken).ConfigureAwait(false);

        var selected = resourceId is null
            ? page.Resources.OrderByDescending(item => item.Active == true).ThenByDescending(item => item.Descriptor.Scope == "database").FirstOrDefault()
            : page.Resources.FirstOrDefault(item => item.Descriptor.ResourceId == resourceId);
        resourceId ??= selected?.Descriptor.ResourceId;
        if (resourceId is null) return new(page, null, [], "empty");

        var descriptor = selected?.Descriptor;
        if (descriptor is null)
        {
            // A pinned resource can be outside the first discovery page. Seek it without walking unrelated pages.
            var exact = await this.ReadExactAsync([resourceId], false, cancellationToken).ConfigureAwait(false);
            if (!exact.IsSuccess) return new(page, resourceId, [], FailureState(exact.Messages));
            if (exact.Value.Generation != page.Generation) return new(page, resourceId, [], "unavailable");
            descriptor = Checkpoint(exact.Value, resourceId)?.Descriptor;
            if (descriptor is null) return new(page, resourceId, [], exact.Value.Complete ? "missing" : "partial");

            page = page with { Stale = page.Stale || exact.Value.Stale };
        }

        var ids = Targets(descriptor);
        var read = await this.ReadExactAsync(ids.Take(options.QueryMaxSeries).ToArray(), true, cancellationToken, window).ConfigureAwait(false);
        if (!read.IsSuccess) return new(page, resourceId, [], FailureState(read.Messages));

        var data = read.Value;
        if (data.Generation != page.Generation) return new(page, resourceId, [], "unavailable");
        var partial = !page.Complete || !data.Complete || !data.HistoryComplete || ids.Length > options.QueryMaxSeries;
        var stale = page.Stale || data.Stale;
        IReadOnlyList<MetricsHistorySeries> traces = [];
        if (window != null)
        {
            traces = MetricsHistorySeries.MergeSlices(data, MetricsHistoryField.Database, out var invalid);
            partial |= invalid;
        }

        var choices = page.Resources.ToList();
        var scopes = new List<DatabaseMetricsScope>();
        foreach (var id in ids)
        {
            var current = Checkpoint(data, id);
            if (current is null || !Related(descriptor, current.Descriptor))
            {
                if (data.Checkpoints.Any(item => item.ResourceId == id)) partial = true;
                if (id == resourceId) break;
                continue;
            }

            var choice = choices.FirstOrDefault(item => item.Descriptor.ResourceId == id);
            var active = stale ? null : choice?.Active;
            if (choice is null && !stale && control.IsCollectionEnabled && control.IsStorageEnabled)
            {
                var eligibility = await resources.CanRequestAsync(Feature, id, cancellationToken).ConfigureAwait(false);
                if (eligibility.IsSuccess) active = eligibility.Value;
                else partial = true;
            }

            if (choice is not null) choices.Remove(choice);
            choices.Add(new(current.Descriptor, active));
            var malformed = false;
            var charts = window == null
                ? BuildSeries(current.Descriptor, data.History.Where(item => item.ResourceId == id), out malformed)
                : BuildWindowSeries(current.Descriptor, data, traces);
            partial |= malformed;
            scopes.Add(new(current, active, charts));
        }

        page = page with { Resources = Sort(choices), Stale = stale, Complete = !partial };
        var state = scopes.Count == 0 ? partial ? "partial" : "missing" : "ready";
        return new(page, resourceId, scopes, state, scopes.FirstOrDefault()?.Active == true && control.IsCollectionEnabled && control.IsStorageEnabled)
        {
            Coverage = data.Coverage?.WithStatus(partial && data.Coverage.Coverage != "partial", stale && !data.Stale)
        };
    }

    /// <summary>Queues a marker for the active selection and any eligible related instance without opening a monitored connection.</summary>
    /// <example><code>var receipt = await dashboard.RequestCollectionAsync(resourceId, token);</code></example>
    public async Task<Result<MetricsResourceCollectionReceipt>> RequestCollectionAsync(string resourceId, CancellationToken cancellationToken = default)
    {
        if (!MetricsStorageIdentity.IsKey(resourceId)) return Result<MetricsResourceCollectionReceipt>.Failure("invalid-resource-selection");
        if (!control.IsCollectionEnabled || !control.IsStorageEnabled) return Result<MetricsResourceCollectionReceipt>.Failure("metrics-storage-paused");

        var result = await this.ReadExactAsync([resourceId], false, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess || result.Value.Stale || !result.Value.Complete) return Result<MetricsResourceCollectionReceipt>.Failure("metrics-storage-unavailable");

        var selected = Checkpoint(result.Value, resourceId);
        if (selected is null) return Result<MetricsResourceCollectionReceipt>.Failure("unknown-resource");
        var active = await resources.CanRequestAsync(Feature, resourceId, cancellationToken).ConfigureAwait(false);
        if (!active.IsSuccess) return Result<MetricsResourceCollectionReceipt>.Failure(active);
        if (!active.Value) return Result<MetricsResourceCollectionReceipt>.Failure("no-eligible-resource");

        var ids = Targets(selected.Descriptor);
        if (ids.Length > 1 && options.QueryMaxSeries > 1)
        {
            var parent = await this.ReadExactAsync([ids[1]], false, cancellationToken).ConfigureAwait(false);
            if (!parent.IsSuccess || parent.Value.Stale || parent.Value.Generation != result.Value.Generation || !parent.Value.Complete)
                return Result<MetricsResourceCollectionReceipt>.Failure("metrics-storage-unavailable");

            if (Checkpoint(parent.Value, ids[1]) is not { } instance || !Related(selected.Descriptor, instance.Descriptor))
                ids = [resourceId];
        }

        return await resources.RequestCollectionAsync(Feature, ids.Take(options.QueryMaxSeries).ToArray(), result.Value.Generation, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists current and historical dashboard fields. The CPU time counter remains available to exporters.</summary>
    /// <example><code>var fields = DatabaseMetricsDashboardQueryService.DisplayFields(descriptor);</code></example>
    public static IEnumerable<DatabaseMetricDefinition> DisplayFields(DatabaseMetricsDescriptor descriptor) =>
        GetDefinitions(descriptor.Provider, descriptor.Scope).Where(field => field.Name != "cpu_time_ms");

    private static IReadOnlyList<DatabaseMetricsChart> BuildWindowSeries(DatabaseMetricsDescriptor descriptor, MetricsStorageReadResult data,
        IReadOnlyList<MetricsHistorySeries> history)
    {
        var stream = data.Checkpoints.First(r => r.ResourceId == descriptor.ResourceId).StreamKey;
        var traces = history.Where(s => s.Stream == stream).ToDictionary(s => s.Name);
        var series = DisplayFields(descriptor).Where(f => traces.ContainsKey(f.Name))
            .Select(f => new DatabaseMetricSeries(f, traces[f.Name].Points.Select(p =>
                new DatabaseMetricPoint(DateTimeOffset.FromUnixTimeMilliseconds(p.At), p.Value)).ToArray()));
        return GroupCharts(descriptor, series);
    }

    /// <summary>Projects sparse attempted groups into separate chart units with explicit gaps at failures and collection boundaries.</summary>
    /// <example><code>var charts = DatabaseMetricsDashboardQueryService.BuildSeries(descriptor, history, out var partial);</code></example>
    public static IReadOnlyList<DatabaseMetricsChart> BuildSeries(DatabaseMetricsDescriptor descriptor,
        IEnumerable<MetricsStorageRecord> history, out bool malformed)
    {
        malformed = false;
        var samples = new List<(MetricsStorageRecord Record, DatabaseMetricsSnapshot Sample)>();
        foreach (var row in history.Where(row => row.ResourceId == descriptor.ResourceId).OrderBy(row => row.ObservedAt).ThenBy(row => row.CaptureSequence))
        {
            if (row.Kind == MetricsStorageRecordKind.History && row.PayloadVersion == 1
                && DatabaseMetricsSnapshot.TryRead(row, out var sample) && Related(descriptor, sample.Descriptor))
                samples.Add((row, sample));
            else malformed = true;
        }

        var series = new List<DatabaseMetricSeries>();
        foreach (var field in DisplayFields(descriptor))
        {
            var points = new List<DatabaseMetricPoint>();
            MetricsStorageRecord previous = null;
            foreach (var (row, sample) in samples)
            {
                if (field.IsSize ? !sample.Sizes : !sample.Rates) continue;
                var value = sample.Values.FirstOrDefault(item => item.Name == field.Name);
                var number = value?.State == "available" ? value.Value : null;
                var at = (number.HasValue ? value.ObservedAtUtc : sample.AttemptedAtUtc).ToUniversalTime();
                var interval = field.IsSize ? sample.Descriptor.SizeInterval : sample.Descriptor.CollectionInterval;
                if (previous is not null && number.HasValue && points[^1].Value.HasValue
                    && (row.CollectedByRunId != previous.CollectedByRunId || row.ResourceLeaseFence != previous.ResourceLeaseFence
                        || row.CollectionVersion != previous.CollectionVersion || (at - points[^1].At).TotalMilliseconds > interval.TotalMilliseconds * 1.5))
                {
                    points.Add(new(points[^1].At + (at - points[^1].At) / 2, null));
                }

                points.Add(new(at, number));
                previous = row;
            }

            if (points.Count > 0) series.Add(new(field, points));
        }

        return GroupCharts(descriptor, series);
    }

    private static IReadOnlyList<DatabaseMetricsChart> GroupCharts(DatabaseMetricsDescriptor descriptor, IEnumerable<DatabaseMetricSeries> series)
    {
        return series.GroupBy(item => (Title: ChartTitle(item.Field), item.Field.Unit))
            .OrderBy(item => item.Key.Title switch { "I/O throughput" => 0, "Mean I/O latency" => 1, _ => 2 })
            .Select(group => new DatabaseMetricsChart(descriptor.Scope, group.Key.Title, UnitLabel(group.Key.Unit), group.ToArray())).ToArray();
    }

    /// <summary>Provides readable axis and table labels for catalog units.</summary>
    /// <example><code>var label = DatabaseMetricsDashboardQueryService.UnitLabel("By/s");</code></example>
    public static string UnitLabel(string unit) => unit switch
    {
        "By" => "bytes", "By/s" => "bytes/s", "{operation}/s" => "ops/s", "{block}/s" => "blocks/s", "{core}" => "cores", _ => unit
    };

    private static string ChartTitle(DatabaseMetricDefinition field) => field.Unit switch
    {
        "By/s" => "I/O throughput",
        "{operation}/s" => "I/O operations",
        "{block}/s" => "Buffer activity",
        "%" => "CPU utilization",
        "{core}" => "CPU cores used",
        "ms" when field.Name.StartsWith("block_", StringComparison.Ordinal) => "I/O time per interval",
        "ms" => "Mean I/O latency",
        "By" when field.Name.StartsWith("log_", StringComparison.Ordinal) => "Log space",
        "By" when field.Name.StartsWith("data_", StringComparison.Ordinal) => "Data space",
        "By" when field.Name.StartsWith("page_", StringComparison.Ordinal) => "Database pages",
        _ => "Database size"
    };

    private static DatabaseMetricsChoice[] Sort(IEnumerable<DatabaseMetricsChoice> choices) =>
        choices.DistinctBy(item => item.Descriptor.ResourceId)
            .OrderBy(item => item.Descriptor.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Descriptor.ResourceId, StringComparer.Ordinal).ToArray();

    private static bool IsActiveDatabase(DatabaseMetricsChoice item) => item.Active == true && item.Descriptor.Scope == "database";

    // Only the first unpinned request may need to look past inactive entries or instances.
    private async Task<DatabaseMetricsCatalogPage> FindInitialDatabaseAsync(DatabaseMetricsCatalogPage page, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.CommandTimeout);
        var choices = page.Resources.ToList();
        try
        {
            for (var index = 1; index < options.QueryMaxPages && page.HasMore && page.Cursor is not null; index++)
            {
                var result = await this.ReadCatalogAsync(page.Cursor, timeout.Token).ConfigureAwait(false);
                if (!result.IsSuccess || result.Value.Generation != page.Generation || result.Value.Stale || result.Value.Cursor == page.Cursor)
                {
                    page = page with { Complete = false };
                    break;
                }

                page = result.Value with { Complete = page.Complete && result.Value.Complete };
                choices.AddRange(page.Resources);
                if (page.Resources.Any(IsActiveDatabase)) break;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            page = page with { Complete = false };
        }

        return page with { Resources = Sort(choices) };
    }

    private static string[] Targets(DatabaseMetricsDescriptor descriptor) =>
        descriptor.Scope == "database" && descriptor.Provider != "sqlite"
            ? [descriptor.ResourceId, descriptor.ParentId] : [descriptor.ResourceId];

    private static bool Related(DatabaseMetricsDescriptor selected, DatabaseMetricsDescriptor other) =>
        selected.Provider == other.Provider && (selected.ResourceId == other.ResourceId
            ? selected.Scope == other.Scope && selected.ParentId == other.ParentId
            : selected.Scope == "database" && selected.Provider != "sqlite" && other.Scope == "instance" && selected.ParentId == other.ResourceId);

    private static DatabaseMetricsSnapshot Checkpoint(MetricsStorageReadResult data, string id)
    {
        var row = data.Checkpoints.FirstOrDefault(item => item.ResourceId == id && item.Generation == data.Generation
            && item.Kind == MetricsStorageRecordKind.Checkpoint && item.PayloadVersion == 1);
        return DatabaseMetricsSnapshot.TryRead(row, out var sample) ? sample : null;
    }

    private static string FailureState(IReadOnlyList<string> messages) => messages.FirstOrDefault() switch
    {
        "metrics-storage-paused" => "paused",
        "metrics-storage-pending" => "pending",
        _ => "unavailable"
    };

    private Task<Result<MetricsStorageReadResult>> ReadExactAsync(string[] ids, bool history, CancellationToken cancellationToken, MetricsHistoryWindow window = null) =>
        queries.ReadAsync(new(new(AllNodes: true), [SourceKey], history ? [SourceKey] : null, ResourceIds: ids) { Window = window }, cancellationToken);
}

/// <summary>Identifies a selectable shared resource. Unknown activity means the lease could not be verified.</summary>
/// <example><code>var group = choice.Group;</code></example>
public sealed record DatabaseMetricsChoice(DatabaseMetricsDescriptor Descriptor, bool? Active)
{
    /// <summary>Gets the selector heading, grouping SQLite files by opaque host key.</summary>
    /// <example><code>var group = choice.Group;</code></example>
    public string Group => this.Descriptor.Provider switch
    {
        "sqlite" => "SQLite · host " + this.Descriptor.ParentId[..12],
        "sqlserver" => "SQL Server · " + this.Descriptor.Scope,
        _ => "PostgreSQL · " + this.Descriptor.Scope
    };

    /// <summary>Gets a stable public label that distinguishes matching names on different pages.</summary>
    /// <example><code>var label = choice.Label;</code></example>
    public string Label => this.Descriptor.DisplayName
        + (this.Descriptor.DisplayName.EndsWith(this.Descriptor.ResourceId[..12], StringComparison.Ordinal) ? "" : " · " + this.Descriptor.ResourceId[..12])
        + (this.Active == false ? " (inactive)" : "");
}

/// <summary>Contains one resource selector page and the coverage reported by the provider.</summary>
/// <example><code>var next = catalog.Cursor;</code></example>
public sealed record DatabaseMetricsCatalogPage(IReadOnlyList<DatabaseMetricsChoice> Resources, string Cursor, bool HasMore,
    bool Complete, bool Stale, long Generation, MetricsStorageCapabilities Capabilities);

/// <summary>Combines the active selection with its independent scopes and action eligibility.</summary>
/// <example><code>var eligible = selection.CanCollect;</code></example>
public sealed record DatabaseMetricsSelection(DatabaseMetricsCatalogPage Catalog, string ResourceId,
    IReadOnlyList<DatabaseMetricsScope> Scopes, string Status, bool CanCollect = false)
{
    /// <summary>Gets the exact interval used for database and related instance history.</summary>
    /// <example><code>var interval = selected.Coverage;</code></example>
    public MetricsHistoryCoverage Coverage { get; init; }

    /// <summary>Matches each retained database and instance value to its schedule without changing action eligibility.</summary>
    /// <example><code>var visible = selection.WithHealth(health);</code></example>
    public DatabaseMetricsSelection WithHealth(MetricsHealthDashboard health)
    {
        return this with { Scopes = this.Scopes.Select(Annotate).ToArray() };

        DatabaseMetricsScope Annotate(DatabaseMetricsScope scope)
        {
            var descriptor = scope.Current.Descriptor;
            var owner = health.Owners.FirstOrDefault(x => x.ResourceId == descriptor.ResourceId);
            if (owner is not { Unknown: false, Historical: false, Report: { } report }
                || this.Catalog is { } catalog && report.Generation != catalog.Generation)
                return scope;

            var groups = report.Groups.Where(g => g.Key.ResourceId == descriptor.ResourceId && g.Key.Collector == descriptor.Scope).ToArray();
            var freshness = new Dictionary<string, bool?>(StringComparer.Ordinal);
            foreach (var value in scope.Current.Values)
            {
                if (value.State != "available" || !DatabaseMetricCatalog.TryResolve(descriptor.Provider, descriptor.Scope, value.Name, out var field)) continue;
                freshness[value.Name] = health.IsStale(null, descriptor.ResourceId, field.IsSize ? "sizes" : "rates", value.ObservedAtUtc);
            }

            return scope with { Groups = groups, Freshness = freshness };
        }
    }
}

/// <summary>Separates the current checkpoint from its original history.</summary>
/// <example><code>var values = scope.Current.Values;</code></example>
public sealed record DatabaseMetricsScope(DatabaseMetricsSnapshot Current, bool? Active, IReadOnlyList<DatabaseMetricsChart> Charts)
{
    /// <summary>Gets the matching scheduled groups, independent of collection request eligibility.</summary>
    /// <example><code>var sizes = scope.Groups.FirstOrDefault(group => group.Key.Group == "sizes");</code></example>
    public IReadOnlyList<MetricsGroupHealth> Groups { get; init; } = [];

    /// <summary>Gets whether each available reading is stale, with null for unknown age.</summary>
    /// <example><code>var stale = scope.Freshness.GetValueOrDefault("read_latency_ms");</code></example>
    public IReadOnlyDictionary<string, bool?> Freshness { get; init; } = new Dictionary<string, bool?>();
}

/// <summary>Groups related series that share a single unit within a resource scope.</summary>
/// <example><code>var title = chart.Title;</code></example>
public sealed record DatabaseMetricsChart(string Scope, string Title, string Unit, IReadOnlyList<DatabaseMetricSeries> Series);

/// <summary>Contains original observations for one supported field.</summary>
/// <example><code>var count = series.Points.Count;</code></example>
public sealed record DatabaseMetricSeries(DatabaseMetricDefinition Field, IReadOnlyList<DatabaseMetricPoint> Points);

/// <summary>Represents a measurement or an explicit break in a chart line.</summary>
/// <example><code>var gap = new DatabaseMetricPoint(now, null);</code></example>
public sealed record DatabaseMetricPoint(DateTimeOffset At, double? Value);
