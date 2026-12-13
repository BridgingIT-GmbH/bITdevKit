// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Evaluates measurement and delivery deadlines independently, using the producing run's settings.</summary>
/// <example><code>var summary = MetricsHealthPolicy.SummarizeCollector(groups);</code></example>
public static class MetricsHealthPolicy
{
    /// <summary>Returns the current group state. At the exact deadline the measurement is still on time.</summary>
    /// <example><code>var state = MetricsHealthPolicy.EvaluateGroup(TimeSpan.FromSeconds(30), 2, eligible, lastSuccess, now);</code></example>
    public static MetricsHealthState EvaluateGroup(TimeSpan interval, int multiplier, DateTimeOffset eligibleAt,
        DateTimeOffset? success, DateTimeOffset now, bool paused = false, bool active = true,
        bool unavailable = false, bool failed = false, bool baseline = false)
    {
        if (paused) return MetricsHealthState.Paused;
        if (!active) return MetricsHealthState.Inactive;
        if (unavailable) return MetricsHealthState.Unavailable;
        if (now - (success ?? eligibleAt) > Limit(interval, multiplier)) return MetricsHealthState.Stale;
        if (failed) return MetricsHealthState.Degraded;
        return baseline || !success.HasValue ? MetricsHealthState.WarmingUp : MetricsHealthState.Healthy;
    }

    /// <summary>Excludes capability limits from the expected work and treats a partially overdue collector as degraded.</summary>
    /// <example><code>var state = MetricsHealthPolicy.SummarizeCollector(database.Groups);</code></example>
    public static MetricsHealthState SummarizeCollector(IEnumerable<MetricsGroupHealth> groups)
    {
        var states = groups.Select(x => x.State).Where(x => x != MetricsHealthState.Unavailable).Distinct().ToArray();
        if (states.Length == 0) return MetricsHealthState.Unavailable;
        if (states.Length == 1) return states[0];
        return states.Any(s => s is MetricsHealthState.Degraded or MetricsHealthState.Stale or MetricsHealthState.Inactive or MetricsHealthState.Paused)
            ? MetricsHealthState.Degraded : MetricsHealthState.WarmingUp;
    }

    /// <summary>Evaluates active retry and queue conditions independently of retained loss counts.</summary>
    /// <example><code>var state = MetricsHealthPolicy.EvaluateWriter(status, now, options.FlushInterval);</code></example>
    public static MetricsHealthState EvaluateWriter(MetricsStorageStatus status, DateTimeOffset now, TimeSpan flushInterval)
    {
        if (status.Restoration == "disabled") return MetricsHealthState.Paused;
        if (status.ProviderUnavailable) return MetricsHealthState.Unavailable;
        if (status.Failure is not null || status.Restoration is "partial" or "degraded" || status.HasUnresolvedLoss ||
            status.OldestPendingAtUtc is { } oldest && now - oldest > Limit(flushInterval, 2)) return MetricsHealthState.Degraded;

        return status.Restoration == "pending" ? MetricsHealthState.WarmingUp : MetricsHealthState.Healthy;
    }

    /// <summary>Allows a flush and a cache lifetime for visible samples. Missing timestamps have unknown age.</summary>
    /// <example><code>var stale = MetricsHealthPolicy.IsDisplayedValueStale(at, now, interval, 2, flush, cache);</code></example>
    public static bool? IsDisplayedValueStale(DateTimeOffset? observedAtUtc, DateTimeOffset now, TimeSpan interval, int multiplier,
        TimeSpan flushInterval, TimeSpan cacheDuration)
    {
        if (observedAtUtc is null) return null;
        var age = now - observedAtUtc.Value;
        var limit = Limit(interval, multiplier);
        return age > limit && age - limit > flushInterval && age - limit - flushInterval > cacheDuration;
    }

    private static TimeSpan Limit(TimeSpan interval, int multiplier)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(multiplier);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        return interval.Ticks > long.MaxValue / multiplier ? TimeSpan.MaxValue : TimeSpan.FromTicks(interval.Ticks * multiplier);
    }
}
