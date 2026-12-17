// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Identifies a message and its subscribed handler in one application host at startup.</summary>
/// <param name="MessageType">The exact message type to which the handler subscribes.</param>
/// <param name="HandlerType">The concrete handler selected to receive the message.</param>
/// <remarks>The Messaging dashboard and module registry can inspect this pair without resolving the broker or handler.</remarks>
/// <example><code>var declared = provider.GetServices&lt;MessageSubscriptionRegistration&gt;();</code></example>
public sealed record MessageSubscriptionRegistration(Type MessageType, Type HandlerType);
