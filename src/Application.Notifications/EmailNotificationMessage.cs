namespace BridgingIT.DevKit.Application.Notifications;

using System;
using System.Collections.Generic;

/// <summary>
/// Represents an email notification for durable SMTP delivery.
/// </summary>
/// <example>
/// <code>
/// var message = new EmailMessage
/// {
///     Id = Guid.NewGuid(),
///     To = ["alice@example.com"],
///     Subject = "Todo created",
///     TextBody = "A new todo item was assigned to you.",
///     From = new EmailAddress { Name = "Reservations", Address = "noreply@example.com" }
/// };
/// </code>
/// </example>
public class EmailMessage : INotificationMessage
{
    /// <summary>Starts composing an email notification.</summary>
    /// <example><code>var message = EmailMessage.Create().To("reader@example.com").TextBody("Ready").Build();</code></example>
    public static EmailMessageBuilder Create() => new();

    /// <summary>The optional culture used for email template selection and formatting.</summary>
    /// <example><code>message.Culture = "de-DE";</code></example>
    public string Culture { get; set; }

    /// <summary>The plain text body, including a fallback for HTML messages.</summary>
    /// <example><code>message.TextBody = "Your order is ready.";</code></example>
    public string TextBody { get; set; }

    /// <summary>The HTML body.</summary>
    /// <example><code>message.HtmlBody = "&lt;p&gt;Your order is ready.&lt;/p&gt;";</code></example>
    public string HtmlBody { get; set; }

    /// <summary>The resources referenced by content ID from the HTML body.</summary>
    /// <example><code>message.InlineResources.Add(resource);</code></example>
    public List<EmailAttachment> InlineResources { get; set; } = [];

    /// <summary>
    /// Gets or sets the message identifier.
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// Gets or sets the primary recipients.
    /// </summary>
    public List<string> To { get; set; } = [];

    /// <summary>
    /// Gets or sets the carbon-copy recipients.
    /// </summary>
    public List<string> CC { get; set; } = [];

    /// <summary>
    /// Gets or sets the blind-carbon-copy recipients.
    /// </summary>
    public List<string> BCC { get; set; } = [];

    /// <summary>
    /// Gets or sets the explicit sender identity. Falls back to <see cref="SmtpSettings" /> defaults when omitted.
    /// </summary>
    public EmailAddress From { get; set; }

    /// <summary>
    /// Gets or sets the reply-to identity.
    /// </summary>
    public EmailAddress ReplyTo { get; set; }

    /// <summary>
    /// Gets or sets the email subject line.
    /// </summary>
    public string Subject { get; set; }

    /// <summary>
    /// Gets or sets additional transport headers.
    /// </summary>
    public Dictionary<string, string> Headers { get; set; } = [];

    /// <summary>
    /// Gets or sets the message delivery priority.
    /// </summary>
    public EmailMessagePriority Priority { get; set; } = EmailMessagePriority.Normal;

    /// <summary>
    /// Gets or sets the attachments stored with the email.
    /// </summary>
    public List<EmailAttachment> Attachments { get; set; } = [];
}

/// <summary>
/// Represents an email address with an optional display name.
/// </summary>
/// <example><code>var sender = new EmailAddress { Address = "reserve@example.com", Name = "Reservations" };</code></example>
public class EmailAddress
{
    /// <summary>
    /// Gets or sets the display name.
    /// </summary>
    public string Name { get; set; }

    /// <summary>
    /// Gets or sets the email address.
    /// </summary>
    public string Address { get; set; }
}

/// <summary>
/// Represents an email attachment or embedded resource.
/// </summary>
/// <example><code>var part = new EmailAttachment { FileName = "receipt.pdf", ContentType = "application/pdf", Content = bytes };</code></example>
public class EmailAttachment
{
    /// <summary>
    /// Gets or sets the attachment file name.
    /// </summary>
    public string FileName { get; set; }

    /// <summary>
    /// Gets or sets the attachment media type.
    /// </summary>
    public string ContentType { get; set; }

    /// <summary>
    /// Gets or sets the attachment content bytes.
    /// </summary>
    public byte[] Content { get; set; }

    /// <summary>
    /// Gets or sets the content identifier for inline attachments.
    /// </summary>
    public string ContentId { get; set; }
}

/// <summary>
/// Defines the delivery priority for an email notification.
/// </summary>
public enum EmailMessagePriority
{
    /// <summary>
    /// Marks the message as high priority.
    /// </summary>
    High = 1,

    /// <summary>
    /// Marks the message as normal priority.
    /// </summary>
    Normal = 2,

    /// <summary>
    /// Marks the message as low priority.
    /// </summary>
    Low = 3
}
