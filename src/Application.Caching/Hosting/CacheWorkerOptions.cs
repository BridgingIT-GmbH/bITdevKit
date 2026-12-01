// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Caching;

/// <summary>Maps the finalized cache schedule to the shared nonoverlapping worker lifecycle.</summary>
/// <param name="StartupDelay">The delay after application startup.</param>
/// <param name="Interval">The periodic delay or the delay before retrying incomplete startup work.</param>
/// <param name="StopTimeout">The bounded graceful stop wait.</param>
/// <example><code>var schedule = CacheWorkerOptions.Maintenance(catalog);</code></example>
public sealed record CacheWorkerOptions(TimeSpan StartupDelay, TimeSpan Interval, TimeSpan StopTimeout)
{
    /// <summary>Gets the automatic schedule for the cache worker.</summary>
    /// <example><code>var schedule = CacheWorkerOptions.Refresh(catalog).Schedule;</code></example>
    public BackgroundWorkerSchedule Schedule { get; init; } = BackgroundWorkerSchedule.Periodic;

    /// <summary>Builds the maintenance worker's startup schedule.</summary>
    /// <param name="catalog">The validated startup catalog.</param>
    /// <returns>The independent maintenance schedule.</returns>
    public static CacheWorkerOptions Maintenance(CacheCatalog catalog) => new(catalog.Options.BackgroundServices.StartupDelay,
        catalog.Options.Diagnostics.HistoryEnabled && catalog.Options.Diagnostics.SamplingInterval < catalog.Options.BackgroundServices.MaintenanceInterval ?
            catalog.Options.Diagnostics.SamplingInterval : catalog.Options.BackgroundServices.MaintenanceInterval,
        catalog.Options.BackgroundServices.StopTimeout);

    /// <summary>Builds one refresh-worker schedule for all opted-in refresh and warm-up collections.</summary>
    /// <param name="catalog">The validated startup catalog.</param>
    /// <returns>The shortest configured periodic delay or the startup-only schedule with its retry delay.</returns>
    /// <example><code>var options = CacheWorkerOptions.Refresh(catalog);</code></example>
    public static CacheWorkerOptions Refresh(CacheCatalog catalog)
    {
        var periodicInterval = catalog.Collections.Values
            .Where(collection => collection.Options.Enabled)
            .SelectMany(collection =>
                (collection.Options.Refresh.Enabled ? new[] { collection.Options.Refresh.Interval } : [])
                .Concat(collection.Options.Warmup.Enabled && collection.Options.Warmup.Interval is { } warmupInterval
                    ? [warmupInterval]
                    : []))
            .Select(interval => (TimeSpan?)interval)
            .Min();

        return new(catalog.Options.BackgroundServices.StartupDelay, periodicInterval ?? TimeSpan.FromSeconds(15),
            catalog.Options.BackgroundServices.StopTimeout)
        {
            Schedule = periodicInterval.HasValue ? BackgroundWorkerSchedule.Periodic : BackgroundWorkerSchedule.StartupOnly
        };
    }

    /// <summary>Creates shared hosting options without altering the finalized cache policy.</summary>
    /// <returns>The direct execution options consumed by <see cref="BackgroundWorkerService"/>.</returns>
    /// <example><code>var options = CacheWorkerOptions.Refresh(catalog).ToBackgroundWorkerOptions();</code></example>
    public BackgroundWorkerServiceOptions ToBackgroundWorkerOptions() => new()
    {
        Schedule = this.Schedule,
        StartupDelay = this.StartupDelay,
        Interval = this.Interval,
        StartupRetryDelay = this.Schedule == BackgroundWorkerSchedule.StartupOnly ? this.Interval : null,
        StopTimeout = this.StopTimeout
    };
}
