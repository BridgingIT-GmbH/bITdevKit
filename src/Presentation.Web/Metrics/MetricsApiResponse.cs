// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.Web;

using BridgingIT.DevKit.Common;

/// <summary>Returns a durable view with its pinned ownership selection and read coverage.</summary>
/// <typeparam name="T">The selected snapshot shape.</typeparam>
/// <param name="Selection">The logical node, optional run, or All nodes.</param>
/// <param name="Snapshot">The projected retained measurements.</param>
/// <param name="Coverage">The bounded query's completeness and freshness.</param>
/// <example><code>var snapshot = response.Snapshot;</code></example>
public sealed record MetricsApiResponse<T>(MetricsViewSelection Selection, T Snapshot, MetricsApiCoverage Coverage);

/// <summary>Combines additive HTTP totals while keeping current work and rates separate by run.</summary>
/// <param name="Aggregate">Additive totals and weighted duration mean.</param>
/// <param name="Runs">Independent active-work and rate observations.</param>
/// <example><code>var mean = snapshot.Aggregate.AverageLatencyMs;</code></example>
public sealed record MetricsHttpSnapshot(MetricsHttpTotals Aggregate, IReadOnlyList<MetricsRunRequests> Runs);

/// <summary>Exposes query limits and freshness without exposing opaque stored payloads.</summary>
/// <param name="Generation">The clear boundary.</param>
/// <param name="RefreshedAtUtc">The query time, distinct from observation times.</param>
/// <param name="Status">The ready, partial, paused, or stale state.</param>
/// <param name="Complete">Whether all checkpoint contributions were admitted.</param>
/// <param name="Stale">Whether a fresh provider read was unavailable.</param>
/// <param name="CheckpointsAfter">Opaque cursors for unfinished checkpoint queries.</param>
/// <param name="MissingSources">Sources without retained contributions.</param>
/// <param name="Capabilities">The provider's actual locality and coordination capabilities.</param>
/// <param name="Examined">Indexed header candidates examined.</param>
/// <param name="Pages">Admitted provider pages.</param>
/// <param name="Bytes">Accounted result bytes.</param>
/// <example><code>if (!response.Coverage.Complete) ShowPartial();</code></example>
public sealed record MetricsApiCoverage(long Generation, DateTimeOffset RefreshedAtUtc, string Status, bool Complete, bool Stale,
    IReadOnlyDictionary<string, string> CheckpointsAfter, IReadOnlyList<string> MissingSources, MetricsStorageCapabilities Capabilities, long Examined, int Pages, long Bytes)
{
    /// <summary>Copies scalar read coverage without retaining the source observations.</summary>
    /// <example><code>var coverage = MetricsApiCoverage.From(read);</code></example>
    public static MetricsApiCoverage From(MetricsStorageReadResult read) => new(read.Generation, read.RefreshedAtUtc, read.Status, read.Complete, read.Stale,
        read.CheckpointsAfter, read.MissingSources, read.Capabilities, read.Examined, read.Pages, read.Bytes);
}
