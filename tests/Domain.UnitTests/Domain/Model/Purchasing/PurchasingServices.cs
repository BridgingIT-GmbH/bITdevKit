// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Fictional.Purchasing;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;

/// <summary>Contains the terms read from one supplier.</summary>
/// <example><code>var terms = supplier.Terms;</code></example>
public sealed record SupplierTerms(SupplierId SupplierId, bool IsActive, InclusiveRange<decimal> OrderLimitsEur);

/// <summary>Quotes an order using its EUR prices and quantities.</summary>
/// <example><code>var quote = PurchaseOrderPricing.Quote(order);</code></example>
public static class PurchaseOrderPricing
{
    /// <summary>Returns a EUR total or an error if there are no lines.</summary>
    /// <example><code>decimal total = PurchaseOrderPricing.Quote(order).Value;</code></example>
    public static Result<Money> Quote(PurchaseOrder order)
    {
        if (order.Lines.Count == 0)
        {
            return Result<Money>.Failure("Add a line before quoting.");
        }

        try
        {
            var amount = order.Lines.Sum(line => line.Quantity.Value * line.UnitPriceEur);
            if (order.Offer is { } offer)
            {
                amount = offer.Discount.Decrease(amount) + offer.Freight.Amount;
            }

            return Result<Money>.Success(Money.Create(amount, Currency.Euro));
        }
        catch (OverflowException)
        {
            return Result<Money>.Failure("The quoted total is too large.");
        }
    }

    /// <summary>Converts the discounted EUR quote into the agreed invoice currency with explicit two-place rounding.</summary>
    /// <example><code>var invoice = PurchaseOrderPricing.QuoteInvoice(order);</code></example>
    public static Result<Money> QuoteInvoice(PurchaseOrder order)
    {
        var quote = Quote(order);
        return quote.IsFailure || order.Offer is null
            ? quote
            : order.Offer.InvoiceRate.Convert(quote.Value, 2, MidpointRounding.ToEven);
    }
}

/// <summary>Protects submission with a reusable rule over the aggregate's current state.</summary>
/// <example><code>var allowed = Rule.Check(new PurchaseOrderCanSubmitRule(order));</code></example>
public sealed class PurchaseOrderCanSubmitRule(PurchaseOrder order) : RuleBase
{
    /// <summary>Gets the reason a submission is rejected.</summary>
    /// <example><code>var reason = rule.Message;</code></example>
    public override string Message => "Only a nonempty draft can be submitted.";

    /// <summary>Requires a draft with at least one line.</summary>
    /// <example><code>var result = rule.Execute();</code></example>
    public override Result Execute() => order is { Status: var status, Lines.Count: > 0 } && status == PurchaseOrderStatus.Draft
        ? Result.Success()
        : Result.Failure(this.Message);
}

/// <summary>Contains the supplier snapshot and EUR quote needed for submission eligibility.</summary>
/// <example><code>var context = new SupplierEligibilityContext(order.SupplierId, supplier.Terms, quote);</code></example>
public sealed record SupplierEligibilityContext(SupplierId SupplierId, SupplierTerms Terms, Money Quote);

/// <summary>Applies the supplier decision through the DevKit domain-policy contract.</summary>
/// <example><code>var decision = await DomainPolicies.ApplyAsync(context, new SupplierEligibilityPolicy());</code></example>
public sealed class SupplierEligibilityPolicy : DomainPolicyBase<SupplierEligibilityContext>
{
    /// <summary>Checks already loaded supplier facts without repository or network access.</summary>
    /// <example><code>var result = await policy.ApplyAsync(context);</code></example>
    public override Task<IResult> ApplyAsync(SupplierEligibilityContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var terms = context.Terms;
        var quote = context.Quote;
        var allowed = terms?.OrderLimitsEur is { } limits && terms.SupplierId == context.SupplierId && terms.IsActive &&
            quote is not null && quote.Currency == Currency.Euro && limits.Contains(quote.Amount);
        return Task.FromResult<IResult>(allowed
            ? Result.Success()
            : Result.Failure("The supplier does not allow this order total."));
    }
}

/// <summary>Selects purchase orders in a specified lifecycle state.</summary>
/// <example><code>var specification = new PurchaseOrdersByStatusSpecification(PurchaseOrderStatus.Draft);</code></example>
public sealed class PurchaseOrdersByStatusSpecification(PurchaseOrderStatus status)
    : Specification<PurchaseOrder>(order => order.Status == status);

/// <summary>Selects orders that reference one supplier.</summary>
/// <example><code>var specification = new PurchaseOrdersForSupplierSpecification(supplierId);</code></example>
public sealed class PurchaseOrdersForSupplierSpecification(SupplierId supplierId)
    : Specification<PurchaseOrder>(order => order.SupplierId == supplierId);
