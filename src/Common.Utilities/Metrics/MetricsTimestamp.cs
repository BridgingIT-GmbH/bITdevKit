// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Diagnostics;

/// <summary>Pairs a monotonic measurement start with the collection epoch that admitted it.</summary>
/// <param name="Value">The stopwatch timestamp, or zero when collection was disabled.</param>
/// <param name="CollectionVersion">The collection epoch at admission.</param>
/// <example><code>var started = metrics.StartTimestamp(); metrics.RecordDuration("bdk_orders_save", started);</code></example>
public readonly record struct MetricsTimestamp(long Value, long CollectionVersion)
{
    /// <summary>Gets elapsed monotonic time without deciding whether collection is still admitted.</summary>
    /// <example><code>var elapsed = started.Elapsed;</code></example>
    public TimeSpan Elapsed => this.Value == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(this.Value);
}
