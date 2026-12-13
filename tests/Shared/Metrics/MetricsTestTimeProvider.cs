// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Tests.Metrics;

/// <summary>Provides deterministic observation and monotonic test time.</summary>
/// <example><code>clock.Advance(TimeSpan.FromDays(8));</code></example>
public sealed class MetricsTestTimeProvider : TimeProvider
{
    private DateTimeOffset now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

    /// <inheritdoc />
    public override DateTimeOffset GetUtcNow() => this.now;

    /// <inheritdoc />
    public override long GetTimestamp() => this.now.UtcTicks;

    /// <inheritdoc />
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>Moves deterministic time forward without waiting.</summary>
    /// <example><code>clock.Advance(TimeSpan.FromHours(1));</code></example>
    public void Advance(TimeSpan duration) => this.now = this.now.Add(duration);
}
