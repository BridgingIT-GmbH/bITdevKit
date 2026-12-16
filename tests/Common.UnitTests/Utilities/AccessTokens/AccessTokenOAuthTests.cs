// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common.UnitTests.Utilities;

using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

/// <summary>Exercises the client credentials protocol against isolated, ephemeral loopback issuers.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~AccessTokenOAuthTests</code></example>
[Trait("IntegrationPhase", "08")]
public sealed class AccessTokenOAuthTests
{
    /// <summary>Verifies exact path-based discovery and metadata expiry, independent of the token cache.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GetAsync_Discovery_CoalescesAndRefreshesMetadata</code></example>
    [Theory]
    [InlineData(true, "/.well-known/oauth-authorization-server/tenant")]
    [InlineData(false, "/tenant/.well-known/openid-configuration")]
    public async Task GetAsync_Discovery_CoalescesAndRefreshesMetadata(bool oauth, string path)
    {
        await using var issuer = CreateServer();
        var authority = "";
        var metadata = 0;
        var acquisitions = 0;
        issuer.MapGet(path, (HttpContext context) =>
        {
            Interlocked.Increment(ref metadata);
            context.Response.Headers.CacheControl = "max-age=20";
            return context.Request.Headers.ContainsKey("Authorization") ? Results.Unauthorized()
                : Results.Json(new { issuer = authority, token_endpoint = authority + "/token" });
        });
        issuer.MapPost("/tenant/token", async (HttpContext context) =>
        {
            var form = await context.Request.ReadFormAsync();
            var expected = Convert.ToBase64String(Encoding.ASCII.GetBytes("name%3Aone:secret%3A%2B+two"));
            if (context.Request.Headers.Authorization != "Basic " + expected || form["grant_type"] != "client_credentials" ||
                form["scope"] != "shipping.read orders.read" || form.ContainsKey("client_secret"))
            {
                return Results.Unauthorized();
            }

            return Issue($"token-{Interlocked.Increment(ref acquisitions)}");
        });
        await issuer.StartAsync();
        authority = issuer.Urls.Single() + "/tenant";
        await using var host = IntegrationTestHost.BuildHost(services => services.AddAccessTokens(tokens =>
        {
            foreach (var name in new[] { "shipping", "orders" })
            {
                tokens.Add(name, t =>
                {
                    t.WithAuthority(authority).WithClientId("name:one").WithClientSecret("secret:+ two")
                        .WithScopes("shipping.read", "orders.read");
                    if (oauth) { t.WithOAuthDiscovery(); }
                });
            }
        }));
        var sut = host.Services.GetRequiredService<IAccessTokenProvider>();
        var tokens = await Task.WhenAll(sut.GetAsync("shipping"), sut.GetAsync("orders"));
        tokens.All(r => r.IsSuccess).ShouldBeTrue();
        acquisitions.ShouldBe(2);
        metadata.ShouldBe(1);
        await sut.RenewAsync("shipping");
        metadata.ShouldBe(1);
        host.Clock.Advance(TimeSpan.FromSeconds(21));
        (await sut.RenewAsync("orders")).IsSuccess.ShouldBeTrue();
        metadata.ShouldBe(2);
        acquisitions.ShouldBe(4);
    }

    /// <summary>Rechecks the destination and authentication method on shared metadata hits.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GetAsync_CachedMetadata_DoesNotGrantTrustToAnotherRegistration</code></example>
    [Fact]
    public async Task GetAsync_CachedMetadata_DoesNotGrantTrustToAnotherRegistration()
    {
        await using var destination = CreateServer();
        var received = 0;
        destination.MapPost("/token", () => Issue($"accepted-{Interlocked.Increment(ref received)}"));
        await destination.StartAsync();
        var origin = destination.Urls.Single();

        await using var issuer = CreateServer();
        var authority = "";
        var metadata = 0;
        issuer.MapGet("/tenant/.well-known/openid-configuration", () =>
        {
            Interlocked.Increment(ref metadata);
            return Results.Json(new
            {
                issuer = authority,
                token_endpoint = origin + "/token",
                token_endpoint_auth_methods_supported = new[] { "client_secret_post" }
            });
        });
        await issuer.StartAsync();
        authority = issuer.Urls.Single() + "/tenant";
        await using var host = IntegrationTestHost.BuildHost(services => services.AddAccessTokens(tokens =>
        {
            foreach (var name in new[] { "allowed", "basic", "untrusted" })
            {
                tokens.Add(name, t =>
                {
                    t.WithAuthority(authority).WithClientId("client").WithClientSecret("test");
                    if (name != "basic") { t.WithClientSecretPost(); }

                    if (name != "untrusted") { t.WithTrustedTokenOrigin(origin); }
                });
            }
        }));
        var sut = host.Services.GetRequiredService<IAccessTokenProvider>();

        (await sut.GetAsync("allowed")).IsSuccess.ShouldBeTrue();
        Error(await sut.GetAsync("basic")).ShouldBe("MethodNotSupported");
        Error(await sut.GetAsync("untrusted")).ShouldBe("DestinationDenied");
        received.ShouldBe(1);
        metadata.ShouldBe(1);
    }

    /// <summary>Blocks an issuer path mismatch and forbids redirects at discovery and token endpoints.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GetAsync_UntrustedMetadataOrRedirect_NeverFollowsRedirectOrChangesMethod</code></example>
    [Fact]
    public async Task GetAsync_UntrustedMetadataOrRedirect_NeverFollowsRedirectOrChangesMethod()
    {
        await using var issuer = CreateServer();
        var destination = "";
        var redirected = 0;
        var basic = 0;
        var form = 0;
        issuer.MapGet("/tenant/.well-known/openid-configuration", () =>
            Results.Json(new { issuer = destination + "/different", token_endpoint = destination + "/other" }));
        issuer.MapGet("/other/.well-known/openid-configuration", () => Results.Redirect("/other"));
        issuer.MapPost("/redirect", () => Results.Redirect("/other", preserveMethod: true));
        issuer.MapPost("/unauthorized", (HttpContext context) =>
        {
            if (context.Request.Headers.ContainsKey("Authorization")) { basic++; }
            else { form++; }

            return Results.Unauthorized();
        });
        issuer.MapMethods("/other", ["GET", "POST"], () => Issue($"leaked-{Interlocked.Increment(ref redirected)}"));
        await issuer.StartAsync();
        destination = issuer.Urls.Single();
        await using var host = IntegrationTestHost.BuildHost(services => services.AddAccessTokens(tokens =>
        {
            foreach (var name in new[] { "tenant", "other", "redirect", "unauthorized" })
            {
                tokens.Add(name, t =>
                {
                    var path = destination + "/" + name;
                    var token = name is "tenant" or "other" ? t.WithAuthority(path) : t.WithTokenEndpoint(path);
                    token.WithClientId("client").WithClientSecret("test");
                });
            }
        }));
        var sut = host.Services.GetRequiredService<IAccessTokenProvider>();
        Error(await sut.GetAsync("tenant")).ShouldBe("InvalidDiscovery");
        Error(await sut.GetAsync("other")).ShouldBe("InvalidDiscovery");
        Error(await sut.GetAsync("redirect")).ShouldBe("RemoteRejection");
        Error(await sut.GetAsync("unauthorized")).ShouldBe("RemoteRejection");
        (basic, form, redirected).ShouldBe((1, 0, 0));
    }

    /// <summary>Rereads credentials only when acquiring, sending an intentional blank to a development issuer.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~RenewAsync_ConfigurationReference_UsesReplacementWithoutAnonymousFallback</code></example>
    [Fact]
    public async Task RenewAsync_ConfigurationReference_UsesReplacementWithoutAnonymousFallback()
    {
        await using var issuer = CreateServer();
        var received = new ConcurrentQueue<string>();
        issuer.MapPost("/token", async (HttpContext context) =>
        {
            var form = await context.Request.ReadFormAsync();
            if (context.Request.Headers.ContainsKey("Authorization") || form["client_id"] != "client" || !form.ContainsKey("client_secret"))
            {
                return Results.Unauthorized();
            }

            received.Enqueue(form["client_secret"].ToString());
            return Issue("credential-result");
        });
        await issuer.StartAsync();
        var configuration = new ConfigurationManager
        {
            ["AccessTokens:shipping:ClientId"] = "client",
            ["AccessTokens:shipping:TokenEndpoint"] = issuer.Urls.Single() + "/token",
            ["AccessTokens:shipping:ClientSecret"] = "",
            ["AccessTokens:shipping:AuthenticationMethod"] = "client_secret_post"
        };
        await using var host = IntegrationTestHost.BuildHost(services => services.AddAccessTokens(configuration));
        var sut = host.Services.GetRequiredService<IAccessTokenProvider>();
        var first = await sut.GetRequiredAsync("shipping");
        configuration["AccessTokens:shipping:ClientSecret"] = "next";
        (await sut.GetRequiredAsync("shipping")).ShouldBeSameAs(first);
        (await sut.RenewAsync("shipping")).IsSuccess.ShouldBeTrue();
        configuration["AccessTokens:shipping:ClientSecret"] = null;
        Error(await sut.RenewAsync("shipping")).ShouldBe("CredentialFailure");
        received.ToArray().ShouldBe(["", "next"]);
    }

    /// <summary>A required client secret rejects blank values before contacting an issuer and recovers on replacement.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~RenewAsync_RequiredClientSecret</code></example>
    [Fact]
    public async Task RenewAsync_RequiredClientSecret_RejectsBlankValuesBeforeDispatch()
    {
        await using var issuer = CreateServer();
        var requests = 0;
        issuer.MapPost("/token", () =>
        {
            Interlocked.Increment(ref requests);
            return Issue("credential-result");
        });
        await issuer.StartAsync();
        var configuration = new ConfigurationManager { ["Partner:Secret"] = " " };
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            services.AddSingleton<IConfiguration>(configuration);
            services.AddAccessTokens(tokens => tokens.Add("partner", token => token.WithClientId("client")
                .WithTokenEndpoint(issuer.Urls.Single() + "/token").WithClientSecretFromConfiguration("Partner:Secret", allowEmpty: false)));
        });
        var sut = host.Services.GetRequiredService<IAccessTokenProvider>();

        Error(await sut.GetAsync("partner")).ShouldBe("CredentialFailure");
        requests.ShouldBe(0);
        configuration["Partner:Secret"] = "replacement";
        (await sut.RenewAsync("partner")).IsSuccess.ShouldBeTrue();
        requests.ShouldBe(1);
    }

    /// <summary>One client cannot reuse a token from an HTTP issuer when it requires HTTPS. Its sibling still works.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~SendAsync_CachedTokenFromHttpIssuer</code></example>
    [Fact]
    public async Task SendAsync_CachedTokenFromHttpIssuer_EnforcesEachClientTransport()
    {
        // Arrange
        await using var issuer = CreateServer();
        var acquisitions = 0;
        issuer.MapPost("/token", () =>
        {
            Interlocked.Increment(ref acquisitions);
            return Issue("test-bearer");
        });
        await issuer.StartAsync();
        using var wire = new IntegrationTestHost.Transport(request =>
        {
            request.Headers.Authorization.ShouldNotBeNull();
            request.Headers.Authorization.Parameter.ShouldBe("test-bearer");
            return new HttpResponseMessage();
        });
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            services.AddAccessTokens(tokens => tokens.Add("partner", token => token.WithClientId("client")
                .WithTokenEndpoint(issuer.Urls.Single() + "/token").WithClientSecret("test")));
            foreach (var name in new[] { "local", "shipping" })
            {
                services.AddHttpClient(name).Configure(client => client.WithBaseAddress("https://api.invalid/")
                    .WithAccessToken("partner").RequireAuthentication().RequireHttps(name == "shipping"))
                    .ConfigurePrimaryHttpMessageHandler(() => wire);
            }
        });
        var factory = host.Services.GetRequiredService<IHttpClientFactory>();
        using var local = factory.CreateClient("local");
        using var sut = factory.CreateClient("shipping");

        // Act
        using var first = await local.GetAsync("rates");
        var error = await Should.ThrowAsync<OutboundRequestException>(() => sut.GetAsync("rates"));
        using var second = await local.GetAsync("rates");

        // Assert
        first.IsSuccessStatusCode.ShouldBeTrue();
        second.IsSuccessStatusCode.ShouldBeTrue();
        error.Code.ShouldBe("ConfigurationError");
        acquisitions.ShouldBe(1);
        wire.Calls.ShouldBe(2);
    }

    /// <summary>Secrets readiness blocks before discovery, while issuer failures remain independent.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GetAsync_SecretsReadiness_SkipsDiscoveryAndPreservesEarlierIssuerFailure</code></example>
    [Fact]
    public async Task GetAsync_SecretsReadiness_SkipsDiscoveryAndPreservesEarlierIssuerFailure()
    {
        await using var issuer = CreateServer();
        var calls = 0;
        issuer.MapPost("/token", () =>
        {
            calls++;
            return Results.Unauthorized();
        });
        await issuer.StartAsync();
        var secrets = Substitute.For<ISecretProvider>();
        secrets.GetAsync("key", Arg.Any<CancellationToken>()).Returns(
            Result<SecretValue>.Failure(new IntegrationError("SecretsNotReady", "secret-marker")),
            Result<SecretValue>.Success(new SecretValue(SecretRecord.FromText("key", "secret-marker"))),
            Result<SecretValue>.Failure(new IntegrationError("SecretUnavailable", "secret-marker")));
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            services.AddSingleton(secrets);
            services.AddAccessTokens(tokens => tokens.Add("shipping", t => t.WithTokenEndpoint(issuer.Urls.Single() + "/token")
                .WithClientId("shipping").WithClientSecretFromSecrets("key")));
        });
        var sut = host.Services.GetRequiredService<AccessTokenProvider>();
        Error(await sut.GetAsync("shipping")).ShouldBe("SecretsNotReady");
        sut.GetStatus("shipping").Value.Health.ShouldBeNull();
        calls.ShouldBe(0);
        Error(await sut.GetAsync("shipping")).ShouldBe("RemoteRejection");
        Error(await sut.RenewAsync("shipping")).ShouldBe("SecretUnavailable");
        sut.GetStatus("shipping").Value.Health.ShouldBe(HealthStatus.Unhealthy);
        sut.GetStatus("shipping").Value.LastFailure.ShouldBe("SecretUnavailable");
        calls.ShouldBe(1);
        host.Events.Any(e => e.Text.Contains("secret-marker")).ShouldBeFalse();
    }

    /// <summary>Validates the specific issuer requirements before any credential lookup.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GetAsync_RequireHttps_RejectsInsecureEndpointsAndBypassBeforeLookup</code></example>
    [Fact]
    public async Task GetAsync_RequireHttps_RejectsInsecureEndpointsAndBypassBeforeLookup()
    {
        var secrets = Substitute.For<ISecretProvider>();
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            services.AddSingleton(secrets);
            services.AddAccessTokens(tokens => tokens
                .Add("http", t => t.RequireHttps().WithTokenEndpoint("http://local.invalid/token").WithClientId("client").WithClientSecretFromSecrets("key"))
                .Add("bypass", t => t.RequireHttps().IgnoreServerCertificateValidation().WithAuthority("https://id.invalid").WithClientId("client").WithClientSecretFromSecrets("key")));
        });
        var sut = host.Services.GetRequiredService<IAccessTokenProvider>();
        Error(await sut.GetAsync("http")).ShouldBe("ConfigurationError");
        Error(await sut.GetAsync("bypass")).ShouldBe("ConfigurationError");
        await secrets.DidNotReceiveWithAnyArgs().GetAsync(default, default);
    }

    /// <summary>Confirms one forced renewal for concurrent rejections while stale and simulated challenges leave the cache intact.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~RejectAsync_StaleAndSimulatedChallenge_PreservesSharedReplacement</code></example>
    [Fact]
    public async Task RejectAsync_StaleAndSimulatedChallenge_PreservesSharedReplacement()
    {
        var calls = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = IntegrationTestHost.BuildHost(services => services.AddAccessTokens(tokens => tokens.Add("shipping",
            t => t.WithLifetime(TimeSpan.FromHours(1)).FromFactory(async (_, ct) =>
            {
                var number = Interlocked.Increment(ref calls);
                if (number == 2) { await release.Task.WaitAsync(ct); }

                return new AccessToken($"response-{number}");
            }))));
        var sut = host.Services.GetRequiredService<IAccessTokenProvider>();
        var sent = await sut.GetRequiredAsync("shipping");
        var pending = Enumerable.Range(1, 10).Select(_ => sut.RejectAsync("shipping", sent)).ToArray();
        release.SetResult();
        var replacements = await Task.WhenAll(pending);
        var replacement = replacements[0].Value;
        replacements.All(r => ReferenceEquals(r.Value, replacement)).ShouldBeTrue();
        calls.ShouldBe(2);
        (await sut.RejectAsync("shipping", sent)).Value.ShouldBeSameAs(replacement);
        var simulated = await sut.RejectAsync("shipping", replacement, simulated: true);
        simulated.Value.ShouldNotBeSameAs(replacement);
        (await sut.GetRequiredAsync("shipping")).ShouldBeSameAs(replacement);
        Error(await sut.RejectAsync("shipping", replacement, renew: false)).ShouldBe("Rejected");
        calls.ShouldBe(3);
        (await sut.GetRequiredAsync("shipping")).Value.ShouldBe("response-4");
    }

    /// <summary>A real rejection during renewal retires only the sent credential and joins the active source call.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~RejectAsync_ActiveRenewal</code></example>
    [Fact]
    public async Task RejectAsync_ActiveRenewal_JoinsWithoutAllowingRejectedFallback()
    {
        var calls = 0;
        var renewal = new TaskCompletionSource<Result<AccessToken>>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = IntegrationTestHost.BuildHost(services => services.AddAccessTokens(tokens => tokens.Add("shipping",
            t => t.WithLifetime(TimeSpan.FromHours(1)).FromFactory((_, _) => Interlocked.Increment(ref calls) == 1
                ? Task.FromResult(Result<AccessToken>.Success(new AccessToken("sent"))) : renewal.Task))));
        var sut = host.Services.GetRequiredService<AccessTokenProvider>();
        var sent = await sut.GetRequiredAsync("shipping");
        var manual = sut.RenewAsync("shipping");
        var request = sut.RejectAsync("shipping", sent);
        sut.GetStatus("shipping").Value.IsUsable.ShouldBeFalse();
        renewal.SetResult(new AccessToken("replacement"));
        var renewed = await manual;
        renewed.IsSuccess.ShouldBeTrue();
        (await request).Value.ShouldBeSameAs(renewed.Value);
        calls.ShouldBe(2);
    }

    private static string Error(Result<AccessToken> result) => result.Errors.Single().ShouldBeOfType<IntegrationError>().Code;

    private static Microsoft.AspNetCore.Http.IResult Issue(string value) =>
        Results.Json(new { access_token = value, expires_in = 3600, token_type = "Bearer" });

    private static WebApplication CreateServer()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        return builder.Build();
    }
}
