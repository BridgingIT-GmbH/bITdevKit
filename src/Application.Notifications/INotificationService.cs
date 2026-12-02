namespace BridgingIT.DevKit.Application.Notifications;

using BridgingIT.DevKit.Common;

/// <summary>Submits one typed notification and reads its durable delivery state.</summary>
/// <example><code>var result = await notifications.QueueAsync(message, cancellationToken);</code></example>
public interface INotificationService<TMessage> where TMessage : class, INotificationMessage
{
    /// <summary>Commits a notification and its delivery window to the outbox.</summary>
    /// <example><code>await notifications.QueueAsync(message, new(NotBeforeUtc: start), cancellationToken);</code></example>
    Task<Result<NotificationReceipt>> QueueAsync(
        TMessage message, NotificationQueueOptions options = null, CancellationToken cancellationToken = default);

    /// <summary>Commits a notification using the default delivery window.</summary>
    /// <example><code>await notifications.QueueAsync(message, cancellationToken);</code></example>
    Task<Result<NotificationReceipt>> QueueAsync(TMessage message, CancellationToken cancellationToken) =>
        this.QueueAsync(message, null, cancellationToken);

    /// <summary>Reads delivery metadata for an ID of this message type.</summary>
    /// <example><code>await notifications.GetStatusAsync(messageId, cancellationToken);</code></example>
    Task<Result<NotificationStatus>> GetStatusAsync(Guid messageId, CancellationToken cancellationToken = default);

    /// <summary>Stops pending delivery of this type and preserves an unknown outcome that triggered an automatic retry.</summary>
    /// <example><code>await notifications.CancelAsync(messageId, cancellationToken);</code></example>
    Task<Result> CancelAsync(Guid messageId, CancellationToken cancellationToken = default);
}
