namespace BridgingIT.DevKit.Application.UnitTests.Notifications;

using System.Net;
using System.Net.Sockets;
using BridgingIT.DevKit.Application.Notifications;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using MimeKit;
using NSubstitute;
using Shouldly;
using Xunit;

/// <summary>Verifies SMTP message creation, delivery outcomes, and relay probes.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~SmtpNotificationTransportTests</code></example>
public sealed class SmtpNotificationTransportTests
{
    /// <summary>Verifies a relay health check connects over the specified TLS mode without sending mail.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~CheckHealthAsync_ProbesRelayWithoutSending</code></example>
    [Theory]
    [InlineData(true, HealthStatus.Healthy)]
    [InlineData(false, HealthStatus.Unhealthy)]
    public async Task CheckHealthAsync_ProbesRelayWithoutSending(bool reachable, HealthStatus expected)
    {
        var client = Substitute.For<ISmtpClient>();
        client.ConnectAsync("relay.example.com", 465, SecureSocketOptions.SslOnConnect, Arg.Any<CancellationToken>())
            .Returns(_ => reachable ? Task.CompletedTask : Task.FromException(new IOException("private relay detail")));
        var sut = new SmtpNotificationTransport(
            new() { Host = "relay.example.com", Port = 465, ConnectionMode = SmtpConnectionMode.ImplicitTls }, () => client);

        var result = await sut.CheckHealthAsync(new HealthCheckContext());

        result.Status.ShouldBe(expected);
        result.Data["connection"].ShouldBe(expected);
        result.Data.ContainsKey("authentication").ShouldBeFalse();
        result.Exception.ShouldBeNull();
        await client.Received(1).ConnectAsync("relay.example.com", 465, SecureSocketOptions.SslOnConnect, Arg.Any<CancellationToken>());
        await client.DidNotReceive().SendAsync(Arg.Any<ISendRequest>(), Arg.Any<CancellationToken>());
        client.Received(1).Dispose();
    }

    /// <summary>Verifies both SMTP authentication methods affect health without exposing failure details.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~CheckHealthAsync_AuthenticatesWhenConfigured</code></example>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CheckHealthAsync_AuthenticatesWhenConfigured(bool useOAuth2, bool rejected)
    {
        var client = Substitute.For<ISmtpClient>();
        var tokens = Substitute.For<INotificationSmtpTokenProvider>();
        tokens.GetAccessTokenAsync(Arg.Any<CancellationToken>()).Returns("token");
        var authentication = rejected ? Task.FromException(new IOException("private auth detail")) : Task.CompletedTask;
        client.AuthenticateAsync("smtp-user", "smtp-password", Arg.Any<CancellationToken>()).Returns(authentication);
        client.AuthenticateAsync(Arg.Any<SaslMechanismOAuth2>(), Arg.Any<CancellationToken>()).Returns(authentication);
        var sut = new SmtpNotificationTransport(
            new() { Host = "relay.example.com", Username = "smtp-user", Password = "smtp-password", UseOAuth2 = useOAuth2 },
            () => client, tokens);

        var result = await sut.CheckHealthAsync(new HealthCheckContext());

        result.Status.ShouldBe(rejected ? HealthStatus.Unhealthy : HealthStatus.Healthy);
        result.Data["connection"].ShouldBe(HealthStatus.Healthy);
        result.Data["authentication"].ShouldBe(result.Status);
        result.Exception.ShouldBeNull();
        await client.Received(useOAuth2 ? 1 : 0).AuthenticateAsync(Arg.Any<SaslMechanismOAuth2>(), Arg.Any<CancellationToken>());
        await client.Received(useOAuth2 ? 0 : 1).AuthenticateAsync("smtp-user", "smtp-password", Arg.Any<CancellationToken>());
        await client.DidNotReceive().SendAsync(Arg.Any<ISendRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Build_DetachesCollectionsAndBuildsAlternativeRelatedAndMixedParts()
    {
        var bytes = new byte[] { 1, 2 };
        var builder = EmailMessage.Create().To("one@example.com").To("two@example.com")
            .Cc("copy@example.com").Bcc("blind@example.com").ReplyTo("help@example.com")
            .Header("X-Reference", "reservation").Priority(EmailMessagePriority.High).TextBody("Ready")
            .HtmlBody("<p>Ready</p><img src=\"cid:logo@example.com\">")
            .AddAttachment("reservation.pdf", bytes, "application/pdf")
            .AddInlineResource("logo@example.com", "logo.png", bytes, "image/png");
        var email = builder.Build();
        bytes[0] = 9;
        email.Attachments[0].Content[0] = 7;
        builder.To("three@example.com").Build().Attachments[0].Content[0].ShouldBe((byte)1);
        email.To.Count.ShouldBe(2);

        var settings = new SmtpSettings().Sender("Reservations", "reserve@example.com");
        SmtpNotificationTransport.Prepare(email, settings).IsSuccess.ShouldBeTrue();
        using var sut = SmtpNotificationTransport.CreateMessage(email, "stable@example.com");

        sut.MessageId.ShouldBe("stable@example.com");
        sut.TextBody.ShouldBe("Ready");
        sut.HtmlBody.ShouldContain("cid:logo@example.com");
        sut.To.Count.ShouldBe(2);
        sut.Cc.Mailboxes.Single().Address.ShouldBe("copy@example.com");
        sut.Bcc.Mailboxes.Single().Address.ShouldBe("blind@example.com");
        sut.ReplyTo.Mailboxes.Single().Address.ShouldBe("help@example.com");
        sut.Headers["X-Reference"].ShouldBe("reservation");
        sut.Body.ShouldBeOfType<Multipart>().ContentType.MediaSubtype.ShouldBe("mixed");
        sut.BodyParts.ShouldContain(entity => entity.ContentId == "logo@example.com");
        sut.Attachments.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Send_PreservesPartialAcceptanceWhenDisconnectFails()
    {
        var sender = MailboxAddress.Parse("reserve@example.com");
        var recipient = MailboxAddress.Parse("reader@example.com");
        var rejected = MailboxAddress.Parse("other@example.com");
        var smtp = Substitute.For<ISmtpClient>();
        var tokens = Substitute.For<INotificationSmtpTokenProvider>();
        tokens.GetAccessTokenAsync(Arg.Any<CancellationToken>()).Returns("token");
        smtp.IsConnected.Returns(true);
        smtp.DisconnectAsync(true, Arg.Any<CancellationToken>()).Returns(Task.FromException(new IOException("relay disconnected")));
        smtp.SendAsync(Arg.Any<ISendRequest>(), Arg.Any<CancellationToken>()).Returns(
            new SendResult("accepted", [recipient], [rejected]));
        var settings = new SmtpSettings
        {
            Host = "relay.example.com", Username = "smtp-user", UseOAuth2 = true, EnvelopeSender = "bounce@example.com"
        }.Sender(sender.Name, sender.Address);
        var mail = EmailMessage.Create().To(recipient.Address, rejected.Address).TextBody("Ready").Build();
        SmtpNotificationTransport.Prepare(mail, settings).IsSuccess.ShouldBeTrue();
        var sut = new SmtpNotificationTransport(settings, () => smtp, tokens);

        var outcome = await sut.SendAsync(mail, new(Guid.NewGuid(), 1, "stable@example.com"), CancellationToken.None);

        outcome.Disposition.ShouldBe(NotificationTransportDisposition.PartiallyAccepted);
        outcome.AcceptedRecipients.ShouldBe(1);
        outcome.RejectedRecipients.ShouldBe(1);
        await smtp.Received(1).ConnectAsync("relay.example.com", 587, SecureSocketOptions.StartTls, Arg.Any<CancellationToken>());
        await smtp.Received(1).AuthenticateAsync(Arg.Any<SaslMechanismOAuth2>(), Arg.Any<CancellationToken>());
        await smtp.Received(1).SendAsync(Arg.Is<ISendRequest>(request =>
            request.Sender.Address == "bounce@example.com" && request.Message.From.Mailboxes.First().Address == sender.Address &&
            request.Message.MessageId == "stable@example.com"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Send_WhenRelayDropsConnectionDuringData_ReusesNoSessionAndReturnsUnknown()
    {
        var smtp = Substitute.For<ISmtpClient>();
        smtp.SendAsync(Arg.Any<ISendRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<SendResult>(new IOException("unconfirmed")));
        var settings = new SmtpSettings
        {
            Host = "relay.example.com", ConnectionMode = SmtpConnectionMode.ImplicitTls, Port = 465
        }.Sender("Reservations", "reserve@example.com");
        var message = EmailMessage.Create().To("reader@example.com").TextBody("Ready").Build();
        SmtpNotificationTransport.Prepare(message, settings).IsSuccess.ShouldBeTrue();
        var sut = new SmtpNotificationTransport(settings, () => smtp);

        var outcome = await sut.SendAsync(message, new(Guid.NewGuid(), 1, "stable@example.com"), CancellationToken.None);

        outcome.Disposition.ShouldBe(NotificationTransportDisposition.Unknown);
        await smtp.Received(1).ConnectAsync("relay.example.com", 465, SecureSocketOptions.SslOnConnect, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true, NotificationTransportDisposition.PartiallyAccepted)]
    [InlineData(false, NotificationTransportDisposition.Retryable)]
    public async Task Send_ClassifiesActualRecipientReplies(bool acceptFirst, NotificationTransportDisposition expected)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = budget.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var script = RunRelayAsync(listener, acceptFirst, ct);
        var settings = new SmtpSettings
        {
            Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port, ConnectionMode = SmtpConnectionMode.Plaintext
        }.Sender("Reservations", "reserve@example.com");
        var email = EmailMessage.Create().To("first@example.com", "second@example.com").TextBody("Ready").Build();
        SmtpNotificationTransport.Prepare(email, settings).IsSuccess.ShouldBeTrue();
        var sut = new SmtpNotificationTransport(settings, () => new SmtpClient());

        var outcome = await sut.SendAsync(email, new(Guid.NewGuid(), 1, "stable@example.com"), ct);

        outcome.Disposition.ShouldBe(expected);
        (await script).ShouldBe(acceptFirst);
        if (acceptFirst)
        {
            outcome.AcceptedRecipients.ShouldBe(1);
            outcome.RejectedRecipients.ShouldBe(1);
        }
    }

    private static async Task<bool> RunRelayAsync(TcpListener listener, bool acceptFirst, CancellationToken ct)
    {
        using var client = await listener.AcceptTcpClientAsync(ct);
        await using var stream = client.GetStream();
        using var reader = new StreamReader(stream);
        await using var writer = new StreamWriter(stream) { NewLine = "\r\n", AutoFlush = true };
        await writer.WriteLineAsync("220 localhost ESMTP");
        var recipients = 0;
        var receivedData = false;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            switch (line.Split(' ', 2)[0])
            {
                case "RCPT":
                    var accepted = ++recipients == 1 && acceptFirst;
                    await writer.WriteLineAsync(accepted ? "250 Recipient accepted" : "450 Recipient unavailable");
                    break;
                case "DATA":
                    receivedData = true;
                    await writer.WriteLineAsync("354 Start mail input");
                    while (await reader.ReadLineAsync(ct) is { } data && data != ".")
                    {
                    }

                    await writer.WriteLineAsync("250 Message accepted");
                    break;
                case "QUIT":
                    await writer.WriteLineAsync("221 Closing connection");
                    return receivedData;
                case "EHLO":
                case "MAIL":
                case "RSET":
                    await writer.WriteLineAsync("250 localhost");
                    break;
                default:
                    await writer.WriteLineAsync("500 Unrecognized command");
                    break;
            }
        }

        return receivedData;
    }

    [Fact]
    public void Prepare_RejectsMalformedEnvelopeAndDuplicateInlineIds()
    {
        var settings = new SmtpSettings().Sender("Reservations", "reserve@example.com");
        var sut = EmailMessage.Create().To("reader@example.com").HtmlBody("<img src=\"cid:logo@example.com\">")
            .AddInlineResource("logo@example.com", "one.png", [1], "image/png")
            .AddInlineResource("logo@example.com", "two.png", [2], "image/png").Build();
        SmtpNotificationTransport.Prepare(sut, settings).IsFailure.ShouldBeTrue();
        sut.InlineResources.RemoveAt(1);
        sut.To[0] = "invalid recipient";
        SmtpNotificationTransport.Prepare(sut, settings).IsFailure.ShouldBeTrue();
        sut.To[0] = null;
        SmtpNotificationTransport.Prepare(sut, settings).IsFailure.ShouldBeTrue();
        sut.To[0] = "reader@example.com";
        sut.From = null;
        SmtpNotificationTransport.Prepare(sut, new SmtpSettings()).IsFailure.ShouldBeTrue();
    }
}
