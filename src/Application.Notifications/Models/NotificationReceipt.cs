namespace BridgingIT.DevKit.Application.Notifications;

/// <summary>Confirms a notification was committed to the outbox.</summary>
/// <example><code>var id = receipt.MessageId;</code></example>
/// <param name="MessageId">The notification ID.</param>
/// <param name="QueuedAtUtc">The original admission time.</param>
public sealed record NotificationReceipt(Guid MessageId, DateTimeOffset QueuedAtUtc);
