// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Text.Json;

/// <summary>Extracts scalar chart values from a source's committed raw records.</summary>
/// <example><code>if (source is IMetricsHistoryProjector projector) projector.TryProject(record, out var fields);</code></example>
public interface IMetricsHistoryProjector
{
    /// <summary>Projects only fields measured at the recorded instant, retaining missing observations as gaps.</summary>
    /// <example><code>var valid = projector.TryProject(record, out var fields);</code></example>
    bool TryProject(MetricsStorageRecord record, out IReadOnlyList<MetricsHistoryField> fields);
}

/// <summary>One observed scalar, its expected period and optional exact integer representation.</summary>
/// <example><code>var sample = new MetricsHistoryField("cpu", timestamp, 25.5, 1000);</code></example>
public sealed record MetricsHistoryField(string Name, long At, double? Value, long Cadence, long? Bytes = null,
    string State = "available", string Unit = null, double? Capacity = null)
{
    /// <summary>Orders actual observations without losing low bits of exact byte measurements.</summary>
    /// <example><code>var peak = points.Max(MetricsHistoryField.ValueComparer);</code></example>
    public static IComparer<MetricsHistoryField> ValueComparer { get; } = Comparer<MetricsHistoryField>.Create(
        (left, right) => left.Bytes is long bytes && right.Bytes is long previous
            ? bytes.CompareTo(previous)
            : Nullable.Compare(left.Value, right.Value));

    /// <summary>Reads either an existing chart values dictionary or a flat transfer sample.</summary>
    /// <example><code>var values = MetricsHistoryField.Chart(record);</code></example>
    public static IReadOnlyList<MetricsHistoryField> Chart(MetricsStorageRecord record)
    {
        if (record.Kind != MetricsStorageRecordKind.History) return [];
        using var document = JsonDocument.Parse(record.PayloadJson);
        var root = document.RootElement;
        var flat = record.SourceKey.StartsWith("transfers_", StringComparison.Ordinal);
        if (!flat && !root.TryGetProperty("Values", out root) && !document.RootElement.TryGetProperty("values", out root)) return [];
        var fields = new List<MetricsHistoryField>();
        foreach (var item in root.EnumerateObject())
        {
            if (item.Name.Length is 0 or > 128 || item.Value.ValueKind is not (JsonValueKind.Number or JsonValueKind.Null)
                || item.Name is "CollectionVersion" or "collectionVersion") continue;
            var name = flat ? char.ToLowerInvariant(item.Name[0]) + item.Name[1..] : item.Name;
            double? value = item.Value.ValueKind == JsonValueKind.Null ? null : item.Value.GetDouble();
            if (value.HasValue && !double.IsFinite(value.Value)) return [];
            fields.Add(new(name, record.ObservedAt, value, 1000));
            if (fields.Count > 64) return [];
        }

        return fields;
    }

    /// <summary>Projects attempted database fields independently of the checkpoint's carried-forward values.</summary>
    /// <example><code>var values = MetricsHistoryField.Database(record);</code></example>
    public static IReadOnlyList<MetricsHistoryField> Database(MetricsStorageRecord record)
    {
        if (record.Kind != MetricsStorageRecordKind.History || !DatabaseMetricsSnapshot.TryRead(record, out var sample)) return [];
        var fields = new List<MetricsHistoryField>();
        var descriptor = sample.Descriptor;
        foreach (var definition in DatabaseMetricCatalog.GetDefinitions(descriptor.Provider, descriptor.Scope))
        {
            if (definition.IsSize ? !sample.Sizes : !sample.Rates) continue;
            var value = sample.Values.FirstOrDefault(v => v.Name == definition.Name);
            var available = value?.State == "available";
            var at = available ? value.ObservedAtUtc : sample.AttemptedAtUtc;
            fields.Add(new(definition.Name, at.ToUnixTimeMilliseconds(), available ? value.Value : null,
                Math.Max(1, (long)(definition.IsSize ? descriptor.SizeInterval : descriptor.CollectionInterval).TotalMilliseconds),
                available ? value.Bytes : null, value?.State ?? "unavailable", definition.Unit, value?.CpuCapacityCores));
        }

        return fields;
    }
}

/// <summary>Contains distinct chronological first, minimum, maximum and last observations of one continuous field.</summary>
/// <example><code>var first = segment.Points[0];</code></example>
public sealed record MetricsHistorySegment(int Count, MetricsHistoryField[] Points);

/// <summary>Versioned, bounded representation of a completed UTC bucket on one owned stream.</summary>
/// <example><code>var values = summary.Segments.SelectMany(s => s.Points);</code></example>
public sealed record MetricsHistorySummary(int Seconds, MetricsHistorySegment[] Segments, bool Partial)
{
    /// <summary>Identifies derived history and prevents recursive projection.</summary>
    /// <example><code>var derived = record.SourceKey == MetricsHistorySummary.Source;</code></example>
    public const string Source = "metrics_history_summary";
}
