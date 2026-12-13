// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Contains one observable gauge value and detached measurement tags.</summary>
/// <example><code>var measurement = new MetricGaugeMeasurement(0.25, [new("quality", "estimated")]);</code></example>
public sealed record MetricGaugeMeasurement
{
    /// <summary>Creates a gauge observation, copying the supplied tags.</summary>
    /// <example><code>var measurement = new MetricGaugeMeasurement(42);</code></example>
    public MetricGaugeMeasurement(double value, IEnumerable<MetricTag> tags = null)
    {
        this.Value = value;
        this.Tags = Array.AsReadOnly((tags ?? []).ToArray());
    }

    /// <summary>Gets the observed number.</summary>
    /// <example><code>var value = measurement.Value;</code></example>
    public double Value { get; }

    /// <summary>Gets immutable tags detached from the caller.</summary>
    /// <example><code>var tags = measurement.Tags;</code></example>
    public IReadOnlyList<MetricTag> Tags { get; }
}
