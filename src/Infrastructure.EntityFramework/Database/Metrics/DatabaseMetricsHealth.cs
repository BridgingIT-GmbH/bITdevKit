// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

/// <summary>Reports the fresh values of a due group before older observations enter the checkpoint.</summary>
/// <example><code>DatabaseMetricsHealth.Complete(health, receipt, descriptor, values, sizes: true);</code></example>
public static class DatabaseMetricsHealth
{
    /// <summary>Counts idle intervals as observations and leaves capability gaps out of the expected measurements.</summary>
    /// <example><code>DatabaseMetricsHealth.Complete(health, receipt, descriptor, values, sizes: false);</code></example>
    public static void Complete(MetricsHealthRegistry health, MetricsHealthAttempt receipt, DatabaseMetricsDescriptor descriptor,
        IReadOnlyList<DatabaseMetricValue> values, bool sizes)
    {
        if (receipt is null) return;
        DateTimeOffset? observed = null;
        string failure = null;
        string unavailable = null;
        var baseline = false;
        foreach (var value in values)
        {
            if (!DatabaseMetricCatalog.TryResolve(descriptor.Provider, descriptor.Scope, value.Name, out var field) || field.IsSize != sizes) continue;
            switch (value.Reason ?? value.State)
            {
                case "available" when value.Value.HasValue:
                case "idle":
                    if (observed is null || value.ObservedAtUtc > observed) observed = value.ObservedAtUtc;
                    break;
                case "baseline":
                    baseline = true;
                    break;
                case "unsupported":
                case "statistics-disabled":
                case "permission-denied":
                    unavailable ??= value.Reason;
                    break;
                default:
                    failure ??= value.Reason is "busy" or "timeout" ? value.Reason : "read-failed";
                    break;
            }
        }

        if (failure is null && observed is null && !baseline && unavailable is null) failure = "read-failed";
        health.CompleteAttempt(receipt, observed, failure, baseline,
            unavailableReason: observed is null && failure is null && !baseline ? unavailable : null);
    }
}
