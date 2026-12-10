// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Fictional.Purchasing.Application;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Repositories;

/// <summary>Requests submission of a draft purchase order.</summary>
/// <example><code>var command = new PurchaseOrderSubmitCommand(orderId);</code></example>
public sealed class PurchaseOrderSubmitCommand(PurchaseOrderId orderId) : RequestBase<Unit>
{
    /// <summary>Identifies the draft to submit.</summary>
    /// <example><code>var orderId = command.OrderId;</code></example>
    public PurchaseOrderId OrderId { get; } = orderId;
}

/// <summary>Checks current supplier terms and submits the purchase order through its aggregate root.</summary>
/// <example><code>services.AddRequester().AddHandler&lt;PurchaseOrderSubmitCommand, Unit, PurchaseOrderSubmitCommandHandler&gt;();</code></example>
public sealed class PurchaseOrderSubmitCommandHandler(
    IGenericRepository<PurchaseOrder> orders,
    IGenericRepository<Supplier> suppliers)
    : RequestHandlerBase<PurchaseOrderSubmitCommand, Unit>
{
    /// <summary>Loads the order and supplier, checks the quote, and saves the accepted submission.</summary>
    /// <example><code>await requester.SendAsync(new PurchaseOrderSubmitCommand(orderId), cancellationToken: cancellationToken);</code></example>
    protected override async Task<Result<Unit>> HandleAsync(
        PurchaseOrderSubmitCommand request, SendOptions options, CancellationToken cancellationToken)
    {
        if (request.OrderId is null || request.OrderId.IsEmpty)
        {
            return Result<Unit>.Failure("Assign a purchase order ID.");
        }

        var order = await orders.FindOneAsync(request.OrderId, cancellationToken: cancellationToken);
        if (order is null)
        {
            return Result<Unit>.Failure("Purchase order was not found.");
        }

        var quote = PurchaseOrderPricing.Quote(order);
        if (quote.IsFailure)
        {
            return quote.Wrap<Unit>();
        }

        var supplier = await suppliers.FindOneAsync(order.SupplierId, cancellationToken: cancellationToken);
        var eligible = await DomainPolicies.ApplyAsync(
            new SupplierEligibilityContext(order.SupplierId, supplier?.Terms, quote.Value),
            new SupplierEligibilityPolicy(), cancellationToken);
        if (eligible.IsFailure)
        {
            return Result<Unit>.Failure().WithMessages(eligible.Messages).WithErrors(eligible.Errors);
        }

        var submitted = order.Submit();
        if (submitted.IsSuccess)
        {
            await orders.UpdateAsync(order, cancellationToken);
        }

        return submitted.ToResult<Unit>();
    }
}
