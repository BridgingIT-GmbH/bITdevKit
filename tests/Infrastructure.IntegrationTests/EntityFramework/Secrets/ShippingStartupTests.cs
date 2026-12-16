// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.Secrets;

using System.Collections.Concurrent;
using System.Data.Common;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using BridgingIT.DevKit.Domain.Repositories;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.Tokens;
using Results = Microsoft.AspNetCore.Http.Results;

/// <summary>Exercises the signed shipping client across EF startup, seed publication and two-host credential rotation.</summary>
/// <example><code>await sut.StartTwoHostsAsync();</code></example>
[Trait("IntegrationPhase", "11")]
public sealed class ShippingStartupTests : IDisposable
{
    private const string CertificateName = "shipping-client";
    private const string TokenName = "shipping-token";
    private const string PasswordKey = "shipping-password";
    private const string PfxKey = "shipping-pfx";
    private const string PfxType = "application/x-pkcs12";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("bdk-shipping-");
    private readonly FakeTimeProvider clock = new(DateTimeOffset.UtcNow);
    private readonly string encryptionKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    private readonly ConcurrentQueue<string> requests = new();

    /// <summary>Exercises the direct API key variant without installing any credential providers.</summary>
    /// <example><code>await sut.GetAsync_DirectApiKey_RequiresOnlyHttp();</code></example>
    [Fact]
    public async Task GetAsync_DirectApiKey_RequiresOnlyHttp()
    {
        // Arrange
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        await using var partner = BuildLocalPartner();
        partner.MapGet("/orders", (HttpContext context) => context.Request.Headers["X-Api-Key"] == key &&
            !context.Request.Headers.ContainsKey("Authorization") ? Results.Ok() : Results.Unauthorized());
        await partner.StartAsync();
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration["HttpClients:shipping:BaseAddress"] = partner.Urls.Single();
        builder.Services.AddHttpClient("shipping").Configure(builder.Configuration, client => client.WithApiKey(key));
        using var host = builder.Build();
        using var sut = host.Services.GetRequiredService<IHttpClientFactory>().CreateClient("shipping");

        // Act
        using var response = await sut.GetAsync("/orders").WaitAsync(Timeout);

        // Assert
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        host.Services.GetService<ISecretProvider>().ShouldBeNull();
        host.Services.GetService<ICertificateProvider>().ShouldBeNull();
        host.Services.GetService<IAccessTokenProvider>().ShouldBeNull();
    }

    /// <summary>Requires the current EF credential only when the issuer is contacted, even after local changes.</summary>
    /// <example><code>await sut.GetAsync_SeededClientSecret_ReadsOnlyOnAcquisition();</code></example>
    [Fact]
    public async Task GetAsync_SeededClientSecret_ReadsOnlyOnAcquisition()
    {
        // Arrange
        const string key = "shipping-secret";
        var passwords = new[] { CreatePassword(), CreatePassword() };
        var issued = new ConcurrentDictionary<string, int>();
        await using var partner = BuildLocalPartner();
        partner.MapPost("/token", (HttpContext context) =>
        {
            var authorization = context.Request.Headers.Authorization;
            var index = Array.FindIndex(passwords, password =>
                authorization == "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("shipping-service:" + password)));
            if (index < 0)
            {
                return Results.Unauthorized();
            }

            var token = CreatePassword();
            issued.TryAdd("Bearer " + token, index);
            return Results.Json(new { access_token = token, token_type = "Bearer", expires_in = 3600 });
        });
        partner.MapGet("/orders", (HttpContext context) =>
            issued.TryGetValue(context.Request.Headers.Authorization.ToString(), out var generation)
                ? Results.Text(generation == 0 ? "initial" : "rotated") : Results.Unauthorized());
        await partner.StartAsync();
        var origin = partner.Urls.Single();
        var connection = this.ConnectionString();
        await using (var migration = new ShippingContext(new DbContextOptionsBuilder<ShippingContext>().UseSqlite(connection).Options))
        {
            await migration.Database.EnsureCreatedAsync();
        }

        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration["HttpClients:shipping:BaseAddress"] = origin;
        builder.Configuration["Secrets:Encryption:ActiveKeyId"] = "primary";
        builder.Configuration["Secrets:Encryption:Keys:primary"] = this.encryptionKey;
        builder.Services.AddSingleton<TimeProvider>(this.clock);
        builder.Services.AddDbContext<ShippingContext>(options => options.UseSqlite(connection));
        builder.Services.AddSecrets(builder.Configuration, secrets => secrets.WithEntityFramework<ShippingContext>(store =>
            store.WithEncryption().WithSeeds(seeds => seeds.Add(key, passwords[0]))).AllowSecretOperations());
        builder.Services.AddAccessTokens(tokens => tokens.Add(TokenName, token => token
            .WithTokenEndpoint(origin + "/token").WithClientId("shipping-service").WithClientSecretFromSecrets(key)));
        builder.Services.AddHttpClient("shipping").Configure(builder.Configuration, client => client.WithAccessToken(TokenName));
        using var host = builder.Build();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Services.GetRequiredService<SecretChanges>().Ready += () => ready.TrySetResult();
        await host.StartAsync().WaitAsync(Timeout);
        try
        {
            await ready.Task.WaitAsync(Timeout);
            using var sut = host.Services.GetRequiredService<IHttpClientFactory>().CreateClient("shipping");
            host.Services.GetService<ICertificateProvider>().ShouldBeNull();
            (await sut.GetStringAsync("/orders").WaitAsync(Timeout)).ShouldBe("initial");

            // Act. A cache miss for the secret would repopulate its local status.
            var secrets = host.Services.GetRequiredService<ISecretService>();
            (await secrets.SetAsync(key, passwords[1])).IsSuccess.ShouldBeTrue();
            (await secrets.InvalidateAsync(key)).IsSuccess.ShouldBeTrue();
            (await sut.GetStringAsync("/orders").WaitAsync(Timeout)).ShouldBe("initial");

            // Assert
            var status = host.Services.GetRequiredService<SecretStatusProvider>();
            status.GetStatus().Keys.Single(item => item.Name == key).Cached.ShouldBeFalse();
            issued.Count.ShouldBe(1);
            (await host.Services.GetRequiredService<IAccessTokenProvider>().InvalidateAsync(TokenName)).IsSuccess.ShouldBeTrue();
            (await sut.GetStringAsync("/orders").WaitAsync(Timeout)).ShouldBe("rotated");
            status.GetStatus().Keys.Single(item => item.Name == key).Cached.ShouldBeTrue();
            issued.Count.ShouldBe(2);
        }
        finally
        {
            await host.StopAsync().WaitAsync(Timeout);
        }
    }

    /// <summary>Blocks dispatch until initialization, then verifies each host's signer through its original HTTP client.</summary>
    /// <example><code>await sut.StartTwoHostsAsync();</code></example>
    [Fact]
    public async Task StartTwoHostsAsync()
    {
        // Arrange
        using var root = CreateCertificateAuthority();
        using var server = CreateServerCertificate(root);
        using var initial = CreateSigner();
        using var second = CreateSigner();
        using var third = CreateSigner();
        await using var partner = this.BuildPartner(server, initial, second, third);
        await partner.StartAsync();
        var origin = partner.Urls.Single();
        var connection = this.ConnectionString();
        await using var sut = await this.StartHostAsync(connection, origin, root, initial, pause: true);
        await using var remote = await this.StartHostAsync(connection, origin, root, initial, pause: false);
        foreach (var node in new[] { sut, remote })
        {
            node.Client.BaseAddress.ShouldBe(new Uri(origin));
            node.Readiness.SetReady("UnrelatedContext");
            await this.AssertBlockedAsync(node);
            node.Traffic.Snapshot().ShouldBe((0, 0, 0));
        }

        // Act. Only the first host's migrator can proceed.
        await sut.Migrator.ReleaseAsync();
        var options = new DbContextOptionsBuilder<ShippingContext>().UseSqlite(connection).Options;
        await using (var observer = new ShippingContext(options))
        {
            try
            {
                await sut.Traffic.Committed.Task.WaitAsync(Timeout);
                (await observer.SecretNames.SingleAsync()).Name.ShouldBe(PasswordKey);
                var stored = await observer.SecretVersions.SingleAsync();
                stored.Encrypted.ShouldBeTrue();
                stored.EncryptionKeyId.ShouldBe("primary");
                stored.Payload.AsSpan().IndexOf(Encoding.UTF8.GetBytes(initial.Password)).ShouldBe(-1);
                await this.AssertBlockedAsync(sut);
                await this.AssertBlockedAsync(remote);
            }
            finally
            {
                sut.Traffic.Resume.TrySetResult();
            }
        }

        await sut.Traffic.Ready.Task.WaitAsync(Timeout);
        remote.Traffic.Snapshot().ShouldBe((0, 0, 0));
        await remote.Migrator.ReleaseAsync();
        await remote.Traffic.Ready.Task.WaitAsync(Timeout);

        // Assert. Neither blocked HTTP operations nor failed health checks are replayed after startup.
        foreach (var node in new[] { sut, remote })
        {
            await WaitForSignerAsync(node, initial);
            node.Traffic.Publications.ShouldBe(1);
            node.Traffic.Contexts.ShouldBeGreaterThan(0);
            node.Traffic.Connections.ShouldBeGreaterThan(0);
            node.Traffic.Commands.ShouldBeGreaterThan(0);
            (node.Configuration[PasswordKey] == initial.Password).ShouldBeTrue();
            node.Configuration[PfxKey].ShouldBeNull();
            foreach (var key in new[] { PasswordKey, PfxKey })
            {
                (await node.Secrets.ListVersionsAsync(key)).Value.Items.Single().Version.ShouldBe("1");
            }
        }

        this.requests.ShouldBeEmpty();
        foreach (var node in new[] { sut, remote })
        {
            await AssertSignerAsync(node, initial);
            (await node.Checks.TestAsync("shipping")).Value.State.ShouldBe("Healthy");
        }

        this.requests.Count(path => path == "/issuer/.well-known/openid-configuration").ShouldBe(2);
        this.requests.Count(path => path == "/issuer/token").ShouldBe(2);
        this.requests.Count(path => path == "/orders").ShouldBe(2);
        this.requests.Count(path => path == "/shipping-health").ShouldBe(2);

        // A manual reload must bypass the second host's warm password and PFX cache.
        await RotateAsync(sut, initial, second, passwordFirst: true);
        await AssertSignerAsync(remote, initial, renew: true);
        var reader = remote.Host.Services.GetRequiredService<ISecretProvider>();
        (await reader.GetAsync(PasswordKey)).Value.Info.Version.ShouldBe("1");
        (await reader.GetBinaryAsync(PfxKey)).Value.Info.Version.ShouldBe("1");
        var reload = await remote.Host.Services.GetRequiredService<ICertificateOperations>().ReloadAsync(CertificateName);
        reload.IsSuccess.ShouldBeTrue();
        reload.Value.Thumbprint.ShouldBe(second.Certificate.Thumbprint);
        await AssertSignerAsync(remote, second, renew: true);

        // Cache expiry alone must leave the loaded signer intact until the certificate worker checks again.
        await RotateAsync(sut, second, third, passwordFirst: false);
        this.clock.Advance(TimeSpan.FromMinutes(1));
        (await reader.GetAsync(PasswordKey)).Value.Info.Version.ShouldBe("3");
        await AssertSignerAsync(remote, second, renew: true);
        this.clock.Advance(TimeSpan.FromMinutes(14));
        await WaitForSignerAsync(remote, third);
        await AssertSignerAsync(remote, third, renew: true);
        foreach (var node in new[] { sut, remote })
        {
            node.Certificate.Generation.ShouldBe(3);
            node.Certificate.History.Count(attempt => attempt.Outcome == "Rotated").ShouldBe(2);
        }

        // The separate EF configuration provider has no automatic poll configured.
        (remote.Configuration[PasswordKey] == initial.Password).ShouldBeTrue();
        remote.Configuration.Reload();
        (remote.Configuration[PasswordKey] == third.Password).ShouldBeTrue();
        (await remote.Secrets.ListVersionsAsync(PfxKey)).Value.Items.Count.ShouldBe(3);
    }

    /// <summary>Removes the isolated SQLite file after both hosts have released their connections.</summary>
    /// <example><code>sut.Dispose();</code></example>
    public void Dispose() => this.directory.Delete(true);

    private string ConnectionString() => new SqliteConnectionStringBuilder
    {
        DataSource = Path.Combine(this.directory.FullName, "shipping.db"),
        Pooling = false
    }.ConnectionString;

    private static WebApplication BuildLocalPartner()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        return builder.Build();
    }

    private static string CreatePassword() => Convert.ToHexString(RandomNumberGenerator.GetBytes(20));

    private async Task AssertBlockedAsync(Node node)
    {
        var before = node.Traffic.Snapshot();
        var failure = await Should.ThrowAsync<OutboundRequestException>(() => node.Client.GetAsync("/orders").WaitAsync(Timeout));
        failure.Code.ShouldBe("SecretsNotReady");
        SecretFailure.Code(await node.Checks.TestAsync("shipping")).ShouldBe("SecretsNotReady");
        node.Checks.GetStatus("shipping").Value.TestedAt.ShouldBeNull();
        SecretFailure.Code(await node.Secrets.RefreshAsync(PasswordKey)).ShouldBe("SecretsNotReady");
        node.Configuration.Reload();
        node.Configuration[PasswordKey].ShouldBeNull();
        node.Traffic.Publications.ShouldBe(0);
        var checks = node.Host.Services.GetRequiredService<HealthCheckService>();
        var report = await checks.CheckHealthAsync(registration => registration.Name == "Secrets");
        report.Status.ShouldBe(HealthStatus.Unhealthy);
        node.Certificate.LoadState.ShouldBe(CertificateLoadState.Deferred);
        node.Certificate.Generation.ShouldBe(0);
        node.Certificate.LastLoadedAt.ShouldBeNull();
        node.Certificate.History.ShouldBeEmpty();
        var token = node.Host.Services.GetRequiredService<IAccessTokenStatusProvider>().GetStatus(TokenName).Value;
        token.AcquiredAt.ShouldBeNull();
        token.LastFailure.ShouldBe("SecretsNotReady");
        var client = node.Host.Services.GetRequiredService<IHttpClientStatusProvider>().GetStatus("shipping").Value;
        client.ResilienceEnabled.ShouldBeTrue();
        client.MetricsEnabled.ShouldBeTrue();
        client.Traffic.Attempts.ShouldBe(0);
        client.Traffic.Retries.ShouldBe(0);
        node.Traffic.Snapshot().ShouldBe(before);
        this.requests.ShouldBeEmpty();
    }

    private static async Task RotateAsync(Node node, Signer current, Signer replacement, bool passwordFirst)
    {
        Task<Result<SecretInfo>> WriteAsync(bool password) => password
            ? node.Secrets.SetAsync(PasswordKey, replacement.Password)
            : node.Secrets.SetAsync(PfxKey, replacement.Pfx, PfxType);

        var generation = node.Certificate.Generation;
        (await WriteAsync(passwordFirst)).IsSuccess.ShouldBeTrue();
        await WaitForAsync(() => node.Certificate.LastOutcome == "Failed");
        node.Certificate.Generation.ShouldBe(generation);
        node.Certificate.Thumbprint.ShouldBe(current.Certificate.Thumbprint);
        node.Certificate.IsAvailable.ShouldBeTrue();
        await AssertSignerAsync(node, current, renew: true);

        (await WriteAsync(!passwordFirst)).IsSuccess.ShouldBeTrue();
        await WaitForSignerAsync(node, replacement);
        node.Certificate.Generation.ShouldBe(generation + 1);
        node.Certificate.ErrorCode.ShouldBeNull();
        await AssertSignerAsync(node, current);
        await AssertSignerAsync(node, replacement, renew: true);
    }

    private static async Task AssertSignerAsync(Node node, Signer signer, bool renew = false)
    {
        if (renew)
        {
            var tokens = node.Host.Services.GetRequiredService<IAccessTokenProvider>();
            (await tokens.InvalidateAsync(TokenName)).IsSuccess.ShouldBeTrue();
        }

        using var response = await node.Client.GetAsync("/orders").WaitAsync(Timeout);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).ShouldBe(signer.Certificate.Thumbprint);
    }

    private static Task WaitForSignerAsync(Node node, Signer signer) =>
        WaitForAsync(() => node.Certificate is { IsAvailable: true } status && status.Thumbprint == signer.Certificate.Thumbprint);

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private async Task<Node> StartHostAsync(string connection, string origin, X509Certificate2 root, Signer initial, bool pause)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        var configuration = builder.Configuration;
        configuration["ConnectionStrings:Shipping"] = connection;
        configuration["Secrets:Encryption:ActiveKeyId"] = "primary";
        configuration["Secrets:Encryption:Keys:primary"] = this.encryptionKey;
        configuration["Secrets:Seeds:0:Key"] = PasswordKey;
        configuration["Secrets:Seeds:0:Value"] = initial.Password;
        configuration["Secrets:Seeds:1:Key"] = PfxKey;
        configuration["Secrets:Seeds:1:Value"] = Convert.ToBase64String(initial.Pfx);
        configuration["Secrets:Seeds:1:ContentType"] = PfxType;
        configuration["HttpClients:shipping:BaseAddress"] = origin;
        configuration["HttpClients:shipping:HealthCheck:Endpoint"] = "/shipping-health";

        var readiness = new DatabaseReadyService();
        var migrator = new DelayedMigrator(connection, readiness);
        var traffic = new DatabaseTraffic(pause);
        var services = builder.Services;
        services.AddSingleton<TimeProvider>(this.clock);
        services.AddSingleton<IDatabaseReadyService>(readiness);
        services.AddDbContext<ShippingContext>(options =>
        {
            Interlocked.Increment(ref traffic.Contexts);
            options.UseSqlite(configuration.GetConnectionString("Shipping"));
            options.AddInterceptors(traffic, new ConnectionCounter(traffic), new CommandCounter(traffic));
        });
        services.AddHostedService(_ => migrator);
        services.AddSecrets(secrets => secrets
            .WithEntityFramework<ShippingContext>(configuration, ef => ef.WithEncryption().WithSeeds().WithConfigurationProvider())
            .AllowSecretOperations());
        services.AddCertificates(certificates => certificates
            .Add("shipping-root", c => c.FromCertificate(root))
            .Add(CertificateName, c => c.FromSecret(PfxKey).WithPasswordFromSecret(PasswordKey)));
        services.AddAccessTokens(tokens => tokens.Add(TokenName, token => token
            .WithAuthority(origin + "/issuer")
            .WithTrustedCertificateAuthority("shipping-root")
            .WithClientId("shipping-service")
            .WithClientAssertionCertificate(CertificateName)
            .WithScopes("shipping.read")));
        services.AddHttpClient("shipping").Configure(configuration, client => client
            .WithTrustedCertificateAuthority("shipping-root")
            .WithAccessToken(TokenName)
            .WithMetrics()
            .WithResilience());

        var host = builder.Build();
        var source = ((IConfigurationRoot)configuration).Providers.OfType<SecretsConfigurationProvider>().Single();
        var subscription = ChangeToken.OnChange(source.GetReloadToken, () => Interlocked.Increment(ref traffic.Publications));
        host.Services.GetRequiredService<SecretChanges>().Ready += () => traffic.Ready.TrySetResult();
        try
        {
            await host.StartAsync().WaitAsync(Timeout);
            var client = host.Services.GetRequiredService<IHttpClientFactory>().CreateClient("shipping");
            return new Node(host, client, readiness, migrator, configuration, traffic, subscription);
        }
        catch
        {
            subscription.Dispose();
            host.Dispose();
            throw;
        }
    }

    private WebApplication BuildPartner(X509Certificate2 server, params Signer[] signers)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0,
            listen => listen.UseHttps(https =>
            {
                https.ServerCertificate = server;
                https.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
                https.ClientCertificateValidation = (presented, _, _) =>
                    signers.Any(signer => signer.Certificate.Thumbprint == presented.Thumbprint);
            })));
        var partner = builder.Build();
        var issued = new ConcurrentDictionary<string, string>();
        partner.Use(async (context, next) =>
        {
            this.requests.Enqueue(context.Request.Path.Value);
            if (context.Connection.ClientCertificate != null)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            await next(context);
        });
        partner.MapGet("/issuer/.well-known/openid-configuration", () => new
        {
            issuer = partner.Urls.Single() + "/issuer",
            token_endpoint = partner.Urls.Single() + "/issuer/token",
            token_endpoint_auth_methods_supported = new[] { "private_key_jwt" }
        });
        partner.MapPost("/issuer/token", async (HttpContext context) =>
        {
            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            if (form["client_id"] != "shipping-service" || form["scope"] != "shipping.read" ||
                form["grant_type"] != "client_credentials" || form.ContainsKey("client_secret") ||
                form["client_assertion_type"] != "urn:ietf:params:oauth:client-assertion-type:jwt-bearer")
            {
                return Results.Unauthorized();
            }

            var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
            var principal = handler.ValidateToken(form["client_assertion"], new TokenValidationParameters
            {
                ValidIssuer = "shipping-service",
                ValidAudience = partner.Urls.Single() + "/issuer/token",
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                IssuerSigningKeys = signers.Select(signer => new X509SecurityKey(signer.Certificate)),
                CryptoProviderFactory = new CryptoProviderFactory { CacheSignatureProviders = false },
                LifetimeValidator = (start, end, _, _) =>
                    start <= this.clock.GetUtcNow().UtcDateTime && end > this.clock.GetUtcNow().UtcDateTime
            }, out var assertion);
            if (principal.FindFirst("sub")?.Value != "shipping-service" || assertion.SigningKey is not X509SecurityKey key)
            {
                return Results.Unauthorized();
            }

            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            issued.TryAdd("Bearer " + token, key.Certificate.Thumbprint);
            return Results.Json(new { access_token = token, token_type = "Bearer", expires_in = 3600 });
        });

        Microsoft.AspNetCore.Http.IResult Authorize(HttpContext context) =>
            issued.TryGetValue(context.Request.Headers.Authorization.ToString(), out var thumbprint)
                ? Results.Text(thumbprint) : Results.Unauthorized();

        partner.MapGet("/orders", Authorize);
        partner.MapGet("/shipping-health", Authorize);
        return partner;
    }

    private static X509Certificate2 CreateCertificateAuthority()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Shipping test CA", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(90));
    }

    private static X509Certificate2 CreateServerCertificate(X509Certificate2 root)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], true));
        using var server = request.Create(root, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(60),
            RandomNumberGenerator.GetBytes(16));
        return server.CopyWithPrivateKey(key);
    }

    private static Signer CreateSigner()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Shipping signer", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        var password = CreatePassword();
        using var signer = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(60));
        return new Signer(X509CertificateLoader.LoadCertificate(signer.RawData), password, signer.Export(X509ContentType.Pfx, password));
    }

    private sealed record Signer(X509Certificate2 Certificate, string Password, byte[] Pfx) : IDisposable
    {
        void IDisposable.Dispose() => this.Certificate.Dispose();
    }

    private sealed record Node(IHost Host, HttpClient Client, DatabaseReadyService Readiness, DelayedMigrator Migrator,
        IConfigurationRoot Configuration, DatabaseTraffic Traffic, IDisposable Subscription) : IAsyncDisposable
    {
        public readonly ISecretService Secrets = Host.Services.GetRequiredService<ISecretService>();
        public readonly IExternalApiCheck Checks = Host.Services.GetRequiredService<IExternalApiCheck>();

        /// <summary>Reads the current signer without triggering acquisition or a new load.</summary>
        /// <example><code>var generation = node.Certificate.Generation;</code></example>
        public CertificateStatus Certificate =>
            this.Host.Services.GetRequiredService<ICertificateStatusProvider>().GetStatus(CertificateName).Value;

        async ValueTask IAsyncDisposable.DisposeAsync()
        {
            this.Traffic.Resume.TrySetResult();
            this.Subscription.Dispose();
            this.Client.Dispose();
            using (this.Host)
            {
                await this.Host.StopAsync().WaitAsync(Timeout);
            }
        }
    }

    private sealed class ShippingContext(DbContextOptions<ShippingContext> options) : DbContext(options), ISecretsContext
    {
        /// <inheritdoc />
        /// <example><code>var rows = db.SecretNames;</code></example>
        public DbSet<SecretNameEntity> SecretNames { get; set; }

        /// <inheritdoc />
        /// <example><code>var rows = db.SecretVersions;</code></example>
        public DbSet<SecretVersionEntity> SecretVersions { get; set; }

        /// <inheritdoc />
        /// <example><code>var rows = db.SecretEncryptionKeys;</code></example>
        public DbSet<SecretEncryptionKeyEntity> SecretEncryptionKeys { get; set; }
    }

    private sealed class DelayedMigrator(string connection, DatabaseReadyService readiness) : BackgroundService
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Allows the host's schema check to finish and waits for its named readiness signal.</summary>
        /// <example><code>await node.Migrator.ReleaseAsync();</code></example>
        public Task ReleaseAsync()
        {
            this.release.TrySetResult();
            return this.ExecuteTask.WaitAsync(Timeout);
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await this.release.Task.WaitAsync(stoppingToken);
            // Use an independent context so migration work cannot mask any Secrets database activity.
            var options = new DbContextOptionsBuilder<ShippingContext>().UseSqlite(connection).Options;
            await using var db = new ShippingContext(options);
            await db.Database.EnsureCreatedAsync(stoppingToken);
            readiness.SetReady(nameof(ShippingContext));
        }
    }

    private sealed class DatabaseTraffic(bool pause) : DbTransactionInterceptor
    {
        public readonly TaskCompletionSource Committed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Contexts;
        public int Connections;
        public int Commands;
        public int Publications;

        /// <summary>Captures activity outside the application's migration context.</summary>
        /// <example><code>var before = traffic.Snapshot();</code></example>
        public (int, int, int) Snapshot() => (this.Contexts, this.Connections, this.Commands);

        /// <inheritdoc />
        /// <example><code>await traffic.Committed.Task;</code></example>
        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (pause && this.Committed.TrySetResult())
            {
                await this.Resume.Task.WaitAsync(Timeout, cancellationToken);
            }
        }
    }

    private sealed class ConnectionCounter(DatabaseTraffic traffic) : DbConnectionInterceptor
    {
        /// <inheritdoc />
        /// <example><code>var count = traffic.Connections;</code></example>
        public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
        {
            Interlocked.Increment(ref traffic.Connections);
            return result;
        }

        /// <inheritdoc />
        /// <example><code>var count = traffic.Connections;</code></example>
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref traffic.Connections);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class CommandCounter(DatabaseTraffic traffic) : DbCommandInterceptor
    {
        /// <inheritdoc />
        /// <example><code>var count = traffic.Commands;</code></example>
        public override InterceptionResult<DbCommand> CommandCreating(CommandCorrelatedEventData eventData, InterceptionResult<DbCommand> result)
        {
            Interlocked.Increment(ref traffic.Commands);
            return result;
        }
    }
}
