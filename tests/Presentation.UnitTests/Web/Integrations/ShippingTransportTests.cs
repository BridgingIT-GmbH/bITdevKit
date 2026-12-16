// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Integrations;

using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BridgingIT.DevKit.Presentation.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

/// <summary>Exercises the shipping client against separate HTTPS issuer and partner connections.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ShippingTransportTests</code></example>
[Trait("IntegrationPhase", "11")]
public sealed class ShippingTransportTests : IAsyncLifetime
{
    private const string Token = "shipping-token";
    private const string Client = "shipping-client";
    private const string IssuerRoot = "issuer-ca";
    private const string ApiRoot = "partner-ca";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private readonly ConcurrentDictionary<string, SecretRecord> secrets = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> allowedClients = new();
    private readonly ConcurrentQueue<Request> issuerRequests = new();
    private readonly ConcurrentQueue<Request> apiRequests = new();
    private readonly List<X509Certificate2> certificates = [];
    private readonly TaskCompletionSource paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string formSecret = Guid.NewGuid().ToString("N");
    private readonly string password = Guid.NewGuid().ToString("N");
    private volatile X509Certificate2 issuerCertificate;
    private volatile X509Certificate2 apiCertificate;
    private WebApplication issuer;
    private WebApplication api;
    private volatile bool discoveryEnabled;
    private volatile bool unavailable;
    private bool pauseApiRoot;
    private int probes;
    private int issued;
    private int pauseIssuance;

    /// <summary>Starts two loopback listeners with independent private roots and ephemeral ports.</summary>
    /// <example><code>await fixture.InitializeAsync();</code></example>
    public async Task InitializeAsync()
    {
        this.secrets["shipping-secret"] = SecretRecord.FromText("shipping-secret", this.formSecret);
        this.secrets["shipping-password"] = SecretRecord.FromText("shipping-password", this.password);
        this.issuerCertificate = this.CreateServerCertificate(IssuerRoot);
        this.apiCertificate = this.CreateServerCertificate(ApiRoot);
        this.issuer = this.CreateHost(() => this.issuerCertificate, this.issuerRequests, identityProvider: true);
        this.issuer.MapGet("/tenant/.well-known/openid-configuration", () => new
        {
            issuer = this.issuer.Urls.Single() + "/tenant",
            token_endpoint = this.issuer.Urls.Single() + "/tenant/token"
        });
        this.issuer.MapPost("/tenant/token", this.IssueBoundTokenAsync);
        await this.issuer.StartAsync();
        this.issuer.Services.GetRequiredService<FakeIdentityProviderEndpointsOptions>().Issuer = this.issuer.Urls.Single();

        this.api = this.CreateHost(() => this.apiCertificate, this.apiRequests);
        this.api.MapGet("/hold", this.PauseAsync);
        this.api.MapGet("/shipments", () => Results.Ok());
        this.api.MapGet("/chaos", () => Results.Ok());
        this.api.MapGet("/health", () => Results.StatusCode(StatusCodes.Status503ServiceUnavailable));
        this.api.MapPost("/broadcast", (BroadcastEnvelope envelope) =>
            new BroadcastNodeDeliveryResult("peer", BroadcastDeliveryOutcome.Accepted));
        await this.api.StartAsync();
    }

    /// <summary>Releases stalled requests before shutting down Kestrel and disposing its certificates.</summary>
    /// <example><code>await fixture.DisposeAsync();</code></example>
    public async Task DisposeAsync()
    {
        this.resume.TrySetResult();
        await this.api.DisposeAsync();
        await this.issuer.DisposeAsync();
        foreach (var certificate in this.certificates)
        {
            certificate.Dispose();
        }
    }

    /// <summary>Checks form and mTLS authentication while rotating each server's trust independently.</summary>
    /// <example><code>await GetAsync_RotatingRoots_IsolatesIssuerAndApi(true, false);</code></example>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task GetAsync_RotatingRoots_IsolatesIssuerAndApi(bool discovery, bool bound)
    {
        // Arrange
        var clientCertificate = bound ? this.ReplaceClient() : null;
        var tokenPath = bound ? "/tenant/token" : "/connect/token";
        await using var host = this.Configure(discovery, bound).BuildServiceProvider();
        using var sut = host.GetRequiredService<IHttpClientFactory>().CreateClient("shipping");
        var tokens = host.GetRequiredService<IAccessTokenProvider>();
        await SendAsync(sut);

        // Act
        this.issuerCertificate = this.CreateServerCertificate(IssuerRoot);
        await ReloadAsync(host, IssuerRoot);
        await SendAsync(sut);
        this.issuerRequests.Count(r => r.Method == "POST").ShouldBe(1);
        var renewal = await tokens.RenewAsync(Token);
        renewal.IsSuccess.ShouldBeTrue();
        await SendAsync(sut);
        this.apiCertificate = this.CreateServerCertificate(ApiRoot);
        await ReloadAsync(host, ApiRoot);
        await SendAsync(sut);

        // Assert
        this.AssertDiscovery(discovery ? 2 : 0);
        var posts = this.issuerRequests.Where(r => r.Method == "POST").ToArray();
        posts.Length.ShouldBe(2);
        posts.ShouldAllBe(r => r.Path == tokenPath && r.Certificate == clientCertificate && r.Authorization == "");
        posts[1].Connection.ShouldNotBe(posts[0].Connection);
        var calls = this.apiRequests.ToArray();
        calls.Length.ShouldBe(4);
        calls.ShouldAllBe(r => r.Certificate == clientCertificate && r.Authorization.StartsWith("Bearer "));
        calls[0].Authorization.ShouldBe(calls[1].Authorization);
        calls[2].Authorization.ShouldNotBe(calls[1].Authorization);
        calls[2].Authorization.ShouldBe(IdentifyAuthorization($"Bearer {renewal.Value.Reveal()}"));
        calls[3].Authorization.ShouldBe(calls[2].Authorization);
        calls.Take(3).Select(r => r.Connection).Distinct().Count().ShouldBe(1);
        calls[3].Connection.ShouldNotBe(calls[2].Connection);
    }

    /// <summary>Verifies an existing client drains a request while new dispatches use the new bound pair.</summary>
    /// <example><code>await RotateDuringDispatchAsync(true);</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RotateDuringDispatchAsync(bool discovery)
    {
        // Arrange
        var original = this.ReplaceClient();
        await using var host = this.Configure(discovery).BuildServiceProvider();
        using var sut = host.GetRequiredService<IHttpClientFactory>().CreateClient("shipping");
        var pending = SendAsync(sut, "/hold");
        await this.WaitForPauseAsync(pending);

        // Act
        var replacement = this.ReplaceClient();
        await ReloadAsync(host, Client);
        await SendAsync(sut);
        pending.IsCompleted.ShouldBeFalse();
        this.resume.SetResult();
        await pending;
        await SendAsync(sut);

        // Assert
        this.AssertDiscovery(discovery ? 1 : 0);
        this.AssertIssuedTo(original, replacement);
        var calls = this.apiRequests.ToArray();
        calls.Select(r => (r.Certificate, r.Authorization)).ShouldBe(
            [(original, "Bearer ticket-1"), (replacement, "Bearer ticket-2"), (replacement, "Bearer ticket-2")]);
        calls[1].Connection.ShouldNotBe(calls[0].Connection);
    }

    /// <summary>Verifies two hosts using the same PFX source switch bound pairs at their own reload boundaries.</summary>
    /// <example><code>await GetAsync_TwoHostsReloadSeparately_SwitchesOnlyTheRefreshedHost();</code></example>
    [Fact]
    public async Task GetAsync_TwoHostsReloadSeparately_SwitchesOnlyTheRefreshedHost()
    {
        // Arrange
        var original = this.ReplaceClient();
        await using var first = this.Configure(discovery: true).BuildServiceProvider();
        await using var second = this.Configure(discovery: true).BuildServiceProvider();
        using var sut = first.GetRequiredService<IHttpClientFactory>().CreateClient("shipping");
        using var other = second.GetRequiredService<IHttpClientFactory>().CreateClient("shipping");
        await SendAsync(sut);
        await SendAsync(other);

        // Act
        var replacement = this.ReplaceClient();
        await ReloadAsync(first, Client);
        await SendAsync(sut);
        await SendAsync(other);
        await ReloadAsync(second, Client);
        await SendAsync(other);

        // Assert
        this.AssertDiscovery(2);
        this.AssertIssuedTo(original, original, replacement, replacement);
        this.apiRequests.Select(r => (r.Certificate, r.Authorization)).ShouldBe(
            [(original, "Bearer ticket-1"), (original, "Bearer ticket-2"), (replacement, "Bearer ticket-3"),
             (original, "Bearer ticket-2"), (replacement, "Bearer ticket-4")]);
    }

    /// <summary>Rotates the certificate either during issuance or after token acquisition but before API TLS setup.</summary>
    /// <example><code>await GetAsync_RotationBeforeDispatch_ReacquiresBoundPair(false, true);</code></example>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task GetAsync_RotationBeforeDispatch_ReacquiresBoundPair(bool discovery, bool duringIssuance)
    {
        // Arrange
        var original = this.ReplaceClient();
        this.pauseIssuance = duringIssuance ? 1 : 0;
        this.pauseApiRoot = !duringIssuance;
        await using var host = this.Configure(discovery).BuildServiceProvider();
        using var sut = host.GetRequiredService<IHttpClientFactory>().CreateClient("shipping");
        var pending = SendAsync(sut);
        await this.WaitForPauseAsync(pending);
        host.GetRequiredService<IAccessTokenStatusProvider>().GetStatus(Token).Value.IsUsable.ShouldBe(!duringIssuance);
        this.apiRequests.ShouldBeEmpty();

        // Act
        var replacement = this.ReplaceClient();
        await ReloadAsync(host, Client);
        this.resume.SetResult();
        await pending;
        await SendAsync(sut);

        // Assert
        this.AssertDiscovery(discovery ? 1 : 0);
        this.AssertIssuedTo(original, replacement);
        this.apiRequests.Count.ShouldBe(2);
        this.apiRequests.ShouldAllBe(r => r.Certificate == replacement && r.Authorization == "Bearer ticket-2");
    }

    /// <summary>Proves an injected bearer challenge cannot block or replace the shared broadcast credential.</summary>
    /// <example><code>await SendAsync_SimulatedRejection_KeepsBroadcastOnSharedToken();</code></example>
    [Fact]
    public async Task SendAsync_SimulatedRejection_KeepsBroadcastOnSharedToken()
    {
        // Arrange
        var certificate = this.ReplaceClient();
        this.pauseIssuance = 2;
        var services = this.Configure(discovery: true);
        services.AddHttpClient("shipping").WithChaos(c => c.Enabled().InjectAuthenticationFailure(
            HttpStatusCode.Unauthorized, "Bearer error=\"invalid_token\"", t => t.First(1).ForPath("/chaos")));
        services.AddBroadcasting(b => b.Scopes("shipping"))
            .WithHttpTransport(b => b.WithTrustedOrigin(this.api.Urls.Single()));
        services.AddHttpClient(HttpBroadcastTransport.ClientName).Configure(c => c
            .WithAccessToken(Token).WithClientCertificate(Client).WithTrustedCertificateAuthority(ApiRoot)
            .WithChaos(chaos => chaos.Enabled().InjectNetworkFailure(t => t.Always())));
        await using var host = services.BuildServiceProvider();
        using var sut = host.GetRequiredService<IHttpClientFactory>().CreateClient("shipping");
        var transport = host.GetRequiredService<IBroadcastTransport>();
        var peer = new BroadcastNodeRegistration { NodeIdentity = "peer", AdvertisedAddress = new Uri(this.api.Urls.Single() + "/broadcast") };
        await SendAsync(sut);

        // Act
        var pending = SendAsync(sut, "/chaos");
        await this.WaitForPauseAsync(pending);
        var now = DateTimeOffset.UtcNow;
        var envelope = new BroadcastEnvelope(Guid.NewGuid(), "shipment", ["shipping"], "{}"u8.ToArray(), now, now + Timeout);
        var delivery = await transport.SendAsync(peer, envelope).WaitAsync(Timeout);
        pending.IsCompleted.ShouldBeFalse();
        this.resume.SetResult();
        await pending;
        await SendAsync(sut);

        // Assert
        delivery.Outcome.ShouldBe(BroadcastDeliveryOutcome.Accepted);
        this.AssertDiscovery(1);
        this.AssertIssuedTo(certificate, certificate);
        this.apiRequests.ShouldAllBe(r => r.Certificate == certificate);
        this.apiRequests.Select(r => (r.Path, r.Authorization)).ShouldBe(
            [("/shipments", "Bearer ticket-1"), ("/broadcast", "Bearer ticket-1"),
             ("/chaos", "Bearer ticket-2"), ("/shipments", "Bearer ticket-1")]);
        var clients = host.GetRequiredService<IHttpClientStatusProvider>();
        var traffic = clients.GetStatus("shipping").Value.Traffic;
        traffic.AuthenticationReplays.ShouldBe(1);
        traffic.Simulations["AuthenticationFailure"].ShouldBe(1);
        traffic.PartnerFailures.ShouldBe(0);
        clients.GetStatus(HttpBroadcastTransport.ClientName).Value.Traffic.Simulations.ShouldBeEmpty();
    }

    /// <summary>Checks that private roots for a sibling registration do not authorize either destination.</summary>
    /// <example><code>await GetAsync_SwappedAuthorities_RejectsBothTlsConnections();</code></example>
    [Fact]
    public async Task GetAsync_SwappedAuthorities_RejectsBothTlsConnections()
    {
        // Arrange
        var services = this.Configure(discovery: true, bound: false);
        services.AddAccessTokens(tokens => tokens.Add("wrong-issuer", token => token
            .WithAuthority(this.issuer.Urls.Single()).WithTrustedCertificateAuthority(ApiRoot)
            .WithClientId("shipping-service").WithClientSecretPost().WithClientSecretFromSecrets("shipping-secret")));
        services.AddHttpClient("wrong-api").Configure(c => c.WithBaseAddress(this.api.Urls.Single())
            .WithTrustedCertificateAuthority(IssuerRoot).WithAccessToken(Token));
        await using var host = services.BuildServiceProvider();
        var clients = host.GetRequiredService<IHttpClientFactory>();
        using var trusted = clients.CreateClient("shipping");
        using var sut = clients.CreateClient("wrong-api");
        await SendAsync(trusted);

        // Act
        var rejected = await host.GetRequiredService<IAccessTokenProvider>().GetAsync("wrong-issuer");
        await Should.ThrowAsync<HttpRequestException>(() => SendAsync(sut));
        await SendAsync(trusted);

        // Assert
        rejected.IsFailure.ShouldBeTrue();
        host.GetRequiredService<IAccessTokenStatusProvider>().GetStatus("wrong-issuer").Value.LastFailure.ShouldBe("NetworkError");
        host.GetRequiredService<IHttpClientStatusProvider>().GetStatus("wrong-api").Value.History.Single().Outcome.ShouldBe("TlsFailure");
        this.AssertDiscovery(1);
        this.issuerRequests.Count(r => r.Method == "POST").ShouldBe(1);
        this.apiRequests.Count.ShouldBe(2);
        this.apiRequests.Select(r => r.Connection).Distinct().Count().ShouldBe(1);
    }

    /// <summary>Verifies an unavailable key cannot conceal an earlier issuer rejection or partner outage.</summary>
    /// <example><code>await TestAsync_SecretsDisappear_PreservesIndependentFailures();</code></example>
    [Fact]
    public async Task TestAsync_SecretsDisappear_PreservesIndependentFailures()
    {
        // Arrange
        this.secrets["shipping-secret"] = SecretRecord.FromText("shipping-secret", Guid.NewGuid().ToString("N"));
        var services = this.Configure(discovery: false, bound: false);
        services.AddHttpClient("partner").Configure(c => c.WithBaseAddress(this.api.Urls.Single())
            .WithTrustedCertificateAuthority(ApiRoot).WithApiKeyFromSecret("shipping-secret")
            .WithHealthCheck("/health", h => h.WithInterval(TimeSpan.FromMinutes(1)).WithReadiness("Required")));
        await using var host = services.BuildServiceProvider();
        var sut = host.GetRequiredService<IExternalApiCheck>();
        var tokens = host.GetRequiredService<IAccessTokenProvider>();
        var status = host.GetRequiredService<IAccessTokenStatusProvider>();
        (await sut.TestAsync("partner")).Value.StatusCode.ShouldBe(503);
        (await tokens.GetAsync(Token)).IsFailure.ShouldBeTrue();
        status.GetStatus(Token).Value.LastFailure.ShouldBe("RemoteRejection");
        status.GetStatus(Token).Value.Health.ShouldBe(HealthStatus.Unhealthy);

        // Act
        this.secrets.TryRemove("shipping-secret", out _).ShouldBeTrue();
        (await sut.TestAsync("partner")).IsFailure.ShouldBeTrue();
        (await tokens.RenewAsync(Token)).IsFailure.ShouldBeTrue();
        var report = await host.GetRequiredService<HealthCheckService>().CheckHealthAsync();

        // Assert
        var partner = sut.GetStatus("partner").Value;
        partner.BlockedReason.ShouldBe("SecretUnavailable");
        partner.StatusCode.ShouldBe(503);
        partner.ReadinessContribution.ShouldBe(HealthStatus.Unhealthy);
        status.GetStatus(Token).Value.LastFailure.ShouldBe("SecretUnavailable");
        report.Entries["Secrets"].Status.ShouldBe(HealthStatus.Healthy);
        report.Entries["HttpClients"].Status.ShouldBe(HealthStatus.Unhealthy);
        report.Entries["AccessTokens"].Status.ShouldBe(HealthStatus.Unhealthy);
        this.issuerRequests.Count.ShouldBe(1);
        this.apiRequests.Count.ShouldBe(1);

        this.secrets["shipping-secret"] = SecretRecord.FromText("shipping-secret", this.formSecret);
        (await tokens.RenewAsync(Token)).IsSuccess.ShouldBeTrue();
        status.GetStatus(Token).Value.Health.ShouldBe(HealthStatus.Healthy);
        sut.GetStatus("partner").Value.ReadinessContribution.ShouldBe(HealthStatus.Unhealthy);
    }

    /// <summary>Checks that provider readiness probes the source once and keeps certificate expiration independent.</summary>
    /// <example><code>await CheckHealthAsync_WarmCache_ReportsProviderAndExpirationIndependently();</code></example>
    [Fact]
    public async Task CheckHealthAsync_WarmCache_ReportsProviderAndExpirationIndependently()
    {
        // Arrange
        this.ReplaceClient();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var services = this.Configure(discovery: false);
        services.AddSingleton<TimeProvider>(clock);
        services.AddSecrets(s => s.WithCache(c => c.Enabled().WithLifetime(TimeSpan.FromMinutes(5))));
        await using var host = services.BuildServiceProvider();
        using var client = host.GetRequiredService<IHttpClientFactory>().CreateClient("shipping");
        var sut = host.GetRequiredService<HealthCheckService>();
        var provider = host.GetRequiredService<ISecretProvider>();
        await SendAsync(client);
        (await provider.GetAsync("unconfigured-key")).IsFailure.ShouldBeTrue();
        host.GetRequiredService<SecretStatusProvider>().GetStatus().Keys
            .Single(key => key.Name == "unconfigured-key").Outcome.ShouldBe("SecretMissing");
        (await sut.CheckHealthAsync()).Status.ShouldBe(HealthStatus.Healthy);

        // Act
        this.unavailable = true;
        (await provider.GetBinaryAsync("shipping-pfx")).IsSuccess.ShouldBeTrue();
        var outage = await sut.CheckHealthAsync();
        clock.Advance(TimeSpan.FromDays(46));
        (await host.GetRequiredService<ICertificateProvider>().GetAsync(Client)).IsFailure.ShouldBeTrue();
        var expired = await sut.CheckHealthAsync();

        // Assert
        outage.Entries.Where(x => x.Value.Status != HealthStatus.Healthy).Select(x => x.Key).ShouldBe(["Secrets"]);
        outage.Entries["Secrets"].Status.ShouldBe(HealthStatus.Unhealthy);
        expired.Entries["Secrets"].Status.ShouldBe(HealthStatus.Unhealthy);
        expired.Entries["Certificates"].Status.ShouldBe(HealthStatus.Unhealthy);
        this.probes.ShouldBe(3);
        this.issuerRequests.Count.ShouldBe(1);
        this.apiRequests.Count.ShouldBe(1);
    }

    private ServiceCollection Configure(bool discovery, bool bound = true)
    {
        this.discoveryEnabled = discovery;
        var services = new ServiceCollection();
        services.AddSecrets(s => s.WithFactory(this.ReadSecretAsync, (_, _) =>
        {
            Interlocked.Increment(ref this.probes);
            return Task.FromResult(this.unavailable ? SecretFailure.Of("SecretUnavailable") : Result.Success());
        }));
        services.AddCertificates(c => c.WithHealthChecks()
            .Add(IssuerRoot, b => b.FromSecret(IssuerRoot).ForPurpose(CertificatePurpose.CertificateAuthority))
            .Add(ApiRoot, b => b.FromSecret(ApiRoot).ForPurpose(CertificatePurpose.CertificateAuthority))
            .Add(Client, b => b.FromSecret("shipping-pfx").WithPasswordFromSecret("shipping-password")
                .ForClientAuthentication().OnDemand()));
        services.AddAccessTokens(tokens => tokens.WithHealthChecks().Add(Token, token =>
        {
            var authority = this.issuer.Urls.Single() + (bound ? "/tenant" : "");
            if (discovery)
            {
                token.WithAuthority(authority);
            }
            else
            {
                token.WithTokenEndpoint(authority + (bound ? "/token" : "/connect/token"));
            }

            token.WithClientId("shipping-service").WithScopes("shipping.read").WithTrustedCertificateAuthority(IssuerRoot);
            if (bound)
            {
                token.WithClientCertificate(Client).WithCertificateBinding();
            }
            else
            {
                token.WithClientSecretFromSecrets("shipping-secret").WithClientSecretPost();
            }
        }));
        services.AddHttpClient("shipping").Configure(c =>
        {
            c.WithBaseAddress(this.api.Urls.Single()).WithTrustedCertificateAuthority(ApiRoot).WithAccessToken(Token);
            if (bound)
            {
                c.WithClientCertificate(Client);
            }
        });
        return services;
    }

    private async Task<Result<SecretRecord>> ReadSecretAsync(IServiceProvider services, string name, CancellationToken cancellationToken)
    {
        if (this.pauseApiRoot && name.Equals(ApiRoot, StringComparison.OrdinalIgnoreCase))
        {
            await this.PauseAsync(cancellationToken);
        }

        return this.unavailable ? SecretFailure.Of<SecretRecord>("SecretUnavailable") :
            this.secrets.TryGetValue(name, out var value) ? Result<SecretRecord>.Success(value) :
            SecretFailure.Of<SecretRecord>("SecretMissing");
    }

    private WebApplication CreateHost(Func<X509Certificate2> selectCertificate, ConcurrentQueue<Request> requests, bool identityProvider = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, listen =>
            listen.UseHttps(https =>
            {
                https.ServerCertificateSelector = (_, _) => selectCertificate();
                https.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
                https.ClientCertificateValidation = (cert, _, _) => this.allowedClients.ContainsKey(cert.Thumbprint);
            })));
        if (identityProvider)
        {
            builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
            builder.Services.AddFakeIdentityProvider(b => b.WithGroupPath("/connect")
                .WithConfidentalClient("Shipping", "shipping-service", this.formSecret));
        }

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            var certificate = await context.Connection.GetClientCertificateAsync(context.RequestAborted);
            requests.Enqueue(new(request.Method, request.Path, context.Connection.Id, certificate?.Thumbprint,
                IdentifyAuthorization(request.Headers.Authorization.ToString())));
            if (!this.discoveryEnabled && request.Path.Value.Contains("/.well-known/", StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }

            await next(context);
        });
        if (identityProvider)
        {
            app.UseRouting();
            app.UseCors("IdentityProvider");
            app.MapEndpoints();
        }

        return app;
    }

    private static string IdentifyAuthorization(string header)
    {
        // Keep only test ticket numbers and fingerprints in diagnostics, even if an assertion fails.
        if (header.Length == 0 || header.StartsWith("Bearer ticket-", StringComparison.Ordinal))
        {
            return header;
        }

        return header.StartsWith("Bearer ", StringComparison.Ordinal)
            ? "Bearer " + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(header)))
            : "Unexpected authorization scheme";
    }

    private async Task IssueBoundTokenAsync(HttpContext context)
    {
        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (context.Connection.ClientCertificate == null || form["grant_type"] != "client_credentials" ||
            form["client_id"] != "shipping-service" || form["scope"] != "shipping.read" || form.ContainsKey("client_secret"))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var number = Interlocked.Increment(ref this.issued);
        if (number == this.pauseIssuance)
        {
            await this.PauseAsync(context.RequestAborted);
        }

        await context.Response.WriteAsJsonAsync(new { access_token = $"ticket-{number}", token_type = "Bearer", expires_in = 3600 });
    }

    private async Task PauseAsync(CancellationToken cancellationToken)
    {
        this.paused.TrySetResult();
        await this.resume.Task.WaitAsync(Timeout, cancellationToken);
    }

    private async Task WaitForPauseAsync(Task pending)
    {
        var first = await Task.WhenAny(this.paused.Task, pending).WaitAsync(Timeout);
        await first;
        this.paused.Task.IsCompletedSuccessfully.ShouldBeTrue();
    }

    private static async Task SendAsync(HttpClient client, string path = "/shipments")
    {
        using var response = await client.GetAsync(path).WaitAsync(Timeout);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static async Task ReloadAsync(IServiceProvider host, string name)
    {
        var status = host.GetRequiredService<ICertificateStatusProvider>();
        var previous = status.GetStatus(name).Value;
        var result = await host.GetRequiredService<ICertificateOperations>().ReloadAsync(name).WaitAsync(Timeout);
        result.IsSuccess.ShouldBeTrue();
        result.Value.Generation.ShouldBeGreaterThan(previous.Generation);
        result.Value.Thumbprint.ShouldNotBe(previous.Thumbprint);
    }

    private void AssertDiscovery(int expected)
    {
        var metadata = this.issuerRequests.Where(r => r.Method == "GET").ToArray();
        metadata.Length.ShouldBe(expected);
        metadata.ShouldAllBe(r => r.Path.EndsWith("/.well-known/openid-configuration") && r.Certificate == null && r.Authorization == "");
    }

    private void AssertIssuedTo(params string[] certificates)
    {
        var posts = this.issuerRequests.Where(r => r.Method == "POST").ToArray();
        posts.ShouldAllBe(r => r.Path == "/tenant/token" && r.Authorization == "");
        posts.Select(r => r.Certificate).ShouldBe(certificates);
    }

    private string ReplaceClient()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=shipping-client", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.2")], true));
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(45));
        this.allowedClients[certificate.Thumbprint] = 0;
        this.secrets["shipping-pfx"] = new(new SecretInfo("shipping-pfx", IsBinary: true),
            certificate.Export(X509ContentType.Pkcs12, this.password));
        return certificate.Thumbprint;
    }

    private X509Certificate2 CreateServerCertificate(string name)
    {
        var now = DateTimeOffset.UtcNow;
        using var rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var authority = new CertificateRequest($"CN={name}-{Guid.NewGuid():N}", rootKey, HashAlgorithmName.SHA256);
        authority.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        authority.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        using var root = authority.CreateSelfSigned(now.AddDays(-1), now.AddYears(1));
        this.secrets[name] = new(new SecretInfo(name, IsBinary: true), root.RawData);

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], true));
        using var leaf = request.Create(root, now.AddMinutes(-5), now.AddDays(90), RandomNumberGenerator.GetBytes(16));
        var server = leaf.CopyWithPrivateKey(key);
        this.certificates.Add(server);
        return server;
    }

    private sealed record Request(string Method, string Path, string Connection, string Certificate, string Authorization);
}
