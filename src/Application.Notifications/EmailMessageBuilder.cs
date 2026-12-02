namespace BridgingIT.DevKit.Application.Notifications;

/// <summary>Composes an email with independent body alternatives and resources.</summary>
/// <example><code>var mail = EmailMessage.Create().To("ops@example.com").Subject("Ready").TextBody("Ready").Build();</code></example>
public sealed class EmailMessageBuilder
{
    private readonly EmailMessage message = new();

    /// <summary>Sets the durable notification ID.</summary>
    /// <example><code>builder.Id(id);</code></example>
    public EmailMessageBuilder Id(Guid id) { this.message.Id = id; return this; }

    /// <summary>Appends primary recipients.</summary>
    /// <example><code>builder.To("ops@example.com");</code></example>
    public EmailMessageBuilder To(params string[] addresses) { this.message.To.AddRange(addresses); return this; }

    /// <summary>Appends carbon-copy recipients.</summary>
    /// <example><code>builder.Cc("audit@example.com");</code></example>
    public EmailMessageBuilder Cc(params string[] addresses) { this.message.CC.AddRange(addresses); return this; }

    /// <summary>Appends blind-carbon-copy recipients.</summary>
    /// <example><code>builder.Bcc("records@example.com");</code></example>
    public EmailMessageBuilder Bcc(params string[] addresses) { this.message.BCC.AddRange(addresses); return this; }

    /// <summary>Sets the subject line.</summary>
    /// <example><code>builder.Subject("Reservation confirmed");</code></example>
    public EmailMessageBuilder Subject(string subject) { this.message.Subject = subject; return this; }

    /// <summary>Sets the plain text body.</summary>
    /// <example><code>builder.TextBody("Your reservation is ready.");</code></example>
    public EmailMessageBuilder TextBody(string body) { this.message.TextBody = body; return this; }

    /// <summary>Sets the HTML body.</summary>
    /// <example><code>builder.HtmlBody("&lt;p&gt;Ready&lt;/p&gt;");</code></example>
    public EmailMessageBuilder HtmlBody(string body) { this.message.HtmlBody = body; return this; }

    /// <summary>Sets the visible sender.</summary>
    /// <example><code>builder.From("desk@example.com", "Reservations");</code></example>
    public EmailMessageBuilder From(string address, string name = null)
    {
        this.message.From = new EmailAddress { Address = address, Name = name };
        return this;
    }

    /// <summary>Sets the reply-to address.</summary>
    /// <example><code>builder.ReplyTo("help@example.com");</code></example>
    public EmailMessageBuilder ReplyTo(string address, string name = null)
    {
        this.message.ReplyTo = new EmailAddress { Address = address, Name = name };
        return this;
    }

    /// <summary>Sets a custom header.</summary>
    /// <example><code>builder.Header("X-Reference", "reservation");</code></example>
    public EmailMessageBuilder Header(string name, string value) { this.message.Headers[name] = value; return this; }

    /// <summary>Sets the email priority.</summary>
    /// <example><code>builder.Priority(EmailMessagePriority.High);</code></example>
    public EmailMessageBuilder Priority(EmailMessagePriority priority) { this.message.Priority = priority; return this; }

    /// <summary>Adds a downloadable file.</summary>
    /// <example><code>builder.AddAttachment("receipt.pdf", bytes, "application/pdf");</code></example>
    public EmailMessageBuilder AddAttachment(string fileName, byte[] content, string contentType = "application/octet-stream")
    {
        this.message.Attachments.Add(new EmailAttachment { FileName = fileName, ContentType = contentType, Content = content?.ToArray() });
        return this;
    }

    /// <summary>Adds a file that the HTML body refers to by content ID.</summary>
    /// <example><code>builder.AddInlineResource("logo", "logo.png", bytes, "image/png");</code></example>
    public EmailMessageBuilder AddInlineResource(string contentId, string fileName, byte[] content, string contentType)
    {
        this.message.InlineResources.Add(new EmailAttachment
        {
            ContentId = contentId, FileName = fileName, ContentType = contentType, Content = content?.ToArray()
        });
        return this;
    }

    /// <summary>Copies the composed email so further builder edits cannot change it.</summary>
    /// <example><code>var message = builder.Build();</code></example>
    public EmailMessage Build() => new()
    {
        Id = this.message.Id,
        To = [.. this.message.To],
        CC = [.. this.message.CC],
        BCC = [.. this.message.BCC],
        Subject = this.message.Subject,
        TextBody = this.message.TextBody,
        HtmlBody = this.message.HtmlBody,
        From = Copy(this.message.From),
        ReplyTo = Copy(this.message.ReplyTo),
        Headers = new(this.message.Headers),
        Priority = this.message.Priority,
        Attachments = this.message.Attachments.Select(Copy).ToList(),
        InlineResources = this.message.InlineResources.Select(Copy).ToList()
    };

    private static EmailAddress Copy(EmailAddress value) =>
        value is null ? null : new() { Address = value.Address, Name = value.Name };

    private static EmailAttachment Copy(EmailAttachment value) => new()
    {
        ContentId = value.ContentId, FileName = value.FileName, ContentType = value.ContentType,
        Content = value.Content?.ToArray()
    };
}
