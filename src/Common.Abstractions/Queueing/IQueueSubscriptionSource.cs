// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Exposes queue subscriptions declared by one host without starting the broker or resolving handlers.</summary>
/// <example><code>var handlers = source.Subscriptions.Select(pair => pair.HandlerType);</code></example>
public interface IQueueSubscriptionSource
{
    /// <summary>Gets the message and handler types currently selected during service registration.</summary>
    /// <example><code>var subscription = source.Subscriptions.Single(pair => pair.MessageType == typeof(CustomerLanguageChangedQueueMessage));</code></example>
    IEnumerable<(Type MessageType, Type HandlerType)> Subscriptions { get; }
}
