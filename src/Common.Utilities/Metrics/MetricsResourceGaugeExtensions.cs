// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Declares shared ownership independently of a metric's existing feature dimensions.</summary>
/// <example><code>metrics.RegisterResourceGauge(resources, "bdk_inventory_stored_bytes", resourceId, "inventory", () => [new(cachedBytes)], "By");</code></example>
public static class MetricsResourceGaugeExtensions
{
    /// <summary>Registers cached observations exported only by the active fenced resource owner.</summary>
    /// <param name="metrics">The existing recording service.</param>
    /// <param name="resources">The background resource coordinator.</param>
    /// <param name="name">The unchanged instrument name.</param>
    /// <param name="resourceId">The opaque physical resource identity.</param>
    /// <param name="feature">The owning feature.</param>
    /// <param name="observe">A bounded callback which must not perform I/O.</param>
    /// <param name="unit">The original measurement unit.</param>
    /// <returns>The observable registration lifetime.</returns>
    /// <example><code>using var gauge = metrics.RegisterResourceGauge(resources, "bdk_inventory_bytes", id, "inventory", () => [new(cachedBytes)], "By");</code></example>
    public static IDisposable RegisterResourceGauge(this IMetricsService metrics, MetricsResourceCoordinator resources, string name, string resourceId, string feature,
        Func<IEnumerable<MetricGaugeMeasurement>> observe, string unit = null)
    {
        ArgumentNullException.ThrowIfNull(metrics); ArgumentNullException.ThrowIfNull(resources); ArgumentNullException.ThrowIfNull(observe);
        resources.Register(resourceId, feature);
        return metrics.RegisterObservableGauge(name, () => resources.GetAuthority(resourceId) is { } authority
            ? observe().Select(point => new MetricGaugeMeasurement(point.Value, point.Tags.Where(tag => tag.Name is not "resource_id" and not "resource_lease_token" and not "resource_lease_fence" and not "metrics_generation").Concat([
                new("resource_id", authority.ResourceId), new("resource_lease_token", authority.Token.ToString("N")), new("resource_lease_fence", authority.Fence), new("metrics_generation", authority.Generation)]))) : [], unit);
    }
}
