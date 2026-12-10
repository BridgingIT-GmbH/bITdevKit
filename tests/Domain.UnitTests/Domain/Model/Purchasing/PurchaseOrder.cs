// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Fictional.Purchasing;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using Fictional.Catalog;

/// <summary>Controls the lifecycle and receipts for one EUR purchase order.</summary>
/// <example><code>var draft = PurchaseOrder.CreateDraft(PurchaseOrderId.Create(Guid.NewGuid()), supplierId);</code></example>
[TypedEntityId<Guid>]
public sealed partial class PurchaseOrder : AuditableAggregateRoot<PurchaseOrderId>, IConcurrency
{
    private readonly List<PurchaseOrderLine> lines = [];

    private PurchaseOrder() { }

    /// <summary>Gets or sets the persistence token protecting the order and its owned receipt balances.</summary>
    /// <example><code>var expectedVersion = order.ConcurrencyVersion;</code></example>
    public Guid ConcurrencyVersion { get; set; }

    /// <summary>Identifies the separate supplier aggregate for this order.</summary>
    /// <example><code>var supplierId = order.SupplierId;</code></example>
    public SupplierId SupplierId { get; private set; }

    /// <summary>Gets the current lifecycle state.</summary>
    /// <example><code>order.Status == PurchaseOrderStatus.Draft</code></example>
    public PurchaseOrderStatus Status { get; private set; } = PurchaseOrderStatus.Draft;

    /// <summary>Gets the reason recorded on rejection, if the order is still rejected.</summary>
    /// <example><code>var reason = order.RejectionReason;</code></example>
    public string RejectionReason { get; private set; }

    /// <summary>Gets the lines through a read-only view.</summary>
    /// <example><code>var line = order.Lines[0];</code></example>
    public IReadOnlyList<PurchaseOrderLine> Lines
    {
        get => this.lines.OrderBy(line => line.Position).ToArray();
        private set
        {
            this.lines.Clear();
            this.lines.AddRange(value ?? []);
        }
    }

    /// <summary>Creates an empty draft with a preassigned order ID and a supplier reference.</summary>
    /// <example><code>var draft = PurchaseOrder.CreateDraft(orderId, supplierId);</code></example>
    public static Result<PurchaseOrder> CreateDraft(PurchaseOrderId id, SupplierId supplierId) =>
        id is null || id.IsEmpty || supplierId is null || supplierId.IsEmpty
            ? Result<PurchaseOrder>.Failure("Assign an order ID and select a supplier.")
            : Result<PurchaseOrder>.Success(new PurchaseOrder { Id = id, SupplierId = supplierId });

    /// <summary>Replaces all draft lines after validating every proposed line.</summary>
    /// <example><code>order.ReplaceLines([new(lineId, CatalogItemId.Create("CAT-1024"), 2, 12.50m)]);</code></example>
    public Result ReplaceLines(IEnumerable<ProposedLine> proposed)
    {
        if (this.Status != PurchaseOrderStatus.Draft)
        {
            return Result.Failure("Only drafts can be edited.");
        }

        if (proposed is null)
        {
            return Result.Failure("Supply the proposed lines.");
        }

        var replacement = new List<PurchaseOrderLine>();
        var ids = new HashSet<PurchaseOrderLineId>();
        foreach (var line in proposed)
        {
            if (line is null)
            {
                return Result.Failure("Supply a proposal for every line.");
            }

            var quantity = OrderedQuantity.Create(line.Units);
            if (line.Id is null || line.Id.Value == Guid.Empty || !ids.Add(line.Id) ||
                string.IsNullOrWhiteSpace(line.CatalogItemId?.Value) ||
                quantity.IsFailure || line.UnitPriceEur < 0)
            {
                return Result.Failure("Each line needs a unique ID, catalog item, positive quantity, and nonnegative price.");
            }

            replacement.Add(new PurchaseOrderLine(line.Id, line.CatalogItemId, quantity.Value, line.UnitPriceEur, replacement.Count));
        }

        this.lines.Clear();
        this.lines.AddRange(replacement);
        return this.Record("Lines replaced");
    }

    /// <summary>Submits a nonempty draft.</summary>
    /// <example><code>var submission = order.Submit();</code></example>
    public Result Submit()
    {
        var allowed = Rule.Check(new PurchaseOrderCanSubmitRule(this), throwOnRuleFailure: false);
        return allowed.IsFailure ? allowed : this.Transition(PurchaseOrderStatus.Draft, PurchaseOrderStatus.Submitted);
    }

    /// <summary>Approves a submitted order.</summary>
    /// <example><code>var approval = order.Approve();</code></example>
    public Result Approve() => this.Transition(PurchaseOrderStatus.Submitted, PurchaseOrderStatus.Approved);

    /// <summary>Rejects a submitted order and records a reason.</summary>
    /// <example><code>order.Reject("Request an updated quote.");</code></example>
    public Result Reject(string reason)
    {
        if (this.Status != PurchaseOrderStatus.Submitted || string.IsNullOrWhiteSpace(reason))
        {
            return Result.Failure("Only submitted orders can be rejected, with a reason.");
        }

        this.RejectionReason = reason.Trim();
        this.Status = PurchaseOrderStatus.Rejected;
        return this.Record("Rejected");
    }

    /// <summary>Returns a rejected order to Draft for revision.</summary>
    /// <example><code>order.Revise();</code></example>
    public Result Revise()
    {
        if (this.Status != PurchaseOrderStatus.Rejected)
        {
            return Result.Failure("Only rejected orders can be revised.");
        }

        this.RejectionReason = null;
        return this.Transition(PurchaseOrderStatus.Rejected, PurchaseOrderStatus.Draft);
    }

    /// <summary>Posts a receipt against a line without exceeding its remaining quantity.</summary>
    /// <example><code>order.Receive(lineId, 1);</code></example>
    public Result Receive(PurchaseOrderLineId lineId, int units) =>
        this.Receive(NonEmptyList<ReceiptLine>.Create([new(lineId, units)]).Value);

    /// <summary>Validates an entire receipt before applying any quantities.</summary>
    /// <example><code>order.Receive(NonEmptyList&lt;ReceiptLine&gt;.Create([new(lineId, 1)]).Value);</code></example>
    public Result Receive(NonEmptyList<ReceiptLine> receipt)
    {
        if (receipt is null || (this.Status != PurchaseOrderStatus.Approved &&
            this.Status != PurchaseOrderStatus.PartiallyReceived))
        {
            return Result.Failure("Supply a receipt for an approved or partially received order.");
        }

        var updates = new List<(PurchaseOrderLine Line, int Units)>(receipt.Count);
        var ids = new HashSet<PurchaseOrderLineId>();
        foreach (var entry in receipt)
        {
            if (entry?.LineId is null || !ids.Add(entry.LineId))
            {
                return Result.Failure("Each receipt entry requires a distinct order line.");
            }

            var line = this.lines.Find(item => item.Id == entry.LineId);
            if (line is null || entry.Units <= 0 || entry.Units > line.RemainingUnits)
            {
                return Result.Failure("Receipt quantities must fit the remaining balance on each order line.");
            }

            updates.Add((line, entry.Units));
        }

        foreach (var (line, units) in updates)
        {
            line.Receive(units);
        }

        this.Status = this.lines.All(item => item.RemainingUnits == 0)
            ? PurchaseOrderStatus.Received
            : PurchaseOrderStatus.PartiallyReceived;
        this.DomainEvents.Register(updates.Select(update =>
            new PurchaseOrderReceiptPosted(this.Id, update.Line.Id, update.Units)));
        return Result.Success();
    }

    /// <summary>Cancels a draft, submitted, approved, or rejected order before receipts begin.</summary>
    /// <example><code>var cancellation = order.Cancel();</code></example>
    public Result Cancel()
    {
        if (this.Status == PurchaseOrderStatus.PartiallyReceived || this.Status == PurchaseOrderStatus.Received ||
            this.Status == PurchaseOrderStatus.Cancelled)
        {
            return Result.Failure("Only open orders without receipts can be cancelled.");
        }

        this.RejectionReason = null;
        this.Status = PurchaseOrderStatus.Cancelled;
        return this.Record("Cancelled");
    }

    private Result Transition(PurchaseOrderStatus expected, PurchaseOrderStatus next)
    {
        if (this.Status != expected)
        {
            return Result.Failure($"Expected {expected.Value}.");
        }

        this.Status = next;
        return this.Record(next.Value);
    }

    private Result Record(string action)
    {
        this.DomainEvents.Register(new PurchaseOrderChanged(this.Id, action));
        return Result.Success();
    }
}
