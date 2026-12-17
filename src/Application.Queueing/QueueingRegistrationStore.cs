namespace BridgingIT.DevKit.Application.Queueing;

using BridgingIT.DevKit.Common;

/// <summary>
/// Stores queue subscriptions collected from one or more <c>AddQueueing</c> calls.
/// </summary>
/// <example><code>var subscriptions = services.AddQueueing().RegistrationStore.Subscriptions;</code></example>
public class QueueingRegistrationStore : IQueueSubscriptionSource
{
    private readonly List<QueueSubscriptionRegistration> subscriptions = [];

    /// <summary>
    /// Gets the collected subscriptions.
    /// </summary>
    public IReadOnlyCollection<QueueSubscriptionRegistration> Subscriptions => this.subscriptions.AsReadOnly();

    /// <inheritdoc />
    IEnumerable<(Type MessageType, Type HandlerType)> IQueueSubscriptionSource.Subscriptions =>
        this.subscriptions.Select(item => (item.MessageType, item.HandlerType));

    /// <summary>
    /// Adds a queue subscription when it has not already been registered.
    /// </summary>
    /// <param name="messageType">The queued message type.</param>
    /// <param name="handlerType">The queue handler type.</param>
    public void Add(Type messageType, Type handlerType)
    {
        ArgumentNullException.ThrowIfNull(messageType);
        ArgumentNullException.ThrowIfNull(handlerType);

        if (this.subscriptions.Any(item => item.MessageType == messageType && item.HandlerType == handlerType))
        {
            return;
        }

        this.subscriptions.Add(new QueueSubscriptionRegistration(messageType, handlerType));
    }

    /// <summary>
    /// Removes a queue subscription when it has been registered.
    /// </summary>
    /// <param name="messageType">The queued message type.</param>
    /// <param name="handlerType">The queue handler type.</param>
    public void Remove(Type messageType, Type handlerType)
    {
        ArgumentNullException.ThrowIfNull(messageType);
        ArgumentNullException.ThrowIfNull(handlerType);

        this.subscriptions.RemoveAll(item => item.MessageType == messageType && item.HandlerType == handlerType);
    }
}

/// <summary>
/// Represents a collected queue subscription.
/// </summary>
/// <param name="MessageType">The queued message type.</param>
/// <param name="HandlerType">The queue handler type.</param>
public sealed record QueueSubscriptionRegistration(Type MessageType, Type HandlerType);
