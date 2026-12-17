// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Delegates both reads to provider-owned queries through the configured Requester pipeline.</summary>
/// <example><code>
/// public sealed class CustomerContract(IRequester requester)
///     : LookupContractBase&lt;Guid, CustomerInfo&gt;(requester, id => new FindCustomer(id), ids => new FindCustomers(ids)), ICustomerContract;
/// </code></example>
public abstract class LookupContractBase<TId, TInfo>(
    IRequester requester,
    Func<TId, IRequest<TInfo>> find,
    Func<IReadOnlyCollection<TId>, IRequest<IReadOnlyList<TInfo>>> findMany) : ILookupContract<TId, TInfo>
{
    /// <summary>Dispatches additional provider-specific queries.</summary>
    /// <example><code>return this.Requester.SendAsync(new FindByName(name));</code></example>
    protected IRequester Requester { get; } = requester ?? throw new ArgumentNullException(nameof(requester));

    /// <inheritdoc/>
    public Task<Result<TInfo>> FindAsync(TId id, CancellationToken cancellationToken = default)
        => this.Requester.SendAsync(find(id), cancellationToken: cancellationToken);

    /// <inheritdoc/>
    public Task<Result<IReadOnlyList<TInfo>>> FindManyAsync(IReadOnlyCollection<TId> ids, CancellationToken cancellationToken = default)
        => this.Requester.SendAsync(findMany(ids), cancellationToken: cancellationToken);
}
