namespace BridgingIT.DevKit.Application.Notifications;

using BridgingIT.DevKit.Common;

/// <summary>Queues an email using a template request and optional supplied fallback content.</summary>
/// <example><code>var receipt = await templatedEmails.QueueAsync(email, request, cancellationToken);</code></example>
public interface ITemplatedEmailService
{
    /// <summary>Commits the prepared email and its delivery window to the outbox.</summary>
    /// <typeparam name="TModel">The type of the model used by the email template.</typeparam>
    /// <param name="message">The email envelope and any supplied fallback content.</param>
    /// <param name="request">The template, model, and rendering options.</param>
    /// <param name="options">The delivery window, or null to make the email immediately eligible.</param>
    /// <param name="cancellationToken">Cancels admission before the outbox commit.</param>
    /// <example><code>var receipt = await templatedEmails.QueueAsync(email, request, options, cancellationToken);</code></example>
    Task<Result<NotificationReceipt>> QueueAsync<TModel>(
        EmailMessage message, EmailTemplateRequest<TModel> request, NotificationQueueOptions options,
        CancellationToken cancellationToken = default);
}

/// <summary>Provides convenience overloads for templated email submission.</summary>
/// <example><code>var receipt = await templatedEmails.QueueAsync(email, request, cancellationToken);</code></example>
public static class TemplatedEmailServiceExtensions
{
    /// <summary>Queues a templated email with the default delivery window.</summary>
    /// <example><code>var receipt = await templatedEmails.QueueAsync(email, request, cancellationToken);</code></example>
    public static Task<Result<NotificationReceipt>> QueueAsync<TModel>(
        this ITemplatedEmailService service, EmailMessage message, EmailTemplateRequest<TModel> request,
        CancellationToken cancellationToken = default) =>
        service.QueueAsync(message, request, null, cancellationToken);
}

/// <summary>Submits templated email through the shared notification admission service.</summary>
/// <param name="notifications">The scoped email admission service.</param>
/// <example><code>ITemplatedEmailService service = new TemplatedEmailService(notifications);</code></example>
public sealed class TemplatedEmailService(NotificationService<EmailMessage> notifications) : ITemplatedEmailService
{
    /// <inheritdoc />
    /// <example><code>var receipt = await service.QueueAsync(email, request, new NotificationQueueOptions(), cancellationToken);</code></example>
    public Task<Result<NotificationReceipt>> QueueAsync<TModel>(
        EmailMessage message, EmailTemplateRequest<TModel> request, NotificationQueueOptions options,
        CancellationToken cancellationToken = default) =>
        notifications.QueueTemplatedAsync(message, request, options, cancellationToken: cancellationToken);
}
