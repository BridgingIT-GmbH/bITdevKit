namespace BridgingIT.DevKit.Application.Notifications;

using BridgingIT.DevKit.Common;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using MimeKit;

/// <summary>Defines SMTP connection encryption.</summary>
/// <example><code>settings.ConnectionMode = SmtpConnectionMode.StartTls;</code></example>
public enum SmtpConnectionMode
{
    /// <summary>Requires STARTTLS before sending credentials or mail.</summary>
    StartTls,
    /// <summary>Uses TLS from the start of the connection.</summary>
    ImplicitTls,
    /// <summary>Uses an explicitly configured plaintext relay.</summary>
    Plaintext
}

/// <summary>Supplies a current OAuth2 access token for the configured SMTP identity.</summary>
/// <example><code>var token = await provider.GetAccessTokenAsync(cancellationToken);</code></example>
public interface INotificationSmtpTokenProvider
{
    /// <summary>Obtains an access token for the SMTP session.</summary>
    Task<string> GetAccessTokenAsync(CancellationToken cancellationToken);
}

/// <summary>Hands off queued email to the configured SMTP relay.</summary>
/// <example><code>var result = await transport.SendAsync(email, deliveryContext, cancellationToken);</code></example>
public sealed class SmtpNotificationTransport(
    SmtpSettings settings, Func<ISmtpClient> createClient, INotificationSmtpTokenProvider tokenProvider = null)
    : INotificationTransport<EmailMessage>, IHealthCheck
{
    /// <summary>Checks SMTP connectivity, TLS, and configured authentication without sending mail.</summary>
    /// <example><code>var result = await transport.CheckHealthAsync(context, cancellationToken);</code></example>
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var data = new Dictionary<string, object> { ["connection"] = HealthStatus.Unhealthy };
        try
        {
            using var client = createClient();
            await this.ConnectAsync(client, timeout.Token).WaitAsync(timeout.Token);
            data["connection"] = HealthStatus.Healthy;
            if (settings.UseOAuth2 || !string.IsNullOrEmpty(settings.Username))
            {
                data["authentication"] = HealthStatus.Unhealthy;
                await this.AuthenticateAsync(client, timeout.Token).WaitAsync(timeout.Token);
                data["authentication"] = HealthStatus.Healthy;
            }

            return HealthCheckResult.Healthy("The SMTP relay passed its checks.", data);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return HealthCheckResult.Unhealthy("The SMTP relay connection or authentication check failed.", data: data);
        }
    }

    /// <summary>Applies the sender default and validates an email snapshot.</summary>
    /// <example><code>var result = SmtpNotificationTransport.Prepare(email, settings);</code></example>
    public static Result Prepare(EmailMessage message, SmtpSettings settings)
    {
        if (message is null) return Result.Failure(new ValidationError("An email is required."));
        if (message.From is null)
        {
            message.From = new EmailAddress { Name = settings?.SenderName, Address = settings?.SenderAddress };
        }

        var recipients = Recipients(message).ToArray();
        if (!IsMailbox(message.From.Address) ||
            message.ReplyTo is not null && !IsMailbox(message.ReplyTo.Address) ||
            recipients.Length == 0 || recipients.Any(address => !IsMailbox(address)))
        {
            return Result.Failure(new ValidationError("The email requires a valid sender and at least one valid recipient."));
        }

        if (string.IsNullOrEmpty(message.TextBody) && string.IsNullOrEmpty(message.HtmlBody))
        {
            return Result.Failure(new ValidationError("The email requires a plain text or HTML body."));
        }

        var inline = message.InlineResources ?? [];
        if (inline.Count > 0 && string.IsNullOrEmpty(message.HtmlBody) ||
            inline.Any(part => part is null || string.IsNullOrWhiteSpace(part.ContentId)) ||
            inline.Select(part => part.ContentId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != inline.Count ||
            (message.Attachments ?? []).Concat(inline).Any(part =>
                part?.Content is null || string.IsNullOrWhiteSpace(part.FileName) || string.IsNullOrWhiteSpace(part.ContentType) ||
                !MimeKit.ContentType.TryParse(part.ContentType, out _)))
        {
            return Result.Failure(new ValidationError("Email resources require file names, media types and content. Inline resources require HTML and unique content IDs."));
        }

        if (message.Subject?.IndexOfAny(['\r', '\n']) >= 0 ||
            (message.Headers ?? []).Any(pair => !IsAllowedHeader(pair.Key) ||
                pair.Key.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-') ||
                pair.Value is null || pair.Value.IndexOfAny(['\r', '\n']) >= 0))
        {
            return Result.Failure(new ValidationError("The email contains an invalid subject or custom header."));
        }

        return Result.Success();
    }

    /// <summary>Builds the MIME email used for every delivery attempt.</summary>
    /// <example><code>using var mime = SmtpNotificationTransport.CreateMessage(email, messageId);</code></example>
    public static MimeMessage CreateMessage(EmailMessage email, string internetMessageId)
    {
        var message = new MimeMessage { Subject = email.Subject ?? string.Empty, MessageId = internetMessageId };
        message.From.Add(new MailboxAddress(email.From.Name ?? string.Empty, MailboxAddress.Parse(email.From.Address).Address));
        if (email.ReplyTo is { } replyTo)
        {
            message.ReplyTo.Add(new MailboxAddress(replyTo.Name ?? string.Empty, MailboxAddress.Parse(replyTo.Address).Address));
        }

        message.To.AddRange((email.To ?? []).Select(address => MailboxAddress.Parse(address)));
        message.Cc.AddRange((email.CC ?? []).Select(address => MailboxAddress.Parse(address)));
        message.Bcc.AddRange((email.BCC ?? []).Select(address => MailboxAddress.Parse(address)));
        message.Importance = email.Priority switch
        {
            EmailMessagePriority.High => MessageImportance.High,
            EmailMessagePriority.Low => MessageImportance.Low,
            _ => MessageImportance.Normal
        };

        foreach (var header in email.Headers ?? [])
        {
            message.Headers.Add(header.Key, header.Value);
        }

        var body = new BodyBuilder { TextBody = email.TextBody, HtmlBody = email.HtmlBody };
        foreach (var attachment in email.Attachments ?? [])
        {
            body.Attachments.Add(attachment.FileName, attachment.Content, MimeKit.ContentType.Parse(attachment.ContentType));
        }

        foreach (var resource in email.InlineResources ?? [])
        {
            var part = body.LinkedResources.Add(resource.FileName, resource.Content, MimeKit.ContentType.Parse(resource.ContentType));
            part.ContentId = resource.ContentId;
        }

        message.Body = body.ToMessageBody();
        return message;
    }

    /// <inheritdoc />
    public async Task<NotificationDeliveryOutcome> SendAsync(
        EmailMessage email, NotificationDeliveryContext context, CancellationToken cancellationToken)
    {
        using var message = CreateMessage(email, context.InternetMessageId);
        using var client = createClient();
        var request = new RecipientTrackingRequest(message,
            settings.EnvelopeSender is null ? message.From.Mailboxes.First() : MailboxAddress.Parse(settings.EnvelopeSender),
            Recipients(email).Select(address => MailboxAddress.Parse(address)).DistinctBy(address => address.Address, StringComparer.OrdinalIgnoreCase));
        var sending = false;
        try
        {
            await this.ConnectAsync(client, cancellationToken);
            await this.AuthenticateAsync(client, cancellationToken);

            sending = true;
            var result = await client.SendAsync(request, cancellationToken);
            var disposition = result.AcceptedRecipients.Count == 0
                ? request.HadTemporaryRejection ? NotificationTransportDisposition.Retryable : NotificationTransportDisposition.PermanentFailure
                : result.RejectedRecipients.Count > 0 ? NotificationTransportDisposition.PartiallyAccepted : NotificationTransportDisposition.Accepted;
            return new(disposition, AcceptedRecipients: result.AcceptedRecipients.Count, RejectedRecipients: result.RejectedRecipients.Count);
        }
        catch (SmtpCommandException exception)
        {
            return new((int)exception.StatusCode is >= 400 and < 500 || request.HadTemporaryRejection && request.Accepted == 0
                ? NotificationTransportDisposition.Retryable : NotificationTransportDisposition.PermanentFailure, "smtp-rejected");
        }
        catch (MailKit.Security.AuthenticationException)
        {
            return new(NotificationTransportDisposition.PermanentFailure, "smtp-authentication");
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return sending
                ? new(NotificationTransportDisposition.Unknown, "smtp-outcome-unconfirmed")
                : new(NotificationTransportDisposition.Retryable, "smtp-connection");
        }
        finally
        {
            if (client.IsConnected)
            {
                try { await client.DisconnectAsync(true, cancellationToken).WaitAsync(cancellationToken); }
                catch (Exception) { /* A disconnect failure cannot alter the SMTP transaction outcome. */ }
            }
        }
    }

    private Task ConnectAsync(ISmtpClient client, CancellationToken cancellationToken) =>
        client.ConnectAsync(settings.Host, settings.Port, settings.ConnectionMode switch
        {
            SmtpConnectionMode.ImplicitTls => SecureSocketOptions.SslOnConnect,
            SmtpConnectionMode.Plaintext => SecureSocketOptions.None,
            _ => SecureSocketOptions.StartTls
        }, cancellationToken);

    private async Task AuthenticateAsync(ISmtpClient client, CancellationToken cancellationToken)
    {
        if (settings.UseOAuth2)
        {
            var token = await tokenProvider.GetAccessTokenAsync(cancellationToken);
            await client.AuthenticateAsync(new SaslMechanismOAuth2(settings.Username, token), cancellationToken);
        }
        else if (!string.IsNullOrEmpty(settings.Username))
        {
            await client.AuthenticateAsync(settings.Username, settings.Password, cancellationToken);
        }
    }

    private static bool IsMailbox(string address) =>
        !string.IsNullOrWhiteSpace(address) && MailboxAddress.TryParse(address, out _);

    private static bool IsAllowedHeader(string name) =>
        name.StartsWith("X-", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("List-Unsubscribe", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("List-Unsubscribe-Post", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> Recipients(EmailMessage email) =>
        (email.To ?? []).Concat(email.CC ?? []).Concat(email.BCC ?? []);

    private sealed class RecipientTrackingRequest(MimeMessage message, MailboxAddress sender, IEnumerable<MailboxAddress> recipients)
        : SmtpSendRequest(message, sender, recipients)
    {
        public bool HadTemporaryRejection { get; private set; }

        public int Accepted { get; private set; }

        public override void OnRecipientAccepted(MailboxAddress recipient, SmtpResponse response) => this.Accepted++;

        public override void OnRecipientNotAccepted(MailboxAddress recipient, SmtpResponse response) =>
            this.HadTemporaryRejection |= (int)response.StatusCode is >= 400 and < 500;
    }
}
