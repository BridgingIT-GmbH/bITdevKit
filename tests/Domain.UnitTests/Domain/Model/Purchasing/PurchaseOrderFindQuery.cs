// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Fictional.Purchasing.Application;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain.Repositories;

/// <summary>Requests purchase orders in a particular lifecycle state.</summary>
/// <example><code>var query = new PurchaseOrderFindQuery(PurchaseOrderStatus.Draft.Id);</code></example>
public sealed class PurchaseOrderFindQuery(int statusId) : RequestBase<IReadOnlyList<PurchaseOrder>>
{
    /// <summary>Gets the persisted ID of the requested purchase-order status.</summary>
    /// <example><code>var status = PurchaseOrderStatus.GetById(query.StatusId);</code></example>
    public int StatusId { get; } = statusId;
}

/// <summary>Resolves the requested status and queries the orders that match it.</summary>
/// <example><code>await requester.SendAsync(new PurchaseOrderFindQuery(statusId));</code></example>
public sealed class PurchaseOrderFindQueryHandler(IGenericRepository<PurchaseOrder> orders)
    : RequestHandlerBase<PurchaseOrderFindQuery, IReadOnlyList<PurchaseOrder>>
{
    /// <summary>Returns the orders in the requested status or a failure for an unknown status ID.</summary>
    /// <example><code>await requester.SendAsync(new PurchaseOrderFindQuery(statusId), cancellationToken: cancellationToken);</code></example>
    protected override async Task<Result<IReadOnlyList<PurchaseOrder>>> HandleAsync(
        PurchaseOrderFindQuery request, SendOptions options, CancellationToken cancellationToken)
    {
        var status = PurchaseOrderStatus.GetById(request.StatusId);
        if (status is null)
        {
            return Result<IReadOnlyList<PurchaseOrder>>.Failure("Unknown purchase order status.");
        }

        var specification = new PurchaseOrdersByStatusSpecification(status);
        var matches = await orders.FindAllAsync(specification, cancellationToken: cancellationToken);
        return Result<IReadOnlyList<PurchaseOrder>>.Success(matches.ToArray());
    }
}
