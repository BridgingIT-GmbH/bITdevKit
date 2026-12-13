// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

/// <summary>Exports one set of gauges per catalog field from cached, locally owned measurements.</summary>
/// <example><code>var publisher = services.GetRequiredService&lt;DatabaseMetricsPublisher&gt;();</code></example>
public sealed class DatabaseMetricsPublisher : IDisposable
{
    private readonly List<IDisposable> gauges = [];

    /// <summary>Registers a single callback for each instrument across all matching resources.</summary>
    /// <example><code>using var publisher = new DatabaseMetricsPublisher(registry, resources, snapshots, control, clock, metrics);</code></example>
    public DatabaseMetricsPublisher(DatabaseMetricsRegistry registry, MetricsResourceCoordinator resources,
        DatabaseMetricsSnapshotService snapshots, IMetricsControl control, TimeProvider clock, IMetricsService metrics = null)
    {
        if (metrics is null) return;
        var fields = registry.Targets.SelectMany(target => DatabaseMetricCatalog.GetDefinitions(target.Descriptor.Provider,
            target.Descriptor.Scope).Select(field => (Field: field, Target: target)));
        foreach (var group in fields.GroupBy(item => item.Field.InstrumentName))
        {
            var field = group.First().Field;
            var targets = group.Select(item => item.Target).ToArray();
            this.gauges.Add(metrics.RegisterObservableGauge(group.Key, () => Observe(field, targets), field.Unit));
        }

        IEnumerable<MetricGaugeMeasurement> Observe(DatabaseMetricDefinition field, DatabaseMetricsTarget[] targets)
        {
            var now = clock.GetUtcNow();
            foreach (var target in targets)
            {
                var descriptor = target.Descriptor;
                var authority = resources.GetAuthority(descriptor.ResourceId);
                if (authority is null) continue;
                var snapshot = snapshots.GetCurrent(authority, control.GetState());
                var point = snapshot?.Values.FirstOrDefault(value => value.Name == field.Name);
                var cadence = field.IsSize ? descriptor.SizeInterval : descriptor.CollectionInterval;
                if (point is not { State: "available", Value: { } number } ||
                    now - point.ObservedAtUtc > cadence + target.Timeout + TimeSpan.FromSeconds(1)) continue;

                yield return new(number, [new("resource_id", descriptor.ResourceId), new("provider", descriptor.Provider),
                    new("scope_kind", descriptor.Scope), new("resource_lease_token", authority.Token.ToString("N")),
                    new("resource_lease_fence", authority.Fence), new("metrics_generation", authority.Generation)]);
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var gauge in this.gauges) gauge.Dispose();
        this.gauges.Clear();
    }
}
