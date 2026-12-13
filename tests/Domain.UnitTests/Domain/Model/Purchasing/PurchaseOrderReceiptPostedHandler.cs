// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Fictional.Purchasing.Application;

using BridgingIT.DevKit.Domain;
using Microsoft.Extensions.Logging;

/// <summary>Defines an application port for recording received units outside the order aggregate.</summary>
/// <example><code>await journal.RecordAsync(eventId, orderId, lineId, 1, cancellationToken);</code></example>
public interface IReceiptJournal
{
    /// <summary>Records a receipt once per event ID, allowing safe redelivery by the publisher.</summary>
    /// <example><code>await journal.RecordAsync(receipt.EventId, receipt.OrderId, receipt.LineId, receipt.Units, cancellationToken);</code></example>
    Task RecordAsync(Guid eventId, PurchaseOrderId orderId, PurchaseOrderLineId lineId, int units, CancellationToken cancellationToken);
}

/// <summary>Passes a recorded receipt fact to an application service after the order is persisted.</summary>
/// <example><code>var handler = new PurchaseOrderReceiptPostedHandler(loggerFactory, journal);</code></example>
public sealed class PurchaseOrderReceiptPostedHandler(ILoggerFactory loggerFactory, IReceiptJournal journal)
    : DomainEventHandlerBase<PurchaseOrderReceiptPosted>(loggerFactory)
{
    /// <summary>Accepts the order's receipt events.</summary>
    /// <example><code>var supported = handler.CanHandle(receipt);</code></example>
    public override bool CanHandle(PurchaseOrderReceiptPosted notification) => notification is not null;

    /// <summary>Records the event through an application port without changing the source order.</summary>
    /// <example><code>await handler.Process(receipt, cancellationToken);</code></example>
    public override Task Process(PurchaseOrderReceiptPosted notification, CancellationToken cancellationToken) =>
        journal.RecordAsync(notification.EventId, notification.OrderId, notification.LineId, notification.Units, cancellationToken);
}
