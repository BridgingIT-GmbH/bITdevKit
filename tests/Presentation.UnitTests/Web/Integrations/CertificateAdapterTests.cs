// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Integrations;

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using BridgingIT.DevKit.Presentation.Web;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

/// <summary>Exercises certificate rotation through Kestrel, JWT bearer validation and the persisted key ring.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~CertificateAdapterTests</code></example>
[Trait("IntegrationPhase", "09")]
public sealed class CertificateAdapterTests
{
    private const string Issuer = "https://issuer.example.com";
    private const string Audience = "reservations";

    /// <summary>Validation must yield to the caller while a named certificate is loading, including after a restart.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ValidateTokenAsync_ColdCertificate</code></example>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ValidateTokenAsync_ColdCertificate_YieldsAndChecksRevocation(bool historical, bool revoke)
    {
        // Arrange
        using var certificate = CreateCertificate();
        using var current = CreateCertificate();
        var token = SignWithId(certificate, certificate.Thumbprint);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var name = historical ? "previous" : "issuer";
        var services = new ServiceCollection().AddLogging();
        services.AddCertificates(certificates => certificates.Add(name, certificateBuilder => certificateBuilder
            .FromFactory(async (_, ct) =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(ct);
                return Result<X509Certificate2>.Success(certificate);
            }).WithOwnership(CertificateOwnership.Borrowed).OnDemand()));
        var authentication = AddIssuer(services);
        if (historical)
        {
            RegisterRotatingCertificate(services, "issuer", () => current);
            authentication.WithPreviousSigningKeys(name, DateTimeOffset.UtcNow.AddMinutes(10));
        }

        await using var sut = services.BuildServiceProvider();
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Act on a separate thread so a blocking regression cannot prevent the test from releasing the factory.
        var validation = Task.Run(async () =>
        {
            var pending = VerifyAsync(sut, token);
            returned.TrySetResult();
            return await pending;
        });
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await returned.Task.WaitAsync(TimeSpan.FromSeconds(3));
            validation.IsCompleted.ShouldBeFalse();
            if (revoke)
            {
                sut.GetRequiredService<JwtCertificateSigner>().Revoke(certificate.Thumbprint);
            }
        }
        finally
        {
            release.TrySetResult();
        }

        // Assert
        (await validation).ShouldBe(!revoke);
        sut.GetRequiredService<ICertificateStatusProvider>().GetStatus(name).Value.ActiveLeases.ShouldBe(0);
    }

    /// <summary>The actual bearer handler honors the configured issuer and never revives a stale key after a strict reload failure.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~AuthenticateAsync_NamedCertificate</code></example>
    [Fact]
    public async Task AuthenticateAsync_NamedCertificate_RotatesAndRecoversWithoutStaleKeys()
    {
        // Arrange
        using var first = CreateCertificate();
        using var next = CreateCertificate();
        var current = first;
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = Path.GetTempPath() });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddCertificates(certificates => certificates.Add("issuer", certificate => certificate
            .FromFactory((_, _) => Task.FromResult(current == null
                ? Result<X509Certificate2>.Failure()
                : Result<X509Certificate2>.Success(current)), poll: true)
            .WithOwnership(CertificateOwnership.Borrowed).OnDemand().FailOnReloadError()));
        builder.Services.AddAuthentication("partner").AddJwtBearer("partner", options =>
        {
            options.Configuration = new() { Issuer = Issuer };
            options.Configuration.SigningKeys.Add(new X509SecurityKey(next));
            options.TokenValidationParameters.ValidAudience = Audience;
        }).WithSigningCertificate("issuer", "partner");
        builder.Services.AddAuthorization();
        await using var sut = builder.Build();
        sut.UseAuthentication();
        sut.UseAuthorization();
        sut.MapGet("/orders", () => "ok").RequireAuthorization();
        await sut.StartAsync();
        using var client = sut.GetTestClient();
        var original = SignWithId(first, first.Thumbprint);
        var replacement = SignWithId(next, next.Thumbprint);

        // Act and assert each authentication decision through the named scheme.
        (await AuthenticateAsync(original)).ShouldBe(HttpStatusCode.OK);
        (await AuthenticateAsync(SignWithId(first, first.Thumbprint, "https://other.example.com"))).ShouldBe(HttpStatusCode.Unauthorized);
        (await AuthenticateAsync(replacement)).ShouldBe(HttpStatusCode.Unauthorized);
        current = next;
        await ReloadAsync(sut.Services, "issuer");
        (await AuthenticateAsync(original)).ShouldBe(HttpStatusCode.Unauthorized);
        (await AuthenticateAsync(replacement)).ShouldBe(HttpStatusCode.OK);
        current = null;
        (await sut.Services.GetRequiredService<ICertificateOperations>().ReloadAsync("issuer")).IsFailure.ShouldBeTrue();
        (await AuthenticateAsync(replacement)).ShouldBe(HttpStatusCode.Unauthorized);
        current = next;
        await ReloadAsync(sut.Services, "issuer");
        (await AuthenticateAsync(replacement)).ShouldBe(HttpStatusCode.OK);
        sut.Services.GetRequiredKeyedService<JwtCertificateSigner>("partner").Revoke(next.Thumbprint);
        (await AuthenticateAsync(replacement)).ShouldBe(HttpStatusCode.Unauthorized);

        async Task<HttpStatusCode> AuthenticateAsync(string token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/orders");
            request.Headers.Authorization = new("Bearer", token);
            using var response = await client.SendAsync(request);
            return response.StatusCode;
        }
    }

    /// <summary>A pending Secrets database must fail the mandatory binding before any server starts.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~StartAsync_PendingDatabase</code></example>
    [Theory]
    [InlineData(CertificateFailurePolicy.Required)]
    [InlineData(CertificateFailurePolicy.Optional)]
    public async Task StartAsync_PendingDatabase_RejectsOnDemandBinding(CertificateFailurePolicy policy)
    {
        var builder = CreateHost();
        var readiness = Substitute.For<IDatabaseReadyService>();
        readiness.IsReady(nameof(AppDbContext)).Returns(false);
        builder.Services.AddSingleton(readiness);
        builder.Services.AddScoped<AppDbContext>(_ => throw new InvalidOperationException("The database is not ready."));
        builder.Services.AddSecrets(secrets => secrets.WithEntityFramework<AppDbContext>());
        builder.Services.AddCertificates(certificates => certificates.Add("listener", certificate =>
        {
            certificate.FromSecret("server-pfx").OnDemand();
            if (policy == CertificateFailurePolicy.Optional)
            {
                certificate.Optional();
            }
        }));
        await using var sut = builder.Build();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await Should.ThrowAsync<InvalidOperationException>(() => sut.StartAsync(budget.Token));

        readiness.Received().IsReady(nameof(AppDbContext));
        sut.Services.GetRequiredService<ICertificateStatusProvider>().GetStatus("listener").Value.ErrorCode.ShouldBe("SecretsNotReady");
        sut.Urls.ShouldBeEmpty();
        sut.Lifetime.ApplicationStarted.IsCancellationRequested.ShouldBeFalse();
    }

    /// <summary>Checks that more than one rotation between validations cannot extend the original deadline.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~WithPreviousSigningKeys_MultipleRotations</code></example>
    [Fact]
    public async Task WithPreviousSigningKeys_MultipleRotations_UsesFirstReplacementTime()
    {
        using var first = CreateCertificate();
        using var second = CreateCertificate();
        using var third = CreateCertificate();
        var current = first;
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var provider = CreateIssuer(clock, () => current, true).BuildServiceProvider();
        var sut = provider.GetRequiredService<JwtCertificateSigner>();
        var token = (await sut.SignAsync(Descriptor())).ThrowIfFailed().Value;

        current = second;
        await ReloadAsync(provider, "issuer");
        clock.Advance(TimeSpan.FromMinutes(8));
        current = third;
        await ReloadAsync(provider, "issuer");

        (await VerifyAsync(provider, token)).ShouldBeTrue();
        clock.Advance(TimeSpan.FromMinutes(2));
        (await VerifyAsync(provider, token)).ShouldBeFalse();
    }

    /// <summary>Checks that the validator uses only public material for an elliptic curve issuer.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~SignAsync_EllipticCurve</code></example>
    [Fact]
    public async Task SignAsync_EllipticCurve_VerifiesWithPublicKey()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=issuer", key, HashAlgorithmName.SHA256);
        using var issuer = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(40));
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var provider = CreateIssuer(clock, () => issuer).BuildServiceProvider();
        var sut = provider.GetRequiredService<JwtCertificateSigner>();

        var token = (await sut.SignAsync(Descriptor())).ThrowIfFailed().Value;

        new JsonWebToken(token).Alg.ShouldBe(SecurityAlgorithms.EcdsaSha256);
        (await VerifyAsync(provider, token)).ShouldBeTrue();
    }

    /// <summary>Checks two TLS handshakes and a request on the original connection after replacement.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~UseNamedServerCertificate_Rotation</code></example>
    [Fact]
    public async Task UseNamedServerCertificate_Rotation_KeepsExistingConnectionAndReleasesLeases()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = budget.Token;
        using var first = CreateCertificate();
        using var replacement = CreateCertificate();
        var current = first;
        var builder = CreateHost();
        RegisterRotatingCertificate(builder.Services, "listener", () => current);
        await using var sut = builder.Build();
        sut.MapGet("/", () => "ready");
        await sut.StartAsync(ct);
        var address = new Uri(sut.Urls.Single());
        var statuses = sut.Services.GetRequiredService<ICertificateStatusProvider>();

        await using (var original = await ConnectAsync(address, first, ct))
        {
            current = replacement;
            await ReloadAsync(sut.Services, "listener", ct);
            await using var next = await ConnectAsync(address, replacement, ct);

            original.RemoteCertificate.GetCertHashString().ShouldBe(first.Thumbprint);
            next.RemoteCertificate.GetCertHashString().ShouldBe(replacement.Thumbprint);
            statuses.GetStatus("listener").Value.ActiveLeases.ShouldBe(2);
            await original.WriteAsync("GET / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n"u8.ToArray(), ct);
            using var reader = new StreamReader(original);
            (await reader.ReadToEndAsync(ct)).ShouldContain("ready");
        }

        await sut.StopAsync(ct);
        statuses.GetStatus("listener").Value.ActiveLeases.ShouldBe(0);
    }

    /// <summary>Verifies overlap is optional and its deadline starts at rotation, including when validation is delayed.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~SignAsync_Rotation</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SignAsync_Rotation_UsesActiveKeyAndBoundsPreviousVerification(bool overlap)
    {
        using var first = CreateCertificate();
        using var replacement = CreateCertificate();
        var current = first;
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var services = CreateIssuer(clock, () => current, overlap);
        await using var provider = services.BuildServiceProvider();
        var sut = provider.GetRequiredService<JwtCertificateSigner>();
        var original = (await sut.SignAsync(Descriptor())).ThrowIfFailed().Value;
        (await VerifyAsync(provider, original)).ShouldBeTrue();

        current = replacement;
        await ReloadAsync(provider, "issuer");
        clock.Advance(TimeSpan.FromMinutes(8));
        var renewed = (await sut.SignAsync(Descriptor())).ThrowIfFailed().Value;

        new JsonWebToken(original).Kid.ShouldBe(first.Thumbprint);
        new JsonWebToken(renewed).Kid.ShouldBe(replacement.Thumbprint);
        (await VerifyAsync(provider, renewed)).ShouldBeTrue();
        (await VerifyAsync(provider, original)).ShouldBe(overlap);
        clock.Advance(TimeSpan.FromMinutes(2));
        (await VerifyAsync(provider, original)).ShouldBeFalse();
        (await VerifyAsync(provider, renewed)).ShouldBeTrue();
        provider.GetRequiredService<ICertificateStatusProvider>().GetStatus("issuer").Value.ActiveLeases.ShouldBe(0);
    }

    /// <summary>Checks an otherwise valid signature with the wrong key ID and the ordinary token validation rules.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~WithSigningCertificate_InvalidClaims</code></example>
    [Fact]
    public async Task WithSigningCertificate_InvalidClaimsOrKeyId_FailsValidation()
    {
        using var certificate = CreateCertificate();
        using var unrelated = CreateCertificate();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var provider = CreateIssuer(clock, () => certificate).BuildServiceProvider();
        var sut = provider.GetRequiredService<JwtCertificateSigner>();
        var descriptor = Descriptor();
        descriptor.Audience = "different";
        (await VerifyAsync(provider, (await sut.SignAsync(descriptor)).Value)).ShouldBeFalse();
        descriptor = Descriptor();
        descriptor.Issuer = "https://other.example.com";
        (await VerifyAsync(provider, (await sut.SignAsync(descriptor)).Value)).ShouldBeFalse();
        descriptor = Descriptor();
        descriptor.NotBefore = DateTime.UtcNow.AddHours(-2);
        descriptor.Expires = DateTime.UtcNow.AddHours(-1);
        (await VerifyAsync(provider, (await sut.SignAsync(descriptor)).Value)).ShouldBeFalse();
        (await VerifyAsync(provider, SignWithId(certificate, "unknown"))).ShouldBeFalse();
        (await VerifyAsync(provider, SignWithId(unrelated, certificate.Thumbprint))).ShouldBeFalse();
    }

    /// <summary>Verifies public certificates cannot sign and a previous key stops working upon revocation or expiry.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~WithPreviousSigningKeys_ExpiredOrRevoked</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithPreviousSigningKeys_ExpiredOrRevoked_RejectsPreviousPublicKey(bool revoke)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var first = CreateCertificate(clock.GetUtcNow().AddMinutes(5));
        using var next = CreateCertificate();
        using var publicKey = X509CertificateLoader.LoadCertificate(first.RawData);
        var current = publicKey;
        await using var provider = CreateIssuer(clock, () => current, true).BuildServiceProvider();
        var sut = provider.GetRequiredService<JwtCertificateSigner>();
        var token = SignWithId(first, first.Thumbprint);
        (await sut.SignAsync(Descriptor())).IsFailure.ShouldBeTrue();
        (await VerifyAsync(provider, token)).ShouldBeTrue();

        current = next;
        await ReloadAsync(provider, "issuer");
        (await VerifyAsync(provider, token)).ShouldBeTrue();
        if (revoke)
        {
            sut.Revoke(first.Thumbprint);
        }
        else
        {
            clock.Advance(TimeSpan.FromMinutes(5));
        }

        (await VerifyAsync(provider, token)).ShouldBeFalse();
    }

    /// <summary>Checks that rebuilding the host cannot extend an explicit historical UTC cutoff.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~WithPreviousSigningKeys_Restart</code></example>
    [Fact]
    public async Task WithPreviousSigningKeys_Restart_UsesOriginalCutoff()
    {
        using var first = CreateCertificate();
        using var next = CreateCertificate();
        using var previous = X509CertificateLoader.LoadCertificate(first.RawData);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var cutoff = clock.GetUtcNow().AddMinutes(5);
        var token = SignWithId(first, first.Thumbprint);

        foreach (var beforeCutoff in new[] { true, false })
        {
            var services = CreateIssuer(clock, () => next, historicalCutoff: cutoff);
            services.AddCertificates(certificates => certificates.Add("previous", certificate => certificate.FromCertificate(previous)));
            await using var sut = services.BuildServiceProvider();

            (await VerifyAsync(sut, token)).ShouldBe(beforeCutoff);
            clock.Advance(TimeSpan.FromMinutes(5));
        }
    }

    /// <summary>Verifies actual key-ring encryption before and after rotation and decryption after restarting.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ProtectKeysWithNamedCertificate_Restart</code></example>
    [Fact]
    public async Task ProtectKeysWithNamedCertificate_Restart_RestrictsHistoricalCertificatesToDecryption()
    {
        var directory = Directory.CreateTempSubdirectory("bdk-keyring-");
        try
        {
            using var first = CreateCertificate();
            using var next = CreateCertificate();
            var current = first;
            string protectedValue;
            var services = new ServiceCollection().AddLogging();
            RegisterRotatingCertificate(services, "ring", () => current);
            services.AddDataProtection().SetApplicationName("reservations")
                .PersistKeysToFileSystem(directory).ProtectKeysWithNamedCertificate("ring");
            await using (var provider = services.BuildServiceProvider())
            {
                protectedValue = provider.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Protect("reserved");
                current = next;
                await ReloadAsync(provider, "ring");
                var now = DateTimeOffset.UtcNow;
                provider.GetRequiredService<IKeyManager>().CreateNewKey(now, now.AddDays(90));
            }

            var recipients = directory.GetFiles("key-*.xml").Select(file => XDocument.Load(file.FullName)
                .Descendants().Single(element => element.Name.LocalName == "X509Certificate").Value).ToArray();
            recipients.ShouldContain(Convert.ToBase64String(first.RawData));
            recipients.ShouldContain(Convert.ToBase64String(next.RawData));
            var activeOnly = new ServiceCollection().AddLogging();
            activeOnly.AddCertificates(certificates => certificates.Add("ring", certificate => certificate.FromCertificate(next)));
            activeOnly.AddDataProtection().SetApplicationName("reservations")
                .PersistKeysToFileSystem(directory).ProtectKeysWithNamedCertificate("ring");
            await using (var provider = activeOnly.BuildServiceProvider())
            {
                var activeProtector = provider.GetRequiredService<IDataProtectionProvider>().CreateProtector("test");
                Should.Throw<CryptographicException>(() => activeProtector.Unprotect(protectedValue));
            }

            var restarted = new ServiceCollection().AddLogging();
            restarted.AddCertificates(certificates => certificates
                .Add("ring", certificate => certificate.FromCertificate(next))
                .Add("archive", certificate => certificate.FromCertificate(first)));
            restarted.AddDataProtection().SetApplicationName("reservations")
                .PersistKeysToFileSystem(directory).ProtectKeysWithNamedCertificate("ring", "archive");
            await using var sut = restarted.BuildServiceProvider();

            var protector = sut.GetRequiredService<IDataProtectionProvider>().CreateProtector("test");
            protector.Unprotect(protectedValue).ShouldBe("reserved");
            (await sut.GetRequiredService<ICertificateProvider>().GetAsync("archive")).IsFailure.ShouldBeTrue();
            sut.GetRequiredService<ICertificateStatusProvider>().GetStatus("archive").Value.ActiveLeases.ShouldBe(0);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>Verifies that pointing a signing or encryption adapter at an archive never makes it active.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ProtectKeysWithNamedCertificate_Archive</code></example>
    [Fact]
    public async Task ProtectKeysWithNamedCertificate_Archive_CannotSignOrEncryptNewKeys()
    {
        using var archive = CreateCertificate();
        var services = new ServiceCollection().AddLogging();
        services.AddCertificates(certificates => certificates.Add("archive", certificate =>
            certificate.FromCertificate(archive).ForHistoricalDecryption()));
        services.AddAuthentication().AddJwtBearer().WithSigningCertificate("archive");
        services.AddDataProtection().ProtectKeysWithNamedCertificate("archive");
        await using var provider = services.BuildServiceProvider();
        var sut = provider.GetRequiredService<JwtCertificateSigner>();

        (await sut.SignAsync(Descriptor())).IsFailure.ShouldBeTrue();
        var encryptor = provider.GetRequiredService<IOptions<KeyManagementOptions>>().Value.XmlEncryptor;
        Should.Throw<ResultException>(() => encryptor.Encrypt(new XElement("key")));
    }

    private static WebApplicationBuilder CreateHost()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = Path.GetTempPath(), EnvironmentName = "Testing" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseNamedServerCertificate("listener", 0, IPAddress.Loopback);
        return builder;
    }

    private static async Task<SslStream> ConnectAsync(Uri address, X509Certificate2 certificate, CancellationToken cancellationToken)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, address.Port, cancellationToken);
        var ssl = new SslStream(new NetworkStream(socket, ownsSocket: true), false,
            (_, peer, _, _) => peer.GetCertHashString() == certificate.Thumbprint);
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost", AllowTlsResume = false }, cancellationToken);
        return ssl;
    }

    private static IServiceCollection CreateIssuer(TimeProvider clock, Func<X509Certificate2> source, bool overlap = false,
        DateTimeOffset? historicalCutoff = null)
    {
        var services = new ServiceCollection().AddLogging().AddSingleton(clock);
        RegisterRotatingCertificate(services, "issuer", source);
        var authentication = AddIssuer(services);
        if (overlap)
        {
            authentication.WithPreviousSigningKeys(TimeSpan.FromMinutes(10));
        }

        if (historicalCutoff.HasValue)
        {
            authentication.WithPreviousSigningKeys("previous", historicalCutoff.Value);
        }

        return services;
    }

    private static Microsoft.AspNetCore.Authentication.AuthenticationBuilder AddIssuer(IServiceCollection services) =>
        services.AddJwtBearerAuthentication(new AuthenticationOptions
        {
            Authority = Issuer,
            ValidateIssuer = true,
            ValidIssuer = Issuer,
            ValidateAudience = true,
            ValidAudience = Audience,
            ValidateLifetime = true
        }).WithSigningCertificate("issuer");

    private static void RegisterRotatingCertificate(IServiceCollection services, string name, Func<X509Certificate2> source) =>
        services.AddCertificates(certificates => certificates.Add(name, certificate => certificate
            .FromFactory((_, _) => Task.FromResult(Result<X509Certificate2>.Success(source())), poll: true)
            .WithOwnership(CertificateOwnership.Borrowed).OnDemand()));

    private static async Task ReloadAsync(IServiceProvider provider, string name, CancellationToken cancellationToken = default)
    {
        var result = await provider.GetRequiredService<ICertificateOperations>().ReloadAsync(name, cancellationToken);
        result.IsSuccess.ShouldBeTrue();
    }

    private static string SignWithId(X509Certificate2 certificate, string kid, string issuer = Issuer)
    {
        var descriptor = Descriptor();
        descriptor.Issuer = issuer;
        descriptor.SigningCredentials = new SigningCredentials(
            new X509SecurityKey(certificate) { KeyId = kid, CryptoProviderFactory = new CryptoProviderFactory { CacheSignatureProviders = false } },
            SecurityAlgorithms.RsaSha256);
        return new JsonWebTokenHandler().CreateToken(descriptor);
    }

    private static async Task<bool> VerifyAsync(IServiceProvider services, string token)
    {
        var options = services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get(JwtBearerDefaults.AuthenticationScheme);
        return (await new JsonWebTokenHandler().ValidateTokenAsync(token, options.TokenValidationParameters)).IsValid;
    }

    private static SecurityTokenDescriptor Descriptor() => new()
    {
        Issuer = Issuer, Audience = Audience, NotBefore = DateTime.UtcNow.AddMinutes(-1), Expires = DateTime.UtcNow.AddHours(1)
    };

    private static X509Certificate2 CreateCertificate(DateTimeOffset? expires = null)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), expires ?? DateTimeOffset.UtcNow.AddDays(40));
    }
}
