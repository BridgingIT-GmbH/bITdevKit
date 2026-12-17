// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Reads public snapshots from a module by identifier. The provider defines query semantics.</summary>
/// <example><code>public interface ICustomerContract : ILookupContract&lt;Guid, CustomerInfo&gt; { }</code></example>
public interface ILookupContract<TId, TInfo> : IModuleContract
{
    /// <summary>Finds one snapshot. Prefer a failure with <see cref="NotFoundError"/> for an unknown identifier.</summary>
    /// <example><code>var result = await customers.FindAsync(id, cancellationToken);</code></example>
    Task<Result<TInfo>> FindAsync(TId id, CancellationToken cancellationToken = default);

    /// <summary>Finds matching snapshots. Prefer one per distinct matching ID in unspecified order,
    /// omitting missing IDs and returning an empty success for empty input or no matches.</summary>
    /// <example><code>var result = await customers.FindManyAsync([first, second], cancellationToken);</code></example>
    Task<Result<IReadOnlyList<TInfo>>> FindManyAsync(IReadOnlyCollection<TId> ids, CancellationToken cancellationToken = default);
}
