namespace BridgingIT.DevKit.Application.Notifications;

/// <summary>Sends one claimed notification to its configured provider.</summary>
/// <example><code>var outcome = await transport.SendAsync(message, context, cancellationToken);</code></example>
public interface INotificationTransport<in TMessage> where TMessage : class, INotificationMessage
{
    /// <summary>Attempts delivery once and reports the provider outcome.</summary>
    /// <example><code>await transport.SendAsync(message, context, cancellationToken);</code></example>
    Task<NotificationDeliveryOutcome> SendAsync(
        TMessage message, NotificationDeliveryContext context, CancellationToken cancellationToken);
}

/// <summary>Identifies one outbox attempt for transport correlation.</summary>
/// <example><code>var context = new NotificationDeliveryContext(id, 1, null);</code></example>
/// <param name="MessageId">The stable notification ID.</param>
/// <param name="Attempt">The lifetime attempt count.</param>
/// <param name="InternetMessageId">The persisted MIME identifier for email.</param>
public sealed record NotificationDeliveryContext(Guid MessageId, int Attempt, string InternetMessageId);

/// <summary>Classifies the result of a transport call.</summary>
/// <example><code>return new NotificationDeliveryOutcome(NotificationTransportDisposition.Accepted);</code></example>
/// <param name="Disposition">The result classification.</param>
/// <param name="FailureCategory">A bounded, non-sensitive failure category.</param>
/// <param name="AcceptedRecipients">The number of accepted recipients, if applicable.</param>
/// <param name="RejectedRecipients">The number of rejected recipients, if applicable.</param>
public sealed record NotificationDeliveryOutcome(
    NotificationTransportDisposition Disposition,
    string FailureCategory = null,
    int? AcceptedRecipients = null,
    int? RejectedRecipients = null);

/// <summary>Defines the result of one provider attempt.</summary>
/// <example><code>var disposition = NotificationTransportDisposition.Accepted;</code></example>
public enum NotificationTransportDisposition
{
    /// <summary>The provider confirmed acceptance.</summary>
    Accepted,
    /// <summary>The provider confirmed acceptance for a subset of recipients.</summary>
    PartiallyAccepted,
    /// <summary>The provider declined this attempt temporarily.</summary>
    Retryable,
    /// <summary>The provider or adapter declined this attempt permanently.</summary>
    PermanentFailure,
    /// <summary>The provider outcome could not be established.</summary>
    Unknown
}
