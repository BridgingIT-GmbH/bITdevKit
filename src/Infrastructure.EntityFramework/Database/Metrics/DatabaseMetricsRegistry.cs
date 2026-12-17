// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

using DevKitMetrics = BridgingIT.DevKit.Common.Metrics;

/// <summary>Pairs an opaque descriptor with a private reader factory.</summary>
/// <example><code>var reader = registration.CreateReader();</code></example>
public sealed record DatabaseMetricsTarget(DatabaseMetricsDescriptor Descriptor, TimeSpan Timeout, Func<IDatabaseMetricsReader> CreateReader)
{
    /// <summary>Gets the configured SQL Server CPU budget used to compare registrations for the same instance.</summary>
    /// <example><code>var capacity = target.CpuCapacityCores;</code></example>
    public double? CpuCapacityCores { get; init; }
}

/// <summary>Resolves duplicate module registrations once when the singleton is built.</summary>
/// <example><code>var databases = registry.Targets;</code></example>
public sealed class DatabaseMetricsRegistry
{
    /// <summary>Resolves enabled targets in DI registration order.</summary>
    /// <example><code>var registry = new DatabaseMetricsRegistry(targets, logger);</code></example>
    public DatabaseMetricsRegistry(IEnumerable<DatabaseMetricsTarget> registrations, ILogger<DatabaseMetricsRegistry> logger)
    {
        var targets = new Dictionary<string, DatabaseMetricsTarget>(StringComparer.Ordinal);
        var warned = new HashSet<string>(StringComparer.Ordinal);
        foreach (var target in registrations)
        {
            var id = target.Descriptor.ResourceId;
            if (targets.TryAdd(id, target)) continue;
            var first = targets[id];
            if ((first.Descriptor != target.Descriptor || first.Timeout != target.Timeout || first.CpuCapacityCores != target.CpuCapacityCores) && warned.Add(id))
                logger.LogWarning("[{LogKey}] conflicting {Scope} metrics settings for {ResourceId}. Keeping the first enabled registration.",
                    DevKitMetrics.LogKey, target.Descriptor.Scope, id);
        }

        this.Targets = targets.Values.ToArray();
    }

    /// <summary>Gets one enabled target for each physical resource.</summary>
    /// <example><code>var count = registry.Targets.Count;</code></example>
    public IReadOnlyList<DatabaseMetricsTarget> Targets { get; }
}
