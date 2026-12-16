// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities;

using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>Exercises the complete named credential chain against a TLS issuer and a protected partner endpoint.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ShippingChainTests</code></example>
[Trait("IntegrationPhase", "08")]
public sealed class ShippingChainTests
{
    /// <summary>Proves that signing and explicit certificate binding have different wire identities, including during a health check.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ResolveShippingAsync</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResolveShippingAsync(bool bound)
    {
        using var key = RSA.Create(2048);
        using var certificate = CreateCertificate(key, "shipping-client");
        using var serverKey = RSA.Create(2048);
        using var server = CreateCertificate(serverKey, "localhost");
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0,
            listen => listen.UseHttps(https =>
            {
                https.ServerCertificate = server;
                https.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
                https.ClientCertificateValidation = (presented, _, _) => presented.Thumbprint == certificate.Thumbprint;
            })));
        await using var partner = builder.Build();
        var issuer = "";
        var discoveryCalls = 0;
        var acquisitions = 0;
        var apiCalls = 0;
        var healthCalls = 0;
        partner.MapGet("/issuer/.well-known/openid-configuration", (HttpContext context) =>
        {
            Interlocked.Increment(ref discoveryCalls);
            if (context.Request.Headers.ContainsKey("Authorization") || context.Connection.ClientCertificate != null)
            {
                return Results.Unauthorized();
            }

            return Results.Json(new
            {
                issuer,
                token_endpoint = issuer + "/token",
                token_endpoint_auth_methods_supported = new[] { bound ? "tls_client_auth" : "private_key_jwt" }
            });
        });
        partner.MapPost("/issuer/token", async (HttpContext context) =>
        {
            Interlocked.Increment(ref acquisitions);
            var form = await context.Request.ReadFormAsync();
            var valid = form["client_id"] == "shipping-service" && form["scope"] == "shipping.read" &&
                form["grant_type"] == "client_credentials" && !form.ContainsKey("client_secret") &&
                !context.Request.Headers.ContainsKey("Authorization") &&
                (bound
                    ? context.Connection.ClientCertificate?.Thumbprint == certificate.Thumbprint && !form.ContainsKey("client_assertion")
                    : context.Connection.ClientCertificate == null && VerifyAssertion(form["client_assertion"], key, issuer + "/token"));
            return valid ? Results.Json(new { access_token = "sample-issued", expires_in = 3600, token_type = "Bearer" }) : Results.Unauthorized();
        });
        partner.MapGet("/orders", (HttpContext context) =>
        {
            Interlocked.Increment(ref apiCalls);
            return context.Request.Headers.Authorization == "Bearer sample-issued" &&
                context.Connection.ClientCertificate?.Thumbprint == (bound ? certificate.Thumbprint : null)
                ? Results.NoContent() : Results.Unauthorized();
        });
        partner.MapGet("/health", (HttpContext context) =>
        {
            Interlocked.Increment(ref healthCalls);
            return context.Connection.ClientCertificate == null && !context.Request.Headers.ContainsKey("Authorization")
                ? Results.NoContent() : Results.Unauthorized();
        });
        await partner.StartAsync();
        var origin = partner.Urls.Single();
        issuer = origin + "/issuer";
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(18));
        var binary = new SecretRecord(new SecretInfo("shipping-pfx", IsBinary: true, ContentType: "application/x-pkcs12"),
            certificate.Export(X509ContentType.Pfx, password));
        await using var sut = IntegrationTestHost.BuildHost(services =>
        {
            services.AddSecrets(secrets => secrets.WithInMemory([binary, SecretRecord.FromText("shipping-password", password)]));
            services.AddCertificates(certificates => certificates.Add("shipping-client", c => c.FromSecret("shipping-pfx")
                .WithPasswordFromSecret("shipping-password")));
            services.AddAccessTokens(tokens => tokens.Add("shipping-token", token =>
            {
                token.WithAuthority(issuer).WithClientId("shipping-service").WithScopes("shipping.read").IgnoreServerCertificateValidation();
                if (bound)
                {
                    token.WithClientCertificate("shipping-client").WithCertificateBinding();
                }
                else
                {
                    token.WithClientAssertionCertificate("shipping-client");
                }
            }));
            services.AddHttpClient("shipping").Configure(client =>
            {
                client.WithBaseAddress(origin).WithAccessToken("shipping-token").IgnoreServerCertificateValidation()
                    .WithHealthCheck("/health", check => check.AllowAnonymous());
                if (bound)
                {
                    client.WithClientCertificate("shipping-client");
                }
            });
        });

        using var client = sut.Services.GetRequiredService<IHttpClientFactory>().CreateClient("shipping");
        using var response = await client.GetAsync("/orders");
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var probe = await sut.Services.GetRequiredService<IExternalApiCheck>().TestAsync("shipping");
        probe.Value.State.ShouldBe("Healthy");
        using var second = await client.GetAsync("/orders");
        second.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        healthCalls.ShouldBe(1);
        apiCalls.ShouldBe(2);
        acquisitions.ShouldBe(1);
        discoveryCalls.ShouldBe(1);
        await partner.StopAsync();
    }

    /// <summary>Prevents an acquisition callback from waiting for its own shared operation.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~CustomSource_Reentry</code></example>
    [Fact]
    public async Task CustomSource_Reentry_IsTerminalForThatCallPathOnly()
    {
        using var wire = new IntegrationTestHost.Transport(_ => new HttpResponseMessage());
        var calls = 0;
        await using var sut = IntegrationTestHost.BuildHost(services =>
        {
            services.AddAccessTokens(tokens => tokens
                .Add("shipping-token", token => token.FromFactory(async (sp, ct) =>
                {
                    Interlocked.Increment(ref calls);
                    using var client = sp.GetRequiredService<IHttpClientFactory>().CreateClient("shipping");
                    using var response = await client.GetAsync("/orders", ct);
                    return Result<AccessToken>.Success(new AccessToken("unexpected", DateTimeOffset.UtcNow.AddHours(1)));
                }))
                .Add("independent", token => token.FromToken("unrelated", DateTimeOffset.UtcNow.AddHours(1))));
            services.AddHttpClient("shipping").ConfigurePrimaryHttpMessageHandler(() => wire)
                .Configure(c => c.WithBaseAddress("https://shipping.invalid").WithAccessToken("shipping-token").WithResilience());
        });

        var provider = sut.Services.GetRequiredService<IAccessTokenProvider>();
        var pending = provider.GetAsync("shipping-token");
        (await provider.GetAsync("independent")).IsSuccess.ShouldBeTrue();
        var blocked = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        blocked.Errors.Single().ShouldBeOfType<IntegrationError>().Code.ShouldBe("CircularDependency");
        calls.ShouldBe(1);
        wire.Calls.ShouldBe(0);
    }

    private static bool VerifyAssertion(string encoded, RSA key, string audience)
    {
        if (encoded?.Split('.') is not [var header, var payload, var signature])
        {
            return false;
        }

        using var claims = JsonDocument.Parse(System.Buffers.Text.Base64Url.DecodeFromChars(payload));
        return claims.RootElement.GetProperty("aud").GetString() == audience &&
            claims.RootElement.GetProperty("iss").GetString() == "shipping-service" &&
            claims.RootElement.GetProperty("sub").GetString() == "shipping-service" &&
            key.VerifyData(Encoding.ASCII.GetBytes(header + "." + payload), System.Buffers.Text.Base64Url.DecodeFromChars(signature),
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    private static X509Certificate2 CreateCertificate(RSA key, string name)
    {
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(90));
    }
}
