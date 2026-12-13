// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web.Dashboard;

using System.Text.Json;
using BridgingIT.DevKit.Common;

/// <summary>Retains restored chart projections without replaying rates as raw measurements.</summary>
/// <example><code>var samples = history.Merge(currentSamples);</code></example>
public sealed class MetricsStorageHistory
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private readonly SortedDictionary<DateTimeOffset, JsonElement> restored = [];
    private readonly object gate = new();

    /// <summary>Merges actual point timestamps and bounds the combined recent history.</summary>
    /// <example><code>var samples = history.Merge(currentSamples);</code></example>
    public JsonElement[] Merge<T>(IEnumerable<T> current)
    {
        lock (this.gate)
        {
            var merged = this.restored.Values.Concat(current.Select(value => JsonSerializer.SerializeToElement(value, WebJson))).GroupBy(At).Select(group => group.Last()).OrderBy(At).TakeLast(900).ToArray();
            var oldest = merged.FirstOrDefault();
            if (oldest.ValueKind != JsonValueKind.Undefined)
                foreach (var key in this.restored.Keys.TakeWhile(key => key < At(oldest)).ToArray()) this.restored.Remove(key);
            return WithGaps(merged);
        }
    }

    /// <summary>Restores only historical projections; checkpoints identify the stream.</summary>
    /// <example><code>history.Restore(records);</code></example>
    public void Restore(IReadOnlyList<MetricsStorageRecord> records)
    {
        lock (this.gate)
        {
            foreach (var record in records.Where(r => r.Kind == MetricsStorageRecordKind.History))
            {
                var point = JsonSerializer.Deserialize<JsonElement>(record.PayloadJson);
                this.restored[At(point)] = point;
            }

            while (this.restored.Count > 900) this.restored.Remove(this.restored.First().Key);
        }
    }

    /// <summary>Exports chart observations at their existing actual timestamps.</summary>
    /// <example><code>var points = MetricsStorageHistory.Capture(source, feature, snapshot);</code></example>
    public static IReadOnlyList<MetricsStorageObservation> Capture(string source, string feature, object snapshot)
    {
        var samples = JsonSerializer.SerializeToElement(snapshot).GetProperty("samples").EnumerateArray().Where(point => !point.TryGetProperty("__gap", out _)).ToArray();
        if (samples.Length == 0) return [];
        var points = samples.Select(point => MetricsStorageObservation.Create(source, "samples", feature, At(point), point)).ToList();
        points.Add(MetricsStorageObservation.Create(source, "samples", feature, At(samples[^1]), new { Latest = At(samples[^1]) }, MetricsStorageRecordKind.Checkpoint));
        return points;
    }

    /// <summary>Exports pending completed points before encoding their payloads, retaining the latest checkpoint independently.</summary>
    /// <example><code>var points = history.CapturePending(source, feature, samples, sample => sample.At, after);</code></example>
    public IReadOnlyList<MetricsStorageObservation> CapturePending<T>(string source, string feature, IEnumerable<T> current, Func<T, DateTimeOffset> timestamp, DateTimeOffset? after)
    {
        lock (this.gate)
        {
            var pending = this.restored.Where(pair => !after.HasValue || pair.Key > after.Value).ToDictionary(pair => pair.Key, pair => pair.Value);
            DateTimeOffset? latest = this.restored.Count > 0 ? this.restored.Last().Key : null;
            foreach (var sample in current)
            {
                var at = timestamp(sample);
                if (!latest.HasValue || at > latest.Value) latest = at;
                if (!after.HasValue || at > after.Value) pending[at] = JsonSerializer.SerializeToElement(sample, WebJson);
            }

            var result = pending.OrderBy(pair => pair.Key).TakeLast(900)
                .Select(pair => MetricsStorageObservation.Create(source, "samples", feature, pair.Key, pair.Value)).ToList();
            if (latest.HasValue) result.Add(MetricsStorageObservation.Create(source, "samples", feature, latest.Value, new { Latest = latest.Value }, MetricsStorageRecordKind.Checkpoint));
            return result;
        }
    }

    /// <summary>Clears restored projections.</summary>
    /// <example><code>history.Clear();</code></example>
    public void Clear() { lock (this.gate) this.restored.Clear(); }

    /// <summary>Inserts display-only null markers across unobserved intervals.</summary>
    /// <example><code>var projected = MetricsStorageHistory.WithGaps(samples);</code></example>
    public static JsonElement[] WithGaps<T>(IEnumerable<T> samples)
    {
        var result = new List<JsonElement>(); DateTimeOffset? previous = null; long? previousVersion = null;
        foreach (var sample in samples)
        {
            var point = JsonSerializer.SerializeToElement(sample, WebJson);
            var at = At(point);
            long? version = point.TryGetProperty("collectionVersion", out var epoch) && epoch.ValueKind == JsonValueKind.Number ? epoch.GetInt64() : null;
            if (previous is { } before && (at - before > TimeSpan.FromSeconds(1.5) || version.HasValue && previousVersion.HasValue && version != previousVersion))
            {
                var gap = new Dictionary<string, object> { ["at"] = before.AddMilliseconds(1), ["__gap"] = true };

                foreach (var property in point.EnumerateObject().Where(property => property.Name is not "at" and not "At"))
                    gap[property.Name] = property.Value.ValueKind == JsonValueKind.Object ? property.Value.EnumerateObject().ToDictionary(value => value.Name, _ => (object)null) : null;
                result.Add(JsonSerializer.SerializeToElement(gap));
            }

            result.Add(point); previous = at; previousVersion = version;
        }

        return result.ToArray();
    }

    private static DateTimeOffset At(JsonElement point) => point.TryGetProperty("at", out var at) ? at.GetDateTimeOffset() : point.GetProperty("At").GetDateTimeOffset();
}
