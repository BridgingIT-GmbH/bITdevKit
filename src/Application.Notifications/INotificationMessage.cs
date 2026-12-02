namespace BridgingIT.DevKit.Application.Notifications;

using System;

/// <summary>
/// Represents a notification message that can be persisted to the notification outbox.
/// </summary>
/// <example>
/// <code>
/// var message = new EmailMessage
/// {
///     Id = Guid.NewGuid(),
///     To = ["alice@example.com"],
///     Subject = "Todo created",
///     TextBody = "Your todo item is ready."
/// };
/// </code>
/// </example>
public interface INotificationMessage
{
    /// <summary>
    /// Gets the stable message identifier used by storage providers and outbox workers.
    /// </summary>
    Guid Id { get; }
}
