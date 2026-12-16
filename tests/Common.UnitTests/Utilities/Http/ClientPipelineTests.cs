// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common.UnitTests.Utilities.Http;

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>Exercises the complete named factory pipeline against controlled, counting transports.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ClientPipelineTests</code></example>
[Trait("IntegrationPhase", "05")]
public sealed partial class ClientPipelineTests
{
    private const string BaseAddress = "https://shipping.invalid/";
    private const string Marker = "synthetic-credential-marker";

    /// <summary>Composes typed, named and hybrid registrations while preserving correlation and explicit flags.</summary>
    /// <example><code>await Configure_ByConvention_BindsEachNameOnce();</code></example>
    [Fact]
    public async Task Configure_ByConvention_BindsEachNameOnce()
    {
        var config = Settings(("BaseAddress", BaseAddress), ("HealthCheck:Endpoint", "/probe"),
            ("Headers:Accept", "application/json"), ("Chaos:Enabled", "true"), ("Metrics:Enabled", "true"));
        config["HttpClients:Carrier:BaseAddress"] = "https://carrier.invalid/";
        string correlation = null;
        using var wire = new IntegrationTestHost.Transport(request =>
        {
            correlation = request.Headers.GetValues(CorrelationId.HeaderName).Single();
            return new();
        });
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            var builder = services.AddHttpClient("shipping").ConfigurePrimaryHttpMessageHandler(() => wire).AddCorrelationIdPropagation();
            builder.Configure(config, c => c.WithMetrics(false).WithChaos(chaos => chaos.Enabled(false))).ShouldBeSameAs(builder);
            builder.Configure(c => c.WithResilience()).ShouldBeSameAs(builder);
            services.AddHttpClient<Carrier>().Configure(config);
            services.AddHttpClient("unrelated");
        });
        var clients = host.Services.GetRequiredService<IHttpClientStatusProvider>();
        using var sut = Create(host);
        using var context = CorrelationId.BeginScope("shipping-test");
        using var response = await sut.GetAsync("orders");

        correlation.ShouldBe("shipping-test");
        wire.Calls.ShouldBe(1);
        sut.BaseAddress.ShouldBe(new Uri(BaseAddress));
        sut.DefaultRequestHeaders.Accept.Single().MediaType.ShouldBe("application/json");
        host.Services.GetRequiredService<Carrier>().Address.ShouldBe(new Uri("https://carrier.invalid"));
        clients.GetStatus().Value.Count.ShouldBe(2);
        var status = clients.GetStatus("shipping").Value;
        status.Traffic.Requests.ShouldBe(1);
        status.MetricsEnabled.ShouldBeFalse();
        status.ChaosEnabled.ShouldBeFalse();
        status.ResilienceEnabled.ShouldBeTrue();
        var health = host.Services.GetRequiredService<IHttpClientHealthTransport>().GetOptions("shipping").Value;
        health.Endpoint.ShouldBe("/probe");
        health.Timeout.ShouldBe(TimeSpan.FromSeconds(5));
    }

    /// <summary>Displaces Basic before any password lookup, preserving a separate API key even on bearer failure.</summary>
    /// <example><code>await Configure_BearerOverride_NeverUsesBasic(false);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Configure_BearerOverride_NeverUsesBasic(bool available)
    {
        var config = Settings(("BaseAddress", BaseAddress), ("Basic:UserName", "user"), ("Basic:PasswordSecret", "displaced"),
            ("ApiKey:Secret", "selected"));
        var secrets = Substitute.For<ISecretProvider>();
        secrets.GetAsync("selected", Arg.Any<CancellationToken>()).Returns(Secret(Marker));
        var observed = new List<string>();
        using var wire = new IntegrationTestHost.Transport(request =>
        {
            observed.Add(request.Headers.Authorization + " " + request.Headers.GetValues("X-Api-Key").Single());
            return new();
        });
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            services.AddSingleton(secrets);
            services.AddAccessTokens(tokens => tokens.Add("ticket", t => t.FromFactory((_, _) =>
                Task.FromResult(available ? Token("valid") : Result<AccessToken>.Failure()))));
            services.AddHttpClient("shipping").Configure(config, c => c.WithAccessToken("ticket"))
                .ConfigurePrimaryHttpMessageHandler(() => wire);
        });

        using var sut = Create(host);
        if (available)
        {
            using var response = await sut.GetAsync("orders");
            observed.ShouldBe(new[] { "Bearer valid " + Marker });
        }
        else
        {
            await Should.ThrowAsync<OutboundRequestException>(() => sut.GetAsync("orders"));
            observed.ShouldBeEmpty();
        }

        await secrets.DidNotReceive().GetAsync("displaced", Arg.Any<CancellationToken>());
        await secrets.Received(1).GetAsync("selected", Arg.Any<CancellationToken>());
        host.Services.GetServices<SecretConsumer>().Select(c => c.Key).ShouldBe(new[] { "selected" });
        sut.DefaultRequestHeaders.Contains("X-Api-Key").ShouldBeFalse();
        AssertRedacted(host);
    }

    /// <summary>Replaces an unknown configured token with Basic and follows referenced changes between operations.</summary>
    /// <example><code>await Configure_BasicOverride_ReadsCurrentApiKey();</code></example>
    [Fact]
    public async Task Configure_BasicOverride_ReadsCurrentApiKey()
    {
        var config = Settings(("BaseAddress", BaseAddress), ("AccessToken", "absent"), ("ApiKey:Value", "first"));
        var observed = new List<string>();
        using var wire = new IntegrationTestHost.Transport(request =>
        {
            observed.Add(request.Headers.Authorization + " " + request.Headers.GetValues("X-Api-Key").Single());
            return new();
        });
        await using var host = IntegrationTestHost.BuildHost(services => services.AddHttpClient("shipping")
            .Configure(config, c => c.WithBasicAuthentication("guest", "")).ConfigurePrimaryHttpMessageHandler(() => wire));

        using var sut = Create(host);
        using var first = await sut.GetAsync("orders");
        config["HttpClients:shipping:ApiKey:Value"] = "second";
        using var second = await sut.GetAsync("orders");

        var authorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("guest:"));
        observed.ShouldBe(new[] { authorization + " first", authorization + " second" });
    }

    /// <summary>Blocks incompatible settings locally without opening a connection or returning a simulated success.</summary>
    /// <example><code>await Configure_InvalidPolicy_FailsLocally("header");</code></example>
    [Theory]
    [InlineData("header")]
    [InlineData("basic")]
    [InlineData("empty")]
    [InlineData("token")]
    [InlineData("anonymous")]
    [InlineData("bypass")]
    [InlineData("missingCertificate")]
    [InlineData("conflict")]
    public async Task Configure_InvalidPolicy_FailsLocally(string scenario)
    {
        using var wire = new IntegrationTestHost.Transport(_ => new());
        await using var host = Build(wire, c =>
        {
            c.WithChaos(x => x.Enabled().InjectStatusCode(1, HttpStatusCode.OK)).WithResilience();
            _ = scenario switch
            {
                "header" => c.WithApiKey(Marker, "Authorization").WithBasicAuthentication("test", "password"),
                "basic" => c.WithAccessToken("unknown").WithBasicAuthentication("test", "password"),
                "empty" => c.WithApiKey("   ").RequireAuthentication(),
                "token" => c.WithAccessToken("unknown"),
                "anonymous" => c.RequireAuthentication(),
                "bypass" => c.WithApiKey(Marker).RequireHttps().IgnoreServerCertificateValidation(),
                "conflict" => c.WithApiKey("one").WithApiKey("two"),
                _ => c.WithClientCertificate("missing")
            };
        });

        using var sut = Create(host);
        var error = await Should.ThrowAsync<OutboundRequestException>(() => sut.GetAsync("orders"));

        error.Code.ShouldBe("ConfigurationError");
        wire.Calls.ShouldBe(0);
        Status(host).ConfigurationError.ShouldBeTrue();
        Status(host).History.Single().Attempts.ShouldBe(0);
        host.Events.Count(e => e.Level == LogLevel.Error).ShouldBe(1);
        AssertRedacted(host);
    }

    /// <summary>Rejects changed scheme, host, user information and port before credential access.</summary>
    /// <example><code>await SendAsync_UnapprovedOrigin_StopsBeforeCredentials("http://shipping.invalid");</code></example>
    [Theory]
    [InlineData("http://shipping.invalid")]
    [InlineData("https://other.invalid")]
    [InlineData("https://shipping.invalid:8443/path")]
    [InlineData("https://user@shipping.invalid")]
    [InlineData("//other.invalid/path")]
    public async Task SendAsync_UnapprovedOrigin_StopsBeforeCredentials(string destination)
    {
        var secrets = Substitute.For<ISecretProvider>();
        using var wire = new IntegrationTestHost.Transport(_ => new());
        await using var host = Build(wire, c => c.WithApiKeyFromSecret("key"), s => s.AddSingleton(secrets));
        using var sut = Create(host);
        var error = await Should.ThrowAsync<OutboundRequestException>(() => sut.GetAsync(destination));

        error.Code.ShouldBe("DestinationDenied");
        await secrets.DidNotReceiveWithAnyArgs().GetAsync(default, default);
        wire.Calls.ShouldBe(0);
    }

    /// <summary>Ensures a host-supplied primary transport has redirects turned off.</summary>
    /// <example><code>await Configure_NativePrimary_DisablesRedirects();</code></example>
    [Fact]
    public async Task Configure_NativePrimary_DisablesRedirects()
    {
        using var primary = new HttpClientHandler { AllowAutoRedirect = true };
        await using var host = Build(primary, c => c.WithApiKey("value"));
        using var sut = Create(host);

        primary.AllowAutoRedirect.ShouldBeFalse();
    }

    /// <summary>Skips only an explicitly disabled token and preserves independent authentication.</summary>
    /// <example><code>await SendAsync_DisabledToken_HonorsEffectivePolicy(false);</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendAsync_DisabledToken_HonorsEffectivePolicy(bool requireAuthentication)
    {
        string header = null;
        using var wire = new IntegrationTestHost.Transport(request =>
        {
            header = request.Headers.GetValues("X-Api-Key").Single();
            request.Headers.Authorization.ShouldBeNull();
            return new(HttpStatusCode.Unauthorized);
        });
        await using var host = Build(wire, c => c.WithAccessToken("off").WithApiKey("keep").RequireAuthentication(requireAuthentication),
            s => s.AddAccessTokens(t => t.Add("off", a => a.Enabled(false))));
        using var sut = Create(host);
        if (requireAuthentication)
        {
            await Should.ThrowAsync<OutboundRequestException>(() => sut.GetAsync("orders"));
            wire.Calls.ShouldBe(0);
        }
        else
        {
            using var response = await sut.GetAsync("orders");
            Status(host).BearerDisabled.ShouldBeTrue();
            header.ShouldBe("keep");
            wire.Calls.ShouldBe(1);
        }
    }

    /// <summary>An unavailable secret stops all attempts. The same client recovers after initialization.</summary>
    /// <example><code>await SendAsync_BlockedSecret_RecoversWithoutRecreation();</code></example>
    [Fact]
    public async Task SendAsync_BlockedSecret_RecoversWithoutRecreation()
    {
        var secrets = Substitute.For<ISecretProvider>();
        secrets.GetAsync("key", Arg.Any<CancellationToken>()).Returns(
            Result<SecretValue>.Failure(new IntegrationError("SecretsNotReady", Marker)), Secret("ready"));
        using var wire = new IntegrationTestHost.Transport(_ => new());
        await using var host = Build(wire, c => c.WithApiKeyFromSecret("key").WithResilience()
            .WithChaos(x => x.Enabled().InjectStatusCode(HttpStatusCode.NoContent, t => t.First(1))), s => s.AddSingleton(secrets));
        using var sut = Create(host);

        var error = await Should.ThrowAsync<OutboundRequestException>(() => sut.GetAsync("orders"));
        using var second = await sut.GetAsync("orders");

        error.Code.ShouldBe("SecretsNotReady");
        second.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        wire.Calls.ShouldBe(0);
        Status(host).History.Select(e => e.Attempts).ShouldBe(new[] { 0, 1 });
        AssertRedacted(host);
    }

    private static IntegrationTestHost Build(HttpMessageHandler wire, Action<HttpClientConfigurationBuilder> configure,
        Action<IServiceCollection> register = null) =>
        IntegrationTestHost.BuildHost(services =>
        {
            register?.Invoke(services);
            services.AddHttpClient("shipping").Configure(c =>
            {
                c.WithBaseAddress(BaseAddress);
                configure(c);
            }).ConfigurePrimaryHttpMessageHandler(() => wire);
        });

    private static HttpClient Create(IntegrationTestHost host, string name = "shipping") =>
        host.Services.GetRequiredService<IHttpClientFactory>().CreateClient(name);

    private static HttpClientStatus Status(IntegrationTestHost host, string name = "shipping") =>
        host.Services.GetRequiredService<IHttpClientStatusProvider>().GetStatus(name).Value;

    private static IConfiguration Settings(params (string Path, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(x => "HttpClients:shipping:" + x.Path, x => x.Value)).Build();

    private static Result<SecretValue> Secret(string value) => Result<SecretValue>.Success(new SecretValue(SecretRecord.FromText("key", value)));

    private static Result<AccessToken> Token(string value) => Result<AccessToken>.Success(new AccessToken(value, DateTimeOffset.UtcNow.AddHours(1)));

    private static void AssertRedacted(IntegrationTestHost host)
    {
        JsonSerializer.Serialize(Status(host)).ShouldNotContain(Marker);
        host.Events.ShouldAllBe(e => !e.Text.Contains(Marker) && !e.Fields.Any(f => (f.Value ?? "").ToString().Contains(Marker)));
    }

    /// <summary>Captures the base address passed to a typed client.</summary>
    /// <example><code>var client = services.GetRequiredService&lt;Carrier&gt;();</code></example>
    public sealed class Carrier(HttpClient client)
    {
        /// <summary>Gets the bound address.</summary>
        /// <example><code>var address = client.Address;</code></example>
        public Uri Address => client.BaseAddress;
    }
}
