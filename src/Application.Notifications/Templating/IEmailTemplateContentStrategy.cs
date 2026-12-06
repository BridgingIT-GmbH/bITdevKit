namespace BridgingIT.DevKit.Application.Notifications;

using BridgingIT.DevKit.Common;

/// <summary>Renders email content from a template without access to the email envelope.</summary>
/// <example><code>email.WithTemplating&lt;ReservationEmailStrategy&gt;();</code></example>
public interface IEmailTemplateContentStrategy
{
    /// <summary>Renders the subject, plain-text body, and HTML when requested.</summary>
    /// <typeparam name="TModel">The model used by the email template.</typeparam>
    /// <param name="request">The logical template name, model, and email rendering options.</param>
    /// <param name="culture">The normalized culture for template selection and formatting, or null to use the strategy default.</param>
    /// <param name="cancellationToken">Cancels rendering before the outbox commit.</param>
    /// <example><code>var content = await strategy.RenderAsync(request, "de-DE", cancellationToken);</code></example>
    Task<Result<EmailTemplateContent>> RenderAsync<TModel>(
        EmailTemplateRequest<TModel> request, string culture, CancellationToken cancellationToken);
}

/// <summary>The content fields produced by an email template strategy.</summary>
/// <param name="Subject">The rendered subject.</param>
/// <param name="TextBody">The rendered plain-text body.</param>
/// <param name="HtmlBody">The rendered HTML body when requested.</param>
/// <example><code>var content = new EmailTemplateContent("Reservation confirmed", "Your reservation is ready.");</code></example>
public sealed record EmailTemplateContent(string Subject, string TextBody, string HtmlBody = null);
