// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Defines one engine measurement and its external gauge.</summary>
/// <example><code>var name = definition.InstrumentName;</code></example>
public sealed record DatabaseMetricDefinition(string Name, string InstrumentName, string Unit, string Label, bool IsSize);

/// <summary>Lists the fixed measurements supported by each database engine and scope.</summary>
/// <example><code>var metrics = DatabaseMetricCatalog.GetDefinitions("sqlserver", "instance");</code></example>
public static class DatabaseMetricCatalog
{
    /// <summary>Identifies the database history source.</summary>
    /// <example><code>var source = DatabaseMetricCatalog.SourceKey;</code></example>
    public const string SourceKey = "database_metrics";

    /// <summary>Identifies database and instance leases.</summary>
    /// <example><code>var feature = DatabaseMetricCatalog.Feature;</code></example>
    public const string Feature = "database";

    private static readonly DatabaseMetricDefinition[] Io =
    [
        Rate("read_bytes_per_second", "By/s", "Read throughput"),
        Rate("write_bytes_per_second", "By/s", "Write throughput"),
        Rate("read_operations_per_second", "{operation}/s", "Read operations"),
        Rate("write_operations_per_second", "{operation}/s", "Write operations"),
        Rate("read_latency_ms", "ms", "Mean read latency"),
        Rate("write_latency_ms", "ms", "Mean write latency")
    ];

    private static readonly IReadOnlyDictionary<(string, string), IReadOnlyList<DatabaseMetricDefinition>> Definitions =
        new Dictionary<(string, string), IReadOnlyList<DatabaseMetricDefinition>>
        {
            [("sqlserver", "database")] =
            [
                .. Io,
                Size("data_allocated_bytes", "Data allocated"),
                Size("data_used_bytes", "Data used"),
                Size("data_free_bytes", "Data free"),
                Size("log_allocated_bytes", "Log allocated"),
                Size("log_used_bytes", "Log used"),
                Size("log_free_bytes", "Log free")
            ],
            [("sqlserver", "instance")] =
            [
                Instance(Rate("cpu_utilization_percent", "%", "CPU utilization")),
                Instance(Rate("cpu_cores", "{core}", "CPU cores used")),
                Instance(Rate("cpu_time_ms", "ms", "CPU time per interval"))
            ],
            [("postgres", "database")] =
            [
                Rate("blocks_read_per_second", "{block}/s", "Blocks read"),
                Rate("buffer_hits_per_second", "{block}/s", "Buffer hits"),
                Rate("block_read_time_ms", "ms", "Block read time per interval"),
                Rate("block_write_time_ms", "ms", "Block write time per interval"),
                Size("size_bytes", "Database size")
            ],
            [("postgres", "instance")] = [.. Io.Select(Instance)],
            [("sqlite", "database")] =
            [
                Size("page_allocated_bytes", "Pages allocated"),
                Size("page_free_bytes", "Pages free"),
                Size("page_occupied_bytes", "Pages occupied")
            ]
        };

    private static readonly HashSet<string> Instruments = Definitions.Values.SelectMany(fields => fields)
        .Select(field => field.InstrumentName).ToHashSet(StringComparer.Ordinal);

    /// <summary>Returns the supported fields, or an empty list for an unsupported scope.</summary>
    /// <example><code>var fields = DatabaseMetricCatalog.GetDefinitions("sqlite", "database");</code></example>
    public static IReadOnlyList<DatabaseMetricDefinition> GetDefinitions(string provider, string scope) =>
        Definitions.GetValueOrDefault((provider, scope)) ?? [];

    /// <summary>Finds a suffix in the selected scope.</summary>
    /// <example><code>DatabaseMetricCatalog.TryResolve("postgres", "database", "size_bytes", out var size);</code></example>
    public static bool TryResolve(string provider, string scope, string name, out DatabaseMetricDefinition definition)
    {
        definition = GetDefinitions(provider, scope).FirstOrDefault(field => field.Name == name);
        return definition is not null;
    }

    /// <summary>Checks full instrument names before the App listener subscribes.</summary>
    /// <example><code>var database = DatabaseMetricCatalog.IsInstrument(instrument.Name);</code></example>
    public static bool IsInstrument(string name) => Instruments.Contains(name);

    private static DatabaseMetricDefinition Rate(string name, string unit, string label) =>
        new(name, "bdk_database_" + name, unit, label, false);

    private static DatabaseMetricDefinition Size(string name, string label) =>
        new(name, "bdk_database_" + name, "By", label, true);

    private static DatabaseMetricDefinition Instance(DatabaseMetricDefinition field) =>
        field with { InstrumentName = "bdk_database_instance_" + field.Name };
}
