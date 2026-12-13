// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Reads recent operational reports without loading metrics observations or querying the observed systems.</summary>
/// <example><code>var result = await queries.ReadAsync(new MetricsViewSelection("ledger"), token);</code></example>
public interface IMetricsHealthQueryService
{
    /// <summary>Returns the selected process reports and a single entry for each shared collector.</summary>
    /// <example><code>var view = await queries.ReadAsync(new(AllNodes: true));</code></example>
    Task<Result<MetricsHealthView>> ReadAsync(MetricsViewSelection selection, CancellationToken cancellationToken = default);
}

/// <summary>Pairs a verified state header with optional evidence. An absent report leaves health unknown.</summary>
/// <example><code>var active = owner.Active;</code></example>
public sealed record MetricsHealthEntry(string NodeId, Guid RunId, string ResourceId, string Feature, long Fence,
    bool Active, MetricsHealthReport Report);

/// <summary>Provides bounded, detached results for a single clear generation and provider scope.</summary>
/// <example><code>var partial = !view.Complete;</code></example>
public sealed record MetricsHealthView(long Generation, IReadOnlyList<MetricsHealthEntry> Owners, bool Complete,
    bool Stale, MetricsStorageCapabilities Capabilities);
