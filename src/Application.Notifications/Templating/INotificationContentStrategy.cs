namespace BridgingIT.DevKit.Application.Notifications;

using BridgingIT.DevKit.Common;

/// <summary>Prepares content for one message type before validation and outbox admission.</summary>
/// <typeparam name="TMessage">The registered notification message type.</typeparam>
/// <example><code>INotificationContentStrategy&lt;EmailMessage&gt; strategy = new DefaultEmailContentStrategy();</code></example>
public interface INotificationContentStrategy<TMessage> where TMessage : class, INotificationMessage
{
    /// <summary>Prepares a detached message while preserving its identifier.</summary>
    /// <typeparam name="TModel">The model type of the template request.</typeparam>
    /// <param name="message">The detached message that can be prepared for storage.</param>
    /// <param name="request">The concrete template request, or null for supplied content.</param>
    /// <param name="culture">The normalized requested culture, or null to use the strategy default.</param>
    /// <param name="cancellationToken">Cancels preparation before the outbox commit.</param>
    /// <example><code>var result = await strategy.PrepareAsync(email, request, "de-DE", cancellationToken);</code></example>
    Task<Result<TMessage>> PrepareAsync<TModel>(
        TMessage message, NotificationTemplateRequest<TModel> request, string culture, CancellationToken cancellationToken);
}

/// <summary>Selects a content strategy for a registered message type from the resolver's dependencies.</summary>
/// <typeparam name="TMessage">The registered notification message type.</typeparam>
/// <example><code>email.WithContentResolver&lt;CustomEmailResolver&gt;();</code></example>
public interface INotificationContentStrategyResolver<TMessage> where TMessage : class, INotificationMessage
{
    /// <summary>Selects a strategy synchronously using the detached message and optional template request.</summary>
    /// <typeparam name="TModel">The model type of the template request.</typeparam>
    /// <param name="message">The detached message that will be prepared for storage.</param>
    /// <param name="request">The concrete template request, or null for supplied content.</param>
    /// <remarks>Select from the resolver's injected strategies. The selected strategy performs rendering and I/O.</remarks>
    /// <returns>The selected strategy, or a failure when the request cannot be prepared.</returns>
    /// <example><code>var selection = resolver.Resolve(email, request);</code></example>
    Result<INotificationContentStrategy<TMessage>> Resolve<TModel>(
        TMessage message, NotificationTemplateRequest<TModel> request);
}
