namespace BridgingIT.DevKit.Application.UnitTests.Notifications;

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BridgingIT.DevKit.Application.Notifications;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using MimeKit;

/// <summary>Exercises the SMTP relay boundary with managed credentials and passive readiness.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ManagedSmtpTests</code></example>
[Trait("IntegrationPhase", "09")]
public sealed class ManagedSmtpTests
{
    /// <summary>Observes the certificate on two real TLS sessions and checks that no lease survives a send.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~SendAsync_RotatedCertificate</code></example>
    [Fact]
    public async Task SendAsync_RotatedCertificate_PresentsCurrentGenerationOnNewConnections()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var server = CreateCertificate("localhost");
        using var first = CreateCertificate("client-one");
        using var second = CreateCertificate("client-two");
        var current = first;
        var services = new ServiceCollection().AddLogging();
        services.AddCertificates(certificates => certificates.Add("relay", certificate => certificate
            .FromFactory((_, _) => Task.FromResult(Result<X509Certificate2>.Success(current)), poll: true)
            .WithOwnership(CertificateOwnership.Borrowed).OnDemand()));
        services.AddNotifications(null, notifications => notifications.AddEmail(email => email
            .WithSmtpSettings(settings =>
            {
                settings.Host = "127.0.0.1";
                settings.Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                settings.ConnectionMode = SmtpConnectionMode.ImplicitTls;
            })
            .WithSmtpClient(_ => new CertificateSmtpClient
            {
                ServerCertificateValidationCallback = (_, peer, _, _) => peer.GetCertHashString() == server.Thumbprint
            })
            .WithClientCertificate("relay")));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<SmtpNotificationTransport>();
        var status = provider.GetRequiredService<ICertificateStatusProvider>();

        foreach (var certificate in new[] { first, second })
        {
            if (certificate == second)
            {
                current = second;
                (await provider.GetRequiredService<ICertificateOperations>().ReloadAsync("relay", budget.Token)).IsSuccess.ShouldBeTrue();
            }

            var relay = ReceiveAsync(listener, server, budget.Token);
            var outcome = await SendAsync(sut, budget.Token);

            outcome.Disposition.ShouldBe(NotificationTransportDisposition.Accepted);
            (await relay).ShouldBe(certificate.Thumbprint);
            status.GetStatus("relay").Value.ActiveLeases.ShouldBe(0);
        }

        var noChallenge = ReceiveAsync(listener, server, budget.Token, requestCertificate: false);
        (await SendAsync(sut, budget.Token)).Disposition.ShouldBe(NotificationTransportDisposition.PermanentFailure);
        (await noChallenge).ShouldBeNull();
        (await sut.CheckHealthAsync(new())).Status.ShouldBe(HealthStatus.Unhealthy);
        status.GetStatus("relay").Value.ActiveLeases.ShouldBe(0);
    }

    /// <summary>Verifies that password lookups occur only for sessions and local failures leave the last relay outcome intact.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~CheckHealthAsync_ObservedAuthentication</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CheckHealthAsync_ObservedAuthentication_PersistsAcrossScopesAndMissingSecrets(bool accepted)
    {
        var smtp = CreateClient();
        var secrets = Substitute.For<ISecretProvider>();
        secrets.GetAsync("password", Arg.Any<CancellationToken>()).Returns(
            Result<SecretValue>.Success(new SecretValue(SecretRecord.FromText("password", "exact password "))),
            Result<SecretValue>.Failure(new IntegrationError("Missing", "private detail")));
        smtp.AuthenticateAsync("sender", "exact password ", Arg.Any<CancellationToken>())
            .Returns(accepted ? Task.CompletedTask : Task.FromException(new MailKit.Security.AuthenticationException("private detail")));
        var services = CreateServices(smtp, email => email.WithPasswordFromSecret("password"));
        services.AddSingleton(secrets);
        await using var provider = services.BuildServiceProvider();
        provider.GetServices<SecretConsumer>().ShouldContain(new SecretConsumer("password", "Notifications", "SMTP"));
        var sut = provider.GetRequiredService<HealthCheckService>();

        (await ReadHealthAsync(sut)).Data["email.authentication"].ShouldBe("Not tested");
        secrets.ReceivedCalls().ShouldBeEmpty();
        await using (var scope = provider.CreateAsyncScope())
        {
            var transport = scope.ServiceProvider.GetRequiredService<SmtpNotificationTransport>();
            var result = await transport.TestAuthenticationAsync();
            result.Status.ShouldBe(accepted ? HealthStatus.Healthy : HealthStatus.Unhealthy);
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var transport = scope.ServiceProvider.GetRequiredService<SmtpNotificationTransport>();
            var delivery = await SendAsync(transport);
            delivery.Disposition.ShouldBe(NotificationTransportDisposition.Retryable);
            delivery.ToString().ShouldNotContain("private detail");
        }

        var health = await ReadHealthAsync(sut);
        health.Data["email.authentication"].ShouldBe(accepted ? "Healthy" : "Unhealthy");
        health.Data["outbox.status"].ShouldBe("Healthy");
        await secrets.Received(2).GetAsync("password", Arg.Any<CancellationToken>());
        await smtp.Received(1).AuthenticateAsync("sender", "exact password ", Arg.Any<CancellationToken>());
        await smtp.DidNotReceive().SendAsync(Arg.Any<ISendRequest>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Verifies that the existing customer provider wins and a managed transport acquires no credentials during readiness.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~WithAccessToken_CustomerProvider</code></example>
    [Fact]
    public async Task WithAccessToken_CustomerProvider_PreservesProviderAndSkipsReadinessIo()
    {
        var smtp = CreateClient();
        var tokens = Substitute.For<IAccessTokenProvider>();
        var certificates = Substitute.For<ICertificateProvider>();
        var customer = Substitute.For<INotificationSmtpTokenProvider>();
        customer.GetAccessTokenAsync(Arg.Any<CancellationToken>()).Returns("custom-token");
        var services = new ServiceCollection().AddLogging().AddSingleton(customer).AddSingleton(tokens).AddSingleton(certificates);
        services.AddNotifications(null, notifications => notifications.AddEmail(email => email.WithSmtpClient(_ => smtp)
            .WithSmtpSettings(settings => { settings.Host = "localhost"; settings.Username = "sender"; })
            .WithAccessToken("mail").WithClientCertificate("client")));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<SmtpNotificationTransport>();

        scope.ServiceProvider.GetRequiredService<INotificationSmtpTokenProvider>().ShouldBeSameAs(customer);
        (await sut.CheckHealthAsync(new())).Data["authentication"].ShouldBe("Not tested");
        (await ReadHealthAsync(provider.GetRequiredService<HealthCheckService>())).Data["email.authentication"].ShouldBe("Not tested");
        certificates.ReceivedCalls().ShouldBeEmpty();
        customer.ReceivedCalls().ShouldBeEmpty();
        tokens.ReceivedCalls().ShouldBeEmpty();
        smtp.ReceivedCalls().ShouldBeEmpty();

        certificates.GetAsync("client", Arg.Any<CancellationToken>()).Returns(Result<CertificateLease>.Failure());
        (await SendAsync(sut)).Disposition.ShouldBe(NotificationTransportDisposition.Retryable);
        customer.ReceivedCalls().ShouldBeEmpty();
        await smtp.DidNotReceive().SendAsync(Arg.Any<ISendRequest>(), Arg.Any<CancellationToken>());

        using var client = CreateCertificate("sender");
        var released = false;
        certificates.GetAsync("client", Arg.Any<CancellationToken>()).Returns(Result<CertificateLease>.Success(
            new CertificateLease("client", client, "test", 1, () => released = true)));
        (await SendAsync(sut)).Disposition.ShouldBe(NotificationTransportDisposition.Accepted);
        await customer.Received(1).GetAccessTokenAsync(Arg.Any<CancellationToken>());
        await smtp.Received(1).AuthenticateAsync(Arg.Any<SaslMechanismOAuth2>(), Arg.Any<CancellationToken>());
        tokens.ReceivedCalls().ShouldBeEmpty();
        released.ShouldBeTrue();
    }

    /// <summary>Verifies both relay configurations reject unavailable OAuth2 credentials before opening an SMTP session.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~SendAsync_TokenFailure</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SendAsync_TokenFailure_StopsBeforeConnection(bool requireAuthentication)
    {
        var smtp = CreateClient();
        var services = CreateServices(smtp, email => email.WithAccessToken("mail").RequireAuthentication(requireAuthentication));
        var reads = 0;
        services.AddAccessTokens(tokens => tokens.Add("mail", token => token.FromFactory((_, _) =>
        {
            reads++;
            return Task.FromResult(Result<AccessToken>.Failure(new IntegrationError("Missing", "private token detail")));
        })));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<SmtpNotificationTransport>();

        (await sut.CheckHealthAsync(new())).Data["authentication"].ShouldBe("Not tested");
        reads.ShouldBe(0);
        var outcome = await SendAsync(sut);

        reads.ShouldBe(1);
        outcome.Disposition.ShouldBe(NotificationTransportDisposition.Retryable);
        outcome.ToString().ShouldNotContain("private token detail");
        await smtp.DidNotReceive().ConnectAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<SecureSocketOptions>(), Arg.Any<CancellationToken>());
        await smtp.DidNotReceive().SendAsync(Arg.Any<ISendRequest>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Verifies that each session authenticates with the selected named token.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~SendAsync_NamedToken</code></example>
    [Fact]
    public async Task SendAsync_NamedToken_UsesOAuth2()
    {
        var smtp = CreateClient();
        var services = CreateServices(smtp, email => email.WithAccessToken("mail"));
        var tokens = Substitute.For<IAccessTokenProvider>();
        tokens.GetAsync("mail", Arg.Any<CancellationToken>()).Returns(Result<AccessToken>.Success(new AccessToken("access-token")));
        services.AddSingleton(tokens);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<SmtpNotificationTransport>();

        var outcome = await SendAsync(sut);

        outcome.Disposition.ShouldBe(NotificationTransportDisposition.Accepted);
        await smtp.Received(1).AuthenticateAsync(Arg.Any<SaslMechanismOAuth2>(), Arg.Any<CancellationToken>());
        await tokens.Received(1).GetAsync("mail", Arg.Any<CancellationToken>());
        (await ReadHealthAsync(provider.GetRequiredService<HealthCheckService>())).Data["email.authentication"].ShouldBe("Healthy");
    }

    /// <summary>A relay requiring authentication rejects an insecure issuer before attempting token acquisition.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~SendAsync_IncompatibleToken</code></example>
    [Fact]
    public async Task SendAsync_IncompatibleToken_BlocksDeliveryBeforeLookup()
    {
        var smtp = CreateClient();
        var services = CreateServices(smtp, email => email.WithAccessToken("mail").RequireAuthentication());
        var secrets = Substitute.For<ISecretProvider>();
        services.AddSingleton(secrets);
        services.AddAccessTokens(tokens => tokens.Add("mail", token => token.WithTokenEndpoint("http://mail.invalid/token")
            .WithClientId("mailer").WithClientSecretFromSecrets("mail-key")));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<SmtpNotificationTransport>();

        var outcome = await SendAsync(sut);

        outcome.Disposition.ShouldBe(NotificationTransportDisposition.PermanentFailure);
        (await sut.CheckHealthAsync(new())).Status.ShouldBe(HealthStatus.Unhealthy);
        await secrets.DidNotReceiveWithAnyArgs().GetAsync(default, default);
        smtp.ReceivedCalls().ShouldBeEmpty();
    }

    /// <summary>Preserves configured development passwords and stops delivery with required but empty credentials before opening a connection.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~SendAsync_BlankSecret</code></example>
    [Theory]
    [InlineData(true, "")]
    [InlineData(true, "   ")]
    [InlineData(false, "")]
    [InlineData(false, "   ")]
    public async Task SendAsync_BlankSecret_AppliesEffectivePolicy(bool requireAuthentication, string password)
    {
        var smtp = CreateClient();
        var services = CreateServices(smtp, email => email.WithPasswordFromSecret("password").RequireAuthentication(requireAuthentication));
        var secrets = Substitute.For<ISecretProvider>();
        secrets.GetAsync("password", Arg.Any<CancellationToken>()).Returns(
            Result<SecretValue>.Success(new SecretValue(SecretRecord.FromText("password", password))));
        services.AddSingleton(secrets);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<SmtpNotificationTransport>();

        var outcome = await SendAsync(sut);

        outcome.Disposition.ShouldBe(requireAuthentication ? NotificationTransportDisposition.Retryable : NotificationTransportDisposition.Accepted);
        await smtp.Received(requireAuthentication ? 0 : 1).AuthenticateAsync("sender", password, Arg.Any<CancellationToken>());
        await smtp.Received(requireAuthentication ? 0 : 1).ConnectAsync("localhost", 587, SecureSocketOptions.StartTls, Arg.Any<CancellationToken>());
    }

    /// <summary>Verifies the relay rejects plaintext, anonymous and blank credentials when authentication is required.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~SendAsync_RequiredAuthentication</code></example>
    [Theory]
    [InlineData(SmtpConnectionMode.StartTls, null, null)]
    [InlineData(SmtpConnectionMode.Plaintext, "sender", "secret")]
    [InlineData(SmtpConnectionMode.ImplicitTls, "sender", "  ")]
    public async Task SendAsync_RequiredAuthentication_RejectsInsecureRelay(SmtpConnectionMode mode, string username, string password)
    {
        var smtp = CreateClient();
        var services = CreateServices(smtp, email => email.RequireAuthentication().WithSmtpSettings(settings =>
        {
            settings.ConnectionMode = mode;
            settings.Credentials(username, password);
        }));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<SmtpNotificationTransport>();

        var outcome = await SendAsync(sut);

        outcome.Disposition.ShouldBe(NotificationTransportDisposition.PermanentFailure);
        (await sut.CheckHealthAsync(new())).Status.ShouldBe(HealthStatus.Unhealthy);
        smtp.ReceivedCalls().ShouldBeEmpty();
    }

    private static IServiceCollection CreateServices(ISmtpClient client, Action<SmtpNotificationBuilder> configure)
    {
        var services = new ServiceCollection().AddLogging();
        return services.AddNotifications(null, notifications => notifications.AddEmail(email =>
        {
            email.WithSmtpClient(_ => client).WithSmtpSettings(settings =>
            {
                settings.Host = "localhost";
                settings.Username = "sender";
            });
            configure(email);
        }));
    }

    private static Task<NotificationDeliveryOutcome> SendAsync(SmtpNotificationTransport sut, CancellationToken cancellationToken = default) =>
        sut.SendAsync(EmailMessage.Create().From("desk@example.com").To("guest@example.com").TextBody("Ready").Build(),
            new(Guid.NewGuid(), 1, "id@example.com"), cancellationToken);

    private static async Task<HealthReportEntry> ReadHealthAsync(HealthCheckService service) =>
        (await service.CheckHealthAsync(check => check.Name == "Notifications")).Entries["Notifications"];

    private static ISmtpClient CreateClient()
    {
        var client = Substitute.For<ISmtpClient>();
        client.IsSecure.Returns(true);
        client.SendAsync(Arg.Any<ISendRequest>(), Arg.Any<CancellationToken>())
            .Returns(new SendResult("accepted", [MailboxAddress.Parse("guest@example.com")], []));
        return client;
    }

    private static X509Certificate2 CreateCertificate(string name)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(40));
    }

    private static async Task<string> ReceiveAsync(
        TcpListener listener, X509Certificate2 server, CancellationToken cancellationToken, bool requestCertificate = true)
    {
        using var connection = await listener.AcceptTcpClientAsync(cancellationToken);
        await using var tls = new SslStream(connection.GetStream(), false, (_, certificate, _, _) => !requestCertificate || certificate is not null);
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = server, ClientCertificateRequired = requestCertificate, AllowTlsResume = false
        }, cancellationToken);
        var thumbprint = tls.RemoteCertificate?.GetCertHashString();
        using var reader = new StreamReader(tls);
        await using var writer = new StreamWriter(tls) { NewLine = "\r\n", AutoFlush = true };
        await writer.WriteLineAsync("220 localhost ESMTP");
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            switch (line.Split(' ', 2)[0])
            {
                case "DATA":
                    requestCertificate.ShouldBeTrue();
                    await writer.WriteLineAsync("354 Start mail input");
                    while (await reader.ReadLineAsync(cancellationToken) is { } data && data != ".")
                    {
                    }

                    await writer.WriteLineAsync("250 Message accepted");
                    break;
                case "QUIT":
                    await writer.WriteLineAsync("221 Closing connection");
                    return thumbprint;
                default:
                    await writer.WriteLineAsync("250 localhost");
                    break;
            }
        }

        throw new IOException("The SMTP session ended unexpectedly.");
    }
}
