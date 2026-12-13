// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>Identifies a shared database or engine with opaque resource keys and a public label.</summary>
/// <example><code>var parent = descriptor.ParentId;</code></example>
public sealed record DatabaseMetricsDescriptor(string ResourceId, string Provider, string Scope, string ParentId,
    string DisplayName, TimeSpan CollectionInterval, TimeSpan SizeInterval)
{
    /// <summary>Checks a public label before storing or rendering it.</summary>
    /// <example><code>var valid = DatabaseMetricsDescriptor.IsLabel("Catalog 1");</code></example>
    public static bool IsLabel(string name) => name is { Length: > 0 and <= 64 } && !string.IsNullOrWhiteSpace(name)
        && name.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_');
}

/// <summary>Describes a measured value or gap. Bytes preserve exact integer precision for sizes.</summary>
/// <example><code>var point = new DatabaseMetricValue("cpu_cores", 1.5, now);</code></example>
public sealed record DatabaseMetricValue(string Name, double? Value, DateTimeOffset ObservedAtUtc,
    string State = "available", string Reason = null, long? Bytes = null)
{
    /// <summary>Gets the effective SQL Server CPU capacity used for this utilization sample, in logical cores.</summary>
    /// <example><code>var capacity = utilization.CpuCapacityCores;</code></example>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? CpuCapacityCores { get; init; }
}

/// <summary>Stores current values in a checkpoint or only attempted groups in a history point.</summary>
/// <example><code>var sample = new DatabaseMetricsSnapshot(descriptor, now, true, false, values);</code></example>
public sealed record DatabaseMetricsSnapshot(DatabaseMetricsDescriptor Descriptor, DateTimeOffset AttemptedAtUtc,
    bool Rates, bool Sizes, IReadOnlyList<DatabaseMetricValue> Values, int Version = 1)
{
    /// <summary>Reads a known payload only when ownership, identity and catalog fields match the record.</summary>
    /// <example><code>if (DatabaseMetricsSnapshot.TryRead(record, out var sample)) Show(sample);</code></example>
    public static bool TryRead(MetricsStorageRecord record, out DatabaseMetricsSnapshot snapshot)
    {
        snapshot = null;
        if (record is not { OwnershipKind: MetricsOwnershipKind.SharedResource, Feature: DatabaseMetricCatalog.Feature,
                SourceKey: DatabaseMetricCatalog.SourceKey, PayloadJson: not null } || !MetricsStorageIdentity.IsKey(record.ResourceId)) return false;

        try
        {
            var sample = JsonSerializer.Deserialize<DatabaseMetricsSnapshot>(record.PayloadJson);
            if (sample is not { Version: 1, Descriptor: { } descriptor, Values: { } values } ||
                descriptor.ResourceId != record.ResourceId || !DatabaseMetricsDescriptor.IsLabel(descriptor.DisplayName) ||
                descriptor.CollectionInterval <= TimeSpan.Zero || descriptor.SizeInterval <= TimeSpan.Zero ||
                (descriptor.Scope == "instance" ? descriptor.ParentId != string.Empty :
                    !MetricsStorageIdentity.IsKey(descriptor.ParentId) || descriptor.ParentId == descriptor.ResourceId)) return false;

            var definitions = DatabaseMetricCatalog.GetDefinitions(descriptor.Provider, descriptor.Scope);
            if (definitions.Count == 0 || values.Count > definitions.Count) return false;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in values)
            {
                if (field is null || !names.Add(field.Name) ||
                    !DatabaseMetricCatalog.TryResolve(descriptor.Provider, descriptor.Scope, field.Name, out var definition) ||
                    field.State is not ("available" or "unavailable" or "stale" or "baseline") ||
                    (field.Value is { } number && (!double.IsFinite(number) || number < 0)) ||
                    (field.State == "available" && field.Value is null) ||
                    (field.CpuCapacityCores is { } capacity && (field.Name != "cpu_utilization_percent" || !double.IsFinite(capacity) || capacity <= 0)) ||
                    (field.Name == "cpu_utilization_percent" && field.Value.HasValue && (field.CpuCapacityCores is null || field.Value > 100)) ||
                    (field.Bytes is { } bytes && (!definition.IsSize || bytes < 0 || (double)bytes != field.Value)) ||
                    (field.Reason is { } reason && (reason.Length > 64 || !reason.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')))) return false;
            }

            snapshot = sample;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

/// <summary>Explains an opt-in that has no measurable resource.</summary>
/// <example><code>var capability = new DatabaseMetricsCapability("sqlite", "instance", "unsupported");</code></example>
public sealed record DatabaseMetricsCapability(string Provider, string Scope, string Reason);

/// <summary>Exposes unavailable registrations to the local dashboard without connection details.</summary>
/// <example><code>var missing = capabilities.Unavailable;</code></example>
public interface IDatabaseMetricsCapabilities
{
    /// <summary>Gets the distinct unavailable registrations.</summary>
    /// <example><code>var missing = capabilities.Unavailable.Count;</code></example>
    IReadOnlyList<DatabaseMetricsCapability> Unavailable { get; }
}
