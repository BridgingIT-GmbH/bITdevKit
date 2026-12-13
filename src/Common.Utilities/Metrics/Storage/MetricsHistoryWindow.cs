// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>A bounded, half-open range in UTC milliseconds with an optional exact stream selection.</summary>
/// <example><code>var window = new MetricsHistoryWindow(end - 900000, end);</code></example>
public sealed record MetricsHistoryWindow(long From, long To, IReadOnlyList<string> Streams = null, IMetricsHistoryStreamSelector Selector = null)
{
    /// <summary>Gets the requested interior resolution. Edge slices can be finer.</summary>
    /// <example><code>var seconds = window.ResolutionSeconds;</code></example>
    public int ResolutionSeconds => (this.To - this.From) switch { <= 900000 => 1, <= 21600000 => 60, _ => 900 };

    /// <summary>Validates an interval and its exact owned stream keys before any provider I/O.</summary>
    /// <example><code>window.Validate(64);</code></example>
    public void Validate(int limit)
    {
        _ = DateTimeOffset.FromUnixTimeMilliseconds(this.From);
        _ = DateTimeOffset.FromUnixTimeMilliseconds(this.To);
        if (this.To <= this.From || this.To - this.From > 604800000 || this.Streams?.Count > limit ||
            this.Streams?.Any(k => !MetricsStorageIdentity.IsKey(k)) == true) throw new ArgumentException("Invalid history window.");
    }
}

/// <summary>Resolves an application-specific selection against immutable checkpoint metadata inside the same read budget.</summary>
/// <example><code>var streams = selector.ResolveHistoryStreams(data.Checkpoints);</code></example>
public interface IMetricsHistoryStreamSelector
{
    /// <summary>Gets the complete deterministic selector identity for cache isolation.</summary>
    /// <example><code>var key = selector.Key;</code></example>
    string Key { get; }

    /// <summary>Selects only owned streams eligible for this feature, client and scope.</summary>
    /// <example><code>var keys = selector.ResolveHistoryStreams(checkpoints);</code></example>
    IReadOnlySet<string> ResolveHistoryStreams(IReadOnlyList<MetricsStorageRecord> checkpoints);
}

/// <summary>Describes a disjoint portion of an interval, using one seekable history tier.</summary>
/// <example><code>var slices = MetricsHistoryPlan.Create(window);</code></example>
public sealed record MetricsHistorySlice(long From, long To, int Seconds);

/// <summary>Plans UTC-aligned interior buckets and finer, nonoverlapping edge reads.</summary>
/// <example><code>var plan = MetricsHistoryPlan.Create(window);</code></example>
public static class MetricsHistoryPlan
{
    /// <summary>Splits at most twice. No summary can contribute data outside the requested interval.</summary>
    /// <example><code>var slices = MetricsHistoryPlan.Create(new(start, end));</code></example>
    public static IReadOnlyList<MetricsHistorySlice> Create(MetricsHistoryWindow window)
    {
        var slices = new List<MetricsHistorySlice>();
        Add(window.From, window.To, window.ResolutionSeconds);
        return slices;

        void Add(long from, long to, int seconds)
        {
            if (from >= to) return;
            if (seconds == 1)
            {
                slices.Add(new(from, to, seconds));
                return;
            }

            var width = seconds * 1000L;
            var first = from + (width - from % width) % width;
            var end = to - (to % width + width) % width;
            var finer = seconds == 900 ? 60 : 1;
            if (first >= end) { Add(from, to, finer); return; }

            Add(from, first, finer);
            slices.Add(new(first, end, seconds));
            Add(end, to, finer);
        }
    }
}

/// <summary>A validated summary attached to its original owned stream. Raw decoders never see summary JSON.</summary>
/// <example><code>var width = bucket.Summary.Seconds;</code></example>
public sealed record MetricsHistoryBucket(string Stream, MetricsStorageRecord Record, MetricsHistorySummary Summary);

/// <summary>Reports coverage independently of HTTP transport status.</summary>
/// <example><code>var partial = coverage.Coverage == "partial";</code></example>
public sealed record MetricsHistoryCoverage(string Coverage, string[] Reasons, bool Stale, DateTimeOffset? LastObservedUtc,
    int SelectedStreams, int ReturnedStreams, DateTimeOffset FromUtc, DateTimeOffset ToUtc, int ResolutionSeconds)
{
    /// <summary>Combines provider coverage with losses or freshness detected during projection.</summary>
    /// <example><code>var chart = result.Coverage.WithStatus(partial, result.Stale);</code></example>
    public MetricsHistoryCoverage WithStatus(bool partial, bool stale, string reason = "gap", bool paused = false)
    {
        if (!partial && !stale) return this;
        var reasons = this.Reasons.ToHashSet(StringComparer.Ordinal);
        if (partial) reasons.Add(reason);
        if (stale) reasons.Add(paused ? "paused" : "stale");
        return this with
        {
            Coverage = partial ? "partial" : this.Coverage,
            Stale = this.Stale || stale,
            Reasons = reasons.Order(StringComparer.Ordinal).ToArray()
        };
    }
}

/// <summary>A field's independent time axis. Null samples separate collection epochs and missing intervals.</summary>
/// <example><code>var points = series.Points;</code></example>
public sealed record MetricsHistorySeries(string Stream, string Name, IReadOnlyList<MetricsHistoryField> Points)
{
    /// <summary>Combines chronological raw and summary segments without connecting unavailable periods or process changes.</summary>
    /// <example><code>var series = MetricsHistorySeries.MergeSlices(result, MetricsHistoryField.Chart, out var partial);</code></example>
    public static IReadOnlyList<MetricsHistorySeries> MergeSlices(MetricsStorageReadResult result,
        Func<MetricsStorageRecord, IReadOnlyList<MetricsHistoryField>> project, out bool partial)
    {
        var groups = new Dictionary<(string Stream, string Name), List<Part>>();
        partial = false;
        foreach (var row in result.History)
        {
            try
            {
                var fields = project(row);
                if (fields.Count == 0) partial = true;
                foreach (var field in fields)
                {
                    if (result.Window is { } w && (field.At < w.From || field.At >= w.To)) continue;
                    Add(row.StreamKey, row, [field], false);
                }
            }
            catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException or FormatException or ArgumentException)
            {
                partial = true;
            }
        }

        foreach (var bucket in result.Summaries)
        {
            foreach (var segment in bucket.Summary.Segments)
                Add(bucket.Stream, bucket.Record, segment.Points, bucket.Summary.Partial);
        }

        var traces = new List<MetricsHistorySeries>();
        var remaining = 65536;
        foreach (var (key, parts) in groups)
        {
            var points = new List<MetricsHistoryField>();
            Part previous = null;
            foreach (var part in parts.OrderBy(p => p.Fields[0].At).ThenBy(p => p.Row.SourceKey == MetricsHistorySummary.Source))
            {
                foreach (var point in part.Fields)
                {
                    if (points.Count > 0)
                    {
                        var last = points[^1];
                        if (last.At >= point.At) continue;
                        if (point.Value != null && last.Value != null && (part.Broken || previous.Broken || previous != part &&
                            (part.Row.CollectedByRunId != previous.Row.CollectedByRunId ||
                             part.Row.CollectionVersion != previous.Row.CollectionVersion || part.Row.ResourceLeaseFence != previous.Row.ResourceLeaseFence ||
                             point.Capacity != last.Capacity || point.At - last.At > point.Cadence * 1.5)))
                        {
                            points.Add(last with { At = last.At + (point.At - last.At) / 2, Value = null, Bytes = null, State = "gap" });
                            partial = true;
                        }
                    }

                    points.Add(point);
                    previous = part;
                }
            }

            if (points.Count > Math.Min(4096, remaining))
            {
                partial = true;
                points = LimitVertices(points, Math.Min(4096, remaining));
            }

            if (points.Count == 0) continue;
            remaining -= points.Count;
            traces.Add(new(key.Stream, key.Name, points));
        }

        return traces;

        void Add(string stream, MetricsStorageRecord row, MetricsHistoryField[] fields, bool broken)
        {
            var key = (stream, fields[0].Name);
            if (!groups.TryGetValue(key, out var parts)) groups[key] = parts = [];
            parts.Add(new(row, fields, broken));
        }
    }

    private static List<MetricsHistoryField> LimitVertices(List<MetricsHistoryField> points, int limit)
    {
        if (limit < 4) return [];
        var runs = new List<(int Start, int Length)>();
        for (var index = 0; index < points.Count;)
        {
            if (!points[index].Value.HasValue) { index++; continue; }

            var start = index;
            while (index < points.Count && points[index].Value.HasValue) index++;
            runs.Add((start, index - start));
        }

        if (runs.Count == 0) return [points[0], points[^1]];

        // Reserve a separator between retained runs, even if entire intervening runs must be omitted.
        var maxRuns = (limit + 1) / 5;
        var comparer = MetricsHistoryField.ValueComparer;
        if (runs.Count > maxRuns)
        {
            var values = points.Where(point => point.Value.HasValue);
            var peak = values.Max(comparer).At;
            var trough = values.Min(comparer).At;
            var priority = new HashSet<int>();
            foreach (var at in new[] { peak, trough })
                priority.Add(runs.FindIndex(run => points[run.Start + run.Length - 1].At >= at));
            for (var i = 0; i < maxRuns && priority.Count < maxRuns; i++)
                priority.Add(i * (runs.Count - 1) / Math.Max(1, maxRuns - 1));
            runs = priority.Take(maxRuns).Order().Select(i => runs[i]).ToList();
        }

        var retained = new List<MetricsHistoryField>();
        var chunks = (limit - runs.Count + 1) / 4;
        var samples = runs.Sum(run => run.Length);
        var extra = chunks - runs.Count;
        foreach (var (start, length) in runs)
        {
            if (retained.Count > 0) retained.Add(points[start - 1]);
            var count = 1 + (int)((long)extra * length / samples);
            var size = (length + count - 1) / count;
            foreach (var chunk in points.GetRange(start, length).Chunk(size))
            {
                retained.AddRange(new[] { chunk[0], chunk.Min(comparer), chunk.Max(comparer), chunk[^1] }
                    .DistinctBy(point => point.At).OrderBy(point => point.At));
            }
        }

        return retained;
    }

    private sealed record Part(MetricsStorageRecord Row, MetricsHistoryField[] Fields, bool Broken);
}
