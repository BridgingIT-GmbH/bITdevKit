namespace BridgingIT.DevKit.Application.Notifications;

using BridgingIT.DevKit.Common;

/// <summary>Uses the email's supplied subject and bodies for outbox admission.</summary>
/// <example><code>var strategy = new DefaultEmailContentStrategy();</code></example>
public sealed class DefaultEmailContentStrategy : INotificationContentStrategy<EmailMessage>
{
    /// <inheritdoc />
    /// <example><code>var result = await strategy.PrepareAsync&lt;object&gt;(email, null, null, cancellationToken);</code></example>
    public Task<Result<EmailMessage>> PrepareAsync<TModel>(
        EmailMessage message, NotificationTemplateRequest<TModel> request, string culture, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Result<EmailMessage>.Success(message));
    }
}

/// <summary>Applies validated template content to a detached email while preserving its envelope and attachments.</summary>
/// <param name="renderer">The host-provided email template strategy.</param>
/// <example><code>var strategy = new TemplatedEmailContentStrategy(renderer);</code></example>
public sealed class TemplatedEmailContentStrategy(IEmailTemplateContentStrategy renderer) : INotificationContentStrategy<EmailMessage>
{
    /// <inheritdoc />
    /// <example><code>var result = await strategy.PrepareAsync(email, request, "de-DE", cancellationToken);</code></example>
    public async Task<Result<EmailMessage>> PrepareAsync<TModel>(
        EmailMessage message, NotificationTemplateRequest<TModel> request, string culture, CancellationToken cancellationToken)
    {
        if (request is not EmailTemplateRequest<TModel> emailRequest)
            return Result<EmailMessage>.Failure(new ValidationError("An email template request is required."));

        var rendered = await renderer.RenderAsync(emailRequest, culture, cancellationToken).ConfigureAwait(false);
        if (rendered.IsFailure)
            return Result<EmailMessage>.Failure().WithErrors(rendered.Errors).WithMessages(rendered.Messages);

        var content = rendered.Value;
        if (string.IsNullOrWhiteSpace(content?.Subject))
            return Result<EmailMessage>.Failure(new ValidationError("The rendered email subject is required."));
        if (string.IsNullOrWhiteSpace(content.TextBody))
            return Result<EmailMessage>.Failure(new ValidationError("The rendered plain-text body is required."));
        if (emailRequest.IncludeHtml && string.IsNullOrWhiteSpace(content.HtmlBody))
            return Result<EmailMessage>.Failure(new ValidationError("The requested rendered HTML body is required."));

        message.Subject = content.Subject;
        message.TextBody = content.TextBody;
        message.HtmlBody = emailRequest.IncludeHtml ? content.HtmlBody : null;
        return Result<EmailMessage>.Success(message);
    }
}

/// <summary>Selects rendered content for a template request when an email renderer is configured.</summary>
/// <param name="supplied">The strategy that uses the submitted content.</param>
/// <param name="getTemplated">The optional factory that resolves the templated content strategy when a template is requested.</param>
/// <example><code>var resolver = new EmailContentStrategyResolver(new DefaultEmailContentStrategy());</code></example>
public sealed class EmailContentStrategyResolver(
    DefaultEmailContentStrategy supplied, Func<TemplatedEmailContentStrategy> getTemplated = null)
    : INotificationContentStrategyResolver<EmailMessage>
{
    /// <inheritdoc />
    /// <example><code>var selection = resolver.Resolve(email, request);</code></example>
    public Result<INotificationContentStrategy<EmailMessage>> Resolve<TModel>(
        EmailMessage message, NotificationTemplateRequest<TModel> request) =>
        Result<INotificationContentStrategy<EmailMessage>>.Success(
            request is EmailTemplateRequest<TModel> && getTemplated?.Invoke() is { } templated ? templated : supplied);
}
