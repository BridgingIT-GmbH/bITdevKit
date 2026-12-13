namespace BridgingIT.DevKit.Application.Notifications;

/// <summary>Supplies a model and optional culture for a named notification template.</summary>
/// <typeparam name="TModel">The model contract, which must preserve the model's runtime type through JSON serialization.</typeparam>
/// <param name="TemplateName">The logical template name.</param>
/// <param name="Model">The data used to prepare the notification content.</param>
/// <param name="CultureOverride">The requested culture, or null to use the message or strategy default.</param>
/// <example><code>var request = new NotificationTemplateRequest&lt;Reservation&gt;("reservation-confirmation", reservation, "de-DE");</code></example>
public record NotificationTemplateRequest<TModel>(string TemplateName, TModel Model, string CultureOverride = null);

/// <summary>Requests a rendered subject and plain-text body for an email, with optional HTML.</summary>
/// <typeparam name="TModel">The model contract, which must preserve the model's runtime type through JSON serialization.</typeparam>
/// <param name="TemplateName">The logical email template name.</param>
/// <param name="Model">The data used to render the subject and bodies.</param>
/// <param name="CultureOverride">The requested culture, or null to use the message or strategy default.</param>
/// <param name="IncludeHtml">Whether to render and include an HTML body.</param>
/// <example><code>var request = new EmailTemplateRequest&lt;Reservation&gt;("reservation-confirmation", reservation, IncludeHtml: true);</code></example>
public sealed record EmailTemplateRequest<TModel>(
    string TemplateName, TModel Model, string CultureOverride = null, bool IncludeHtml = false)
    : NotificationTemplateRequest<TModel>(TemplateName, Model, CultureOverride);
