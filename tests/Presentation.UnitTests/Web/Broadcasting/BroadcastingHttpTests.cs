// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Broadcasting;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

/// <summary>Exercises the dedicated Broadcasting receiver, named sender and peer registry together.</summary>
/// <example><code>await new BroadcastingHttpTests().BroadcastEndpoint_DisabledRuntime_DoesNotMapRoute();</code></example>
[Collection(BroadcastingHttpTestCollection.Name)]
[Trait("IntegrationPhase", "09")]
public class BroadcastingHttpTests
{
    [Theory]
    [InlineData("ftp://node-a")]
    [InlineData("http://0.0.0.0:5000")]
    [InlineData("https://user:password@node-a")]
    public void AdvertisedAddress_NonDirectOrCredentialBearingAddress_ThrowsArgumentException(
        string address
    )
    {
        // Arrange
        var sut = new BroadcastingHttpOptionsBuilder(new BroadcastingHttpOptions());

        // Act
        var action = () => sut.AdvertisedAddress(address);

        // Assert
        action.ShouldThrow<ArgumentException>();
    }

    /// <summary>Checks correlation propagation through the named HTTP client.</summary>
    /// <example><code>await tests.HttpTransport_WithCorrelation_AddsMiddlewareCompatibleHeader();</code></example>
    [Fact]
    public async Task HttpTransport_WithCorrelation_AddsMiddlewareCompatibleHeader()
    {
        // Arrange
        var handler = new CorrelationRecordingHandler();
        var services = new ServiceCollection();
        services.AddBroadcasting().WithHttpTransport();
        services.AddHttpClient(HttpBroadcastTransport.ClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        await using var provider = services.BuildServiceProvider();
        var sut = provider.GetRequiredService<IBroadcastTransport>();
        var now = DateTimeOffset.UtcNow;
        var envelope = new BroadcastEnvelope(
            Guid.NewGuid(),
            typeof(TestBroadcast).FullName,
            ["Alpha"],
            Serialize(new TestBroadcast("value")),
            now,
            now.AddMinutes(1),
            "correlation-123"
        );

        // Act
        var result = await sut.SendAsync(
            new BroadcastNodeRegistration
            {
                NodeIdentity = "node-b",
                AdvertisedAddress = new Uri("https://node-b/_bdk/api/broadcasting"),
            },
            envelope
        );

        // Assert
        result.Outcome.ShouldBe(BroadcastDeliveryOutcome.Accepted);
        handler.CapturedCorrelationId.ShouldBe("correlation-123");
        handler.HasLegacyCorrelationHeader.ShouldBeFalse();
    }

    [Fact]
    public async Task RequestCorrelation_WithSuppliedId_ExposesCorrelationSeparateFromTraceId()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        await using var app = builder.Build();
        app.UseRequestCorrelation();
        app.MapGet(
            "/correlation",
            () =>
                Results.Json(
                    new CorrelationResponse(
                        CorrelationId.Current,
                        Activity.Current?.TraceId.ToString()
                    )
                )
        );
        await app.StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/correlation");
        request.Headers.TryAddWithoutValidation(CorrelationId.HeaderName, "correlation-123");

        // Act
        using var response = await app.GetTestClient().SendAsync(request);
        var payload = await response.Content.ReadFromJsonAsync<CorrelationResponse>();

        // Assert
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        payload.ShouldNotBeNull();
        payload.CorrelationId.ShouldBe("correlation-123");
        payload.CorrelationId.ShouldNotBe(payload.TraceId);
        CorrelationId.Current.ShouldBeNull();
    }

    /// <summary>Checks the outbound wire format independently of the receiver and verifies exact matching.</summary>
    /// <example><code>await tests.SharedSecret_MatchingExactValue_Authenticates("  key  ");</code></example>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" éçè 🔒 ")]
    public async Task SharedSecret_MatchingExactValue_Authenticates(string secret)
    {
        // Arrange
        var context = new DefaultHttpContext();
        var services = new ServiceCollection();
        services.AddBroadcasting().WithHttpTransport(o => o.SharedSecret(secret));
        var handler = new RecordingHandler(request =>
        {
            context.Request.Headers[SharedSecretBroadcastHttpReceiverPolicy.HeaderName] =
                request.Headers.GetValues(SharedSecretBroadcastHttpReceiverPolicy.HeaderName).ToArray();
            return Accepted();
        });
        services.AddHttpClient(HttpBroadcastTransport.ClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        await using var provider = services.BuildServiceProvider();
        context.RequestServices = provider;
        var sut = provider.GetRequiredService<IBroadcastTransport>();

        // Act
        var delivery = await sut.SendAsync(Peer(), Envelope());
        var result = await provider.GetRequiredService<IBroadcastHttpReceiverPolicy>().AuthorizeAsync(context);

        // Assert
        delivery.Outcome.ShouldBe(BroadcastDeliveryOutcome.Accepted);
        context.Request.Headers[SharedSecretBroadcastHttpReceiverPolicy.HeaderName].Single()
            .ShouldBe(Convert.ToBase64String(Encoding.UTF8.GetBytes(secret ?? "")));
        result.IsSuccess.ShouldBeTrue();
    }

    /// <summary>Only a missing or empty header matches an empty development key.</summary>
    /// <example><code>await tests.SharedSecret_EmptySetting_RequiresEmptyHeader(null, true);</code></example>
    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData(" ", false)]
    [InlineData("!", false)]
    [InlineData("IA==", false)]
    public async Task SharedSecret_EmptySetting_RequiresEmptyHeader(string header, bool expected)
    {
        var services = new ServiceCollection();
        services.AddBroadcasting().WithHttpTransport(o => o.SharedSecretFromConfiguration(new ConfigurationManager()));
        using var provider = services.BuildServiceProvider();
        var sut = provider.GetRequiredService<IBroadcastHttpReceiverPolicy>();
        var context = new DefaultHttpContext { RequestServices = provider };
        if (header != null)
        {
            context.Request.Headers[SharedSecretBroadcastHttpReceiverPolicy.HeaderName] = header;
        }

        var result = await sut.AuthorizeAsync(context);

        result.IsSuccess.ShouldBe(expected);
    }

    /// <summary>Rejects missing, invalid, duplicate, or different keys before deserialization.</summary>
    /// <example><code>await tests.BroadcastEndpoint_InvalidHeader_LeavesBodyUnread("invalid", false);</code></example>
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("invalid", false)]
    [InlineData("IA==", false)]
    [InlineData("IC A=", false)]
    [InlineData("ICB=", false)]
    [InlineData("ICA=", true)]
    public async Task BroadcastEndpoint_InvalidHeader_LeavesBodyUnread(string header, bool duplicate)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddBroadcasting().WithHttpTransport(o => o.SharedSecret("  "));
        await using var app = builder.Build();
        app.MapEndpoints();
        await app.StartAsync();

        using var body = new MemoryStream([1]);
        var sut = app.GetTestServer();
        var response = await sut.SendAsync(context =>
        {
            SetRequest(context, body);
            if (header != null)
            {
                context.Request.Headers[SharedSecretBroadcastHttpReceiverPolicy.HeaderName] = duplicate
                    ? new[] { header, header }
                    : new[] { header };
            }
        });

        response.Response.StatusCode.ShouldBe(StatusCodes.Status401Unauthorized);
        body.Position.ShouldBe(0);
    }

    /// <summary>Verifies that unrelated application policies still protect other endpoints.</summary>
    /// <example><code>await tests.BroadcastEndpoint_FallbackBearerPolicy_UsesOnlyDedicatedSharedSecret();</code></example>
    [Fact]
    public async Task BroadcastEndpoint_FallbackBearerPolicy_UsesOnlyDedicatedSharedSecret()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        builder.Services.AddLogging();
        builder
            .Services.AddAuthentication(TestAuthenticationHandler.AuthenticationScheme)
            .AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>(
                TestAuthenticationHandler.AuthenticationScheme,
                _ => { }
            );
        builder.Services.AddAuthorization(options =>
        {
            options.FallbackPolicy = new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .Build();
        });
        builder
            .Services.AddBroadcasting(options => options.Scopes("Alpha"))
            .AddHandler<TestBroadcast, TestBroadcastHandler>()
            .WithHttpTransport(options => options.SharedSecret("dev"));

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/protected", () => Results.Ok());
        app.MapEndpoints();
        await app.StartAsync();
        var client = app.GetTestClient();
        var envelope = new BroadcastEnvelope(
            Guid.NewGuid(),
            typeof(TestBroadcast).FullName,
            ["Alpha"],
            Serialize(new TestBroadcast("value")),
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddMinutes(1)
        );

        // Act
        using var validRequest = new HttpRequestMessage(HttpMethod.Post, "/_bdk/api/broadcasting")
        {
            Content = JsonContent.Create(envelope),
        };
        validRequest.Headers.TryAddWithoutValidation(
            SharedSecretBroadcastHttpReceiverPolicy.HeaderName,
            Convert.ToBase64String(Encoding.UTF8.GetBytes("dev"))
        );
        var validBroadcast = await client.SendAsync(validRequest);

        using var wrongRequest = new HttpRequestMessage(HttpMethod.Post, "/_bdk/api/broadcasting")
        {
            Content = JsonContent.Create(envelope with { BroadcastId = Guid.NewGuid() }),
        };
        wrongRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            TestAuthenticationHandler.AuthenticationScheme,
            "valid"
        );
        wrongRequest.Headers.TryAddWithoutValidation(
            SharedSecretBroadcastHttpReceiverPolicy.HeaderName,
            Convert.ToBase64String(Encoding.UTF8.GetBytes("wrong"))
        );
        var wrongSecret = await client.SendAsync(wrongRequest);
        var protectedWithoutBearer = await client.GetAsync("/protected");

        // Assert
        validBroadcast.StatusCode.ShouldBe(HttpStatusCode.OK);
        wrongSecret.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        protectedWithoutBearer.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task NodeAddressResolver_CustomResolver_PrecedesKestrelAndAppendsRoute()
    {
        // Arrange
        var services = new ServiceCollection();
        services
            .AddBroadcasting(options => options.Enabled(false).Scopes("Alpha"))
            .AddNodeAddressResolver<TestNodeAddressResolver>(10)
            .WithHttpTransport();
        using var provider = services.BuildServiceProvider();
        var sut = provider.GetRequiredService<IBroadcastNodeAddressResolver>();

        // Act
        var result = await sut.ResolveAsync();

        // Assert
        result.ShouldBe(new Uri("https://custom-node/_bdk/api/broadcasting"));
    }

    /// <summary>Runs real Kestrel nodes on loopback and with distinct hosted names.</summary>
    /// <example><code>await tests.PublishAsync_TwoKestrelNodes_DeliversLocallyAndRemotely(true, true, "  ");</code></example>
    [Theory]
    [InlineData(false, false, null)]
    [InlineData(false, true, null)]
    [InlineData(false, true, "")]
    [InlineData(false, true, "  ")]
    [InlineData(false, true, "two-node-secret")]
    [InlineData(true, false, null)]
    [InlineData(true, true, null)]
    [InlineData(true, true, "")]
    [InlineData(true, true, "  ")]
    [InlineData(true, true, "two-node-secret")]
    public async Task PublishAsync_TwoKestrelNodes_DeliversLocallyAndRemotely(bool hosted, bool shared, string secret)
    {
        // Arrange
        var registry = new SharedBroadcastRegistry(hosted);
        var probe = new BroadcastHandlerProbe();
        Action<BroadcastingHttpOptionsBuilder> configure = shared ? o => o.SharedSecret(secret) : null;
        await using var nodeA = CreateNode("node-a", registry, probe, configure);
        await using var nodeB = CreateNode("node-b", registry, probe, configure);
        await StartNodesAsync(nodeA, nodeB, registry);
        (await registry.FindAsync("node-b")).AdvertisedAddress.Host.ShouldBe(hosted ? "node-b.dev.test" : "127.0.0.1");

        var sut = nodeA.Services.GetRequiredService<IBroadcastService>();

        // Act
        var result = await sut.PublishAsync(new TestBroadcast("two-nodes"), ["Alpha"]);

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.TargetCount.ShouldBe(2);
        result.Value.AcceptedCount.ShouldBe(2);
        var handledNodes = await probe.WaitAsync(TimeSpan.FromSeconds(5));
        handledNodes.OrderBy(value => value, StringComparer.Ordinal).ShouldBe(["node-a", "node-b"]);
        await nodeB.StopAsync();
        await nodeA.StopAsync();
    }

    /// <summary>Checks that disabling Broadcasting skips authentication requirements and receiver mapping.</summary>
    /// <example><code>await tests.BroadcastEndpoint_DisabledRuntime_DoesNotMapRoute();</code></example>
    [Fact]
    public async Task BroadcastEndpoint_DisabledRuntime_DoesNotMapRoute()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder
            .Services.AddBroadcasting(options => options.Enabled(false))
            .WithHttpTransport(options => options.RequireAuthentication().RequireHttps().SharedSecret());
        await using var app = builder.Build();
        app.MapEndpoints();
        await app.StartAsync();

        // Act
        var response = await app.GetTestClient()
            .PostAsync("/_bdk/api/broadcasting", JsonContent.Create(new { }));

        // Assert
        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    /// <summary>Demonstrates the temporary mismatch in both directions during a configuration rollout.</summary>
    /// <example><code>await tests.PublishAsync_RotatingSecret_RejectsBothDirectionsUntilNodesAgree();</code></example>
    [Fact]
    public async Task PublishAsync_RotatingSecret_RejectsBothDirectionsUntilNodesAgree()
    {
        // Arrange
        var registry = new SharedBroadcastRegistry(hosted: true);
        var probe = new BroadcastHandlerProbe();
        var first = new ConfigurationManager { ["Broadcasting:SharedSecret"] = "  old " };
        var second = new ConfigurationManager { ["Broadcasting:SharedSecret"] = "  old " };
        await using var nodeA = CreateNode("node-a", registry, probe, o => o.SharedSecretFromConfiguration(first));
        await using var nodeB = CreateNode("node-b", registry, probe, o => o.SharedSecretFromConfiguration(second));
        await StartNodesAsync(nodeA, nodeB, registry);
        var sut = nodeA.Services.GetRequiredService<IBroadcastService>();
        var peer = nodeB.Services.GetRequiredService<IBroadcastService>();

        // Act
        await CheckBothDirectionsAsync(BroadcastDeliveryOutcome.Accepted);
        first["Broadcasting:SharedSecret"] = "  new ";
        await CheckBothDirectionsAsync(BroadcastDeliveryOutcome.Rejected);
        second["Broadcasting:SharedSecret"] = "  new ";
        await CheckBothDirectionsAsync(BroadcastDeliveryOutcome.Accepted);

        async Task CheckBothDirectionsAsync(BroadcastDeliveryOutcome outcome)
        {
            foreach (var (sender, remote) in new[] { (sut, "node-b"), (peer, "node-a") })
            {
                var result = await sender.PublishAsync(new TestBroadcast("rotating"), ["Alpha"]);
                result.IsSuccess.ShouldBeTrue();
                result.Value.Nodes.Single(n => n.NodeIdentity == remote).Outcome.ShouldBe(outcome);
                result.Value.Nodes.Single(n => n.NodeIdentity != remote).Outcome.ShouldBe(BroadcastDeliveryOutcome.Accepted);
            }
        }
    }

    /// <summary>Checks that requiring HTTPS leaves local delivery active on both networks and stops HTTP before dispatch.</summary>
    /// <example><code>await tests.PublishAsync_RequireHttps_BlocksRemoteOnly(true, true, "dev");</code></example>
    [Theory]
    [InlineData(false, false, null)]
    [InlineData(false, true, "")]
    [InlineData(false, true, "  ")]
    [InlineData(false, true, "dev")]
    [InlineData(true, false, null)]
    [InlineData(true, true, "")]
    [InlineData(true, true, "  ")]
    [InlineData(true, true, "dev")]
    public async Task PublishAsync_RequireHttps_BlocksRemoteOnly(bool hosted, bool shared, string secret)
    {
        var registry = new SharedBroadcastRegistry(hosted);
        var probe = new BroadcastHandlerProbe();
        void Configure(BroadcastingHttpOptionsBuilder options)
        {
            options.RequireHttps();
            if (shared)
            {
                options.SharedSecret(secret);
            }
        }

        await using var nodeA = CreateNode("node-a", registry, probe, Configure);
        await using var nodeB = CreateNode("node-b", registry, probe, Configure);
        await StartNodesAsync(nodeA, nodeB, registry);

        foreach (var node in new[] { nodeA, nodeB })
        {
            var sut = node.Services.GetRequiredService<IBroadcastService>();
            var result = await sut.PublishAsync(new TestBroadcast("https-only"), ["Alpha"]);

            result.Value.AcceptedCount.ShouldBe(1);
            result.Value.FailureCount.ShouldBe(1);
            result.Value.Nodes.Count(n => n.IsLocalFailure).ShouldBe(1);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{nodeA.Urls.Single()}/_bdk/api/broadcasting")
        {
            Content = JsonContent.Create(Envelope())
        };
        if (shared)
        {
            request.Headers.Add(SharedSecretBroadcastHttpReceiverPolicy.HeaderName, Convert.ToBase64String(Encoding.UTF8.GetBytes(secret)));
        }

        using var client = new HttpClient();
        using var response = await client.SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    /// <summary>Missing managed credentials and contradictory policy choices cannot fall back to anonymous delivery.</summary>
    /// <example><code>await tests.WithHttpTransport_InvalidPolicy_FailsClosedWithoutBlockingStartup(false);</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithHttpTransport_InvalidPolicy_FailsClosedWithoutBlockingStartup(bool conflict)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddBroadcasting().WithHttpTransport(o =>
        {
            if (conflict)
            {
                o.SharedSecret().RequireBearerToken("orders", "orders-service");
            }
            else
            {
                o.SharedSecretFromSecret("missing-provider");
            }
        });
        var handler = new RecordingHandler(_ => Accepted());
        builder.Services.AddHttpClient(HttpBroadcastTransport.ClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        await using var app = builder.Build();
        app.MapEndpoints();
        await app.StartAsync();

        var sut = app.Services.GetRequiredService<IBroadcastTransport>();
        var delivery = await sut.SendAsync(Peer(), Envelope());
        using var body = new MemoryStream([1]);
        var response = await app.GetTestServer().SendAsync(context => SetRequest(context, body));

        delivery.IsLocalFailure.ShouldBeTrue();
        handler.Destinations.ShouldBeEmpty();
        response.Response.StatusCode.ShouldBe(StatusCodes.Status401Unauthorized);
        body.Position.ShouldBe(0);
    }

    /// <summary>Required authentication blocks unconfigured peers and empty secrets in both directions.</summary>
    /// <example><code>await tests.RequireAuthentication_BlankOrAnonymous_BlocksBothDirections(true, " ");</code></example>
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, "")]
    [InlineData(true, "   ")]
    public async Task RequireAuthentication_BlankOrAnonymous_BlocksBothDirections(bool shared, string secret)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddBroadcasting().WithHttpTransport(o =>
        {
            o.RequireAuthentication().WithTrustedOrigin("https://node-b.dev.test");
            if (shared)
            {
                o.SharedSecret(secret);
            }
        });
        var handler = new RecordingHandler(_ => Accepted());
        builder.Services.AddHttpClient(HttpBroadcastTransport.ClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        await using var app = builder.Build();
        app.MapEndpoints();
        await app.StartAsync();

        var sut = app.Services.GetRequiredService<IBroadcastTransport>();
        var delivery = await sut.SendAsync(Peer(), Envelope());
        using var body = new MemoryStream([1]);
        var response = await app.GetTestServer().SendAsync(context =>
        {
            SetRequest(context, body);
            context.Request.Scheme = "https";
            context.Request.Headers[SharedSecretBroadcastHttpReceiverPolicy.HeaderName] =
                Convert.ToBase64String(Encoding.UTF8.GetBytes(secret ?? ""));
        });

        delivery.IsLocalFailure.ShouldBeTrue();
        handler.Destinations.ShouldBeEmpty();
        response.Response.StatusCode.ShouldBe(StatusCodes.Status401Unauthorized);
        body.Position.ShouldBe(0);
    }

    /// <summary>A token must prove the intended audience and application, plus a trusted client certificate when selected.</summary>
    /// <example><code>await tests.ReceiveAsync_InvalidIdentity_LeavesBodyUnread("Bearer unrelated", false);</code></example>
    [Theory]
    [InlineData("Bearer unrelated", false)]
    [InlineData("Bearer wrong-audience", false)]
    [InlineData("Bearer invalid", false)]
    [InlineData("Bearer valid", true)]
    [InlineData(null, false)]
    public async Task ReceiveAsync_InvalidIdentity_LeavesBodyUnread(string authorization, bool requireCertificate)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        AddPeerAuthentication(builder);
        builder.Services.AddBroadcasting().WithHttpTransport(o =>
        {
            o.RequireBearerToken("orders", "order-service", TestAuthenticationHandler.AuthenticationScheme);
            if (requireCertificate)
            {
                o.RequireClientCertificate(_ => true);
            }
        });
        await using var app = builder.Build();
        app.MapEndpoints();
        await app.StartAsync();

        var sut = app.GetTestServer();
        using var body = new MemoryStream([1]);
        var response = await sut.SendAsync(context =>
        {
            SetRequest(context, body);
            context.Request.Scheme = "https";
            context.Request.Headers.Authorization = authorization;
        });

        response.Response.StatusCode.ShouldBe(StatusCodes.Status401Unauthorized);
        body.Position.ShouldBe(0);
    }

    /// <summary>Exercises the named token sender against the receiver using a configured host scheme.</summary>
    /// <example><code>await tests.PublishAsync_NamedBearerToken_AuthenticatesWithNoChaosOrReplay("valid", 2);</code></example>
    [Theory]
    [InlineData("valid", 2)]
    [InlineData("unrelated", 1)]
    [InlineData("wrong-audience", 1)]
    [InlineData("invalid", 1)]
    public async Task PublishAsync_NamedBearerToken_AuthenticatesWithNoChaosOrReplay(string token, int expected)
    {
        var registry = new SharedBroadcastRegistry(hosted: true);
        var probe = new BroadcastHandlerProbe();
        var trust = Substitute.For<IBroadcastPeerTrustPolicy>();
        trust.ApproveAsync(Arg.Any<BroadcastNodeRegistration>(), Arg.Any<Uri>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Uri>().Host == "node-b.dev.test" ? Result.Success() : Result.Failure());
        await using var nodeA = CreateNode("node-a", registry, probe, null, builder =>
        {
            builder.Services.AddSingleton(trust);
            builder.Services.AddAccessTokens(tokens => tokens.Add("orders", o => o.FromToken(token, DateTimeOffset.UtcNow.AddHours(1))));
            builder.Services.AddHttpClient(HttpBroadcastTransport.ClientName).Configure(c => c
                .WithAccessToken("orders")
                .WithResilience()
                .WithIdempotency()
                .WithWriteRetries()
                .WithAuthenticationReplay()
                .WithChaos(chaos => chaos.Enabled().InjectStatusCode(HttpStatusCode.ServiceUnavailable, t => t.Always())));
        });
        await using var nodeB = CreateNode("node-b", registry, probe,
            o => o.RequireBearerToken("orders", "order-service", TestAuthenticationHandler.AuthenticationScheme), AddPeerAuthentication);
        await StartNodesAsync(nodeA, nodeB, registry);

        var sut = nodeA.Services.GetRequiredService<IBroadcastService>();
        var delivery = await sut.PublishAsync(new TestBroadcast("delivery"), ["Alpha"]);

        delivery.Value.AcceptedCount.ShouldBe(expected);
        delivery.Value.Nodes.Single(n => n.NodeIdentity == "node-b").Outcome
            .ShouldBe(expected == 2 ? BroadcastDeliveryOutcome.Accepted : BroadcastDeliveryOutcome.Rejected);
        var status = nodeA.Services.GetRequiredService<IHttpClientStatusProvider>().GetStatus(HttpBroadcastTransport.ClientName).Value;
        status.Traffic.Attempts.ShouldBe(1);
        status.Traffic.Simulations.ShouldBeEmpty();
    }

    /// <summary>A changed origin cannot inherit the original peer's trust or prevent other deliveries.</summary>
    /// <example><code>await tests.PublishAsync_ChangedOrigin_BlocksCredentialReadForThatPeerOnly();</code></example>
    [Fact]
    public async Task PublishAsync_ChangedOrigin_BlocksCredentialReadForThatPeerOnly()
    {
        var services = new ServiceCollection();
        var secrets = Substitute.For<ISecretProvider>();
        secrets.GetAsync("peer-key", Arg.Any<CancellationToken>()).Returns(
            Result<SecretValue>.Success(new SecretValue(SecretRecord.FromText("peer-key", "test-value"))));
        services.AddSingleton(secrets);
        var handler = new RecordingHandler(request =>
        {
            request.Headers.GetValues("X-Api-Key").Single().ShouldBe("test-value");
            return Accepted();
        });
        services.AddHttpClient(HttpBroadcastTransport.ClientName)
            .Configure(c => c.WithApiKeyFromSecret("peer-key")
                .WithTrustedOrigin("https://node-b.dev.test").WithTrustedOrigin("https://node-c.dev.test"))
            .ConfigurePrimaryHttpMessageHandler(() => handler);
        services.AddBroadcasting(o => o.NodeIdentity("node-a").Scopes("Alpha")).WithHttpTransport();
        await using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<IBroadcastRegistryStore>();
        await RegisterAsync(registry, Peer());
        await RegisterAsync(registry, Peer("https://node-c.dev.test", "node-c"));
        var sut = provider.GetRequiredService<IBroadcastService>();

        var first = await sut.PublishAsync(new TestBroadcast("first"), ["Alpha"]);
        await RegisterAsync(registry, Peer("https://node-b.dev.test:8443"));
        var second = await sut.PublishAsync(new TestBroadcast("second"), ["Alpha"]);

        first.Value.AcceptedCount.ShouldBe(2);
        second.Value.AcceptedCount.ShouldBe(1);
        second.Value.Nodes.Single(n => n.IsLocalFailure).NodeIdentity.ShouldBe("node-b");
        handler.Destinations.Count.ShouldBe(3);
        handler.Destinations.ShouldAllBe(uri => uri.Port == 443);
        await secrets.Received(3).GetAsync("peer-key", Arg.Any<CancellationToken>());
    }

    /// <summary>Validates fresh dynamic trust on every send, including denied and failing checks.</summary>
    /// <example><code>await tests.SendAsync_DynamicTrust_FailsClosedBeforeReadingSecrets();</code></example>
    [Fact]
    public async Task SendAsync_DynamicTrust_FailsClosedBeforeReadingSecrets()
    {
        var services = new ServiceCollection();
        var policy = Substitute.For<IBroadcastPeerTrustPolicy>();
        var trusted = Peer();
        var untrusted = Peer("https://new.dev.test");
        policy.ApproveAsync(Arg.Any<BroadcastNodeRegistration>(), Arg.Any<Uri>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Uri>() == trusted.AdvertisedAddress ? Result.Success() : Result.Failure(),
                _ => Result.Failure(), _ => throw new InvalidOperationException("private detail"));
        services.AddSingleton(policy);
        var secrets = Substitute.For<ISecretProvider>();
        secrets.GetAsync("orders", Arg.Any<CancellationToken>()).Returns(
            Result<SecretValue>.Success(new SecretValue(SecretRecord.FromText("orders", "test-value"))));
        services.AddSingleton(secrets);
        var handler = new RecordingHandler(_ => Accepted());
        services.AddBroadcasting().WithHttpTransport(o => o.RequireAuthentication().RequireHttps().SharedSecretFromSecret("orders"));
        services.AddHttpClient(HttpBroadcastTransport.ClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        await using var provider = services.BuildServiceProvider();
        var sut = provider.GetRequiredService<IBroadcastTransport>();

        var accepted = await sut.SendAsync(trusted, Envelope());
        var denied = await sut.SendAsync(untrusted, Envelope());
        var failed = await sut.SendAsync(trusted, Envelope());

        accepted.Outcome.ShouldBe(BroadcastDeliveryOutcome.Accepted);
        denied.IsLocalFailure.ShouldBeTrue();
        failed.IsLocalFailure.ShouldBeTrue();
        failed.Detail.ShouldNotContain("private detail");
        handler.Destinations.Single().ShouldBe(trusted.AdvertisedAddress);
        await secrets.Received(1).GetAsync("orders", Arg.Any<CancellationToken>());
        provider.GetServices<SecretConsumer>().ShouldContain(new SecretConsumer("orders", "Broadcasting", HttpBroadcastTransport.ClientName));
    }

    /// <summary>Blocked credentials count as failures but never establish or change reachability evidence.</summary>
    /// <example><code>await tests.PublishAsync_MissingCredentials_PreservesHealthyAndFailingPeerHistory(true);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PublishAsync_MissingCredentials_PreservesHealthyAndFailingPeerHistory(bool shared)
    {
        var services = new ServiceCollection();
        var secrets = Substitute.For<ISecretProvider>();
        secrets.GetAsync("blocked", Arg.Any<CancellationToken>())
            .Returns(Result<SecretValue>.Failure(new IntegrationError("SecretsNotReady", "unavailable")));
        services.AddSingleton(secrets);
        var handler = new RecordingHandler(_ => Accepted());
        services.AddBroadcasting(o => o.NodeIdentity("node-a").Scopes("Alpha"))
            .WithHttpTransport(shared ? o => o.SharedSecretFromSecret("blocked") : null);
        var client = services.AddHttpClient(HttpBroadcastTransport.ClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        if (!shared)
        {
            client.Configure(c => c.WithTrustedOrigin("https://node-b.dev.test").WithBasicAuthenticationFromSecret("user", "blocked"));
        }

        await using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<IBroadcastRegistryStore>();
        await RegisterAsync(registry, Peer());
        await RegisterAsync(registry, Peer(identity: "node-c"));
        await registry.RecordDeliveryAsync("node-b", true, null);
        await registry.RecordDeliveryAsync("node-c", false, "connection lost");
        var healthy = await registry.FindAsync("node-b");
        var failing = await registry.FindAsync("node-c");
        var sut = provider.GetRequiredService<IBroadcastService>();

        for (var index = 0; index < 4; index++)
        {
            var result = await sut.PublishAsync(new TestBroadcast("test"), ["Alpha"]);

            result.Value.FailureCount.ShouldBe(2);
            result.Value.ResponseCount.ShouldBe(0);
            result.Value.Nodes.ShouldAllBe(delivery => delivery.IsLocalFailure);
        }

        (await registry.FindAsync("node-b")).ShouldBe(healthy);
        (await registry.FindAsync("node-c")).ShouldBe(failing);
        handler.Destinations.ShouldBeEmpty();
        await secrets.Received(8).GetAsync("blocked", Arg.Any<CancellationToken>());
    }

    /// <summary>Ignores a malicious response that asks the sender to suppress reachability evidence.</summary>
    /// <example><code>await tests.PublishAsync_SpoofedLocalFailure_RecordsRemoteFailure();</code></example>
    [Fact]
    public async Task PublishAsync_SpoofedLocalFailure_RecordsRemoteFailure()
    {
        var services = new ServiceCollection();
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = JsonContent.Create(new { nodeIdentity = "node-b", outcome = BroadcastDeliveryOutcome.Failed, isLocalFailure = true })
        });
        services.AddBroadcasting(o => o.NodeIdentity("node-a").Scopes("Alpha")).WithHttpTransport();
        services.AddHttpClient(HttpBroadcastTransport.ClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        await using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<IBroadcastRegistryStore>();
        await RegisterAsync(registry, Peer());
        var sut = provider.GetRequiredService<IBroadcastService>();

        var result = await sut.PublishAsync(new TestBroadcast("test"), ["Alpha"]);

        var delivery = result.Value.Nodes.Single();
        delivery.IsLocalFailure.ShouldBeFalse();
        JsonSerializer.Serialize(delivery with { IsLocalFailure = true }).ShouldNotContain("IsLocalFailure");
        (await registry.FindAsync("node-b")).ConsecutiveFailureCount.ShouldBe(1);
    }

    /// <summary>Rejects changed scheme, host, or port for static peers before any secret lookup.</summary>
    /// <example><code>await tests.SendAsync_DifferentOrigin_NeverLooksUpSecret("https://other.dev.test");</code></example>
    [Theory]
    [InlineData("https://other.dev.test")]
    [InlineData("https://node-b.dev.test:9000")]
    [InlineData("http://node-b.dev.test")]
    public async Task SendAsync_DifferentOrigin_NeverLooksUpSecret(string origin)
    {
        var services = new ServiceCollection();
        var secrets = Substitute.For<ISecretProvider>();
        services.AddSingleton(secrets);
        var handler = new RecordingHandler(_ => Accepted());
        services.AddBroadcasting().WithHttpTransport(o => o.SharedSecretFromSecret("key").RequireAuthentication().RequireHttps());
        services.AddHttpClient(HttpBroadcastTransport.ClientName)
            .Configure(c => c.WithTrustedOrigin("https://node-b.dev.test"))
            .ConfigurePrimaryHttpMessageHandler(() => handler);
        await using var provider = services.BuildServiceProvider();
        var sut = provider.GetRequiredService<IBroadcastTransport>();

        var result = await sut.SendAsync(Peer(origin), Envelope());

        result.IsLocalFailure.ShouldBeTrue();
        handler.Destinations.ShouldBeEmpty();
        await secrets.DidNotReceiveWithAnyArgs().GetAsync(default, default);
    }

    /// <summary>Configured origins restrict anonymous and shared-secret destinations even when a peer policy approves them.</summary>
    /// <example><code>await tests.SendAsync_TrustedOrigin_RestrictsDiscovery(true, true);</code></example>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task SendAsync_TrustedOrigin_RestrictsDiscovery(bool shared, bool approved)
    {
        // Arrange
        var services = new ServiceCollection();
        if (approved)
        {
            var policy = Substitute.For<IBroadcastPeerTrustPolicy>();
            policy.ApproveAsync(Arg.Any<BroadcastNodeRegistration>(), Arg.Any<Uri>(), Arg.Any<CancellationToken>())
                .Returns(Result.Success());
            services.AddSingleton(policy);
        }

        var handler = new RecordingHandler(_ => Accepted());
        var secrets = Substitute.For<ISecretProvider>();
        secrets.GetAsync("peer-key", Arg.Any<CancellationToken>()).Returns(
            Result<SecretValue>.Success(new SecretValue(SecretRecord.FromText("peer-key", "test"))));
        services.AddSingleton(secrets);
        services.AddBroadcasting().WithHttpTransport(o =>
        {
            o.WithTrustedOrigin("https://node-b.dev.test");
            if (shared)
            {
                o.SharedSecretFromSecret("peer-key");
            }
        });
        services.AddHttpClient(HttpBroadcastTransport.ClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        await using var provider = services.BuildServiceProvider();
        var sut = provider.GetRequiredService<IBroadcastTransport>();

        // Act and assert denial before reading credentials
        var blocked = await sut.SendAsync(Peer("https://other.dev.test"), Envelope());
        blocked.IsLocalFailure.ShouldBeTrue();
        await secrets.DidNotReceiveWithAnyArgs().GetAsync(default, default);

        // The same sender can still reach the trusted peer.
        var accepted = await sut.SendAsync(Peer(), Envelope());
        accepted.Outcome.ShouldBe(BroadcastDeliveryOutcome.Accepted);
        handler.Destinations.Single().ShouldBe(Peer().AdvertisedAddress);
    }

    /// <summary>Observes the certificate actually presented to a Kestrel receiver before and after a client key replacement.</summary>
    /// <example><code>await tests.SendAsync_RotatedClientCertificate_UsesNewIdentityWithAuthorizedToken();</code></example>
    [Fact]
    public async Task SendAsync_RotatedClientCertificate_UsesNewIdentityWithAuthorizedToken()
    {
        // Arrange
        var now = DateTimeOffset.UtcNow;
        using var rootKey = ECDsa.Create();
        var authority = new CertificateRequest("CN=Broadcast Test Root", rootKey, HashAlgorithmName.SHA256);
        authority.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        authority.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        using var root = authority.CreateSelfSigned(now.AddDays(-1), now.AddYears(1));
        using var server = IssueCertificate(serverIdentity: true);
        using var first = IssueCertificate(serverIdentity: false);
        using var second = IssueCertificate(serverIdentity: false);
        var active = first;
        var seen = new ConcurrentQueue<string>();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(https =>
        {
            https.ServerCertificate = server;
            https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
            https.ClientCertificateValidation = (certificate, _, _) =>
                certificate.Thumbprint == first.Thumbprint || certificate.Thumbprint == second.Thumbprint;
        })));
        AddPeerAuthentication(builder);
        builder.Services.AddBroadcasting(o => o.NodeIdentity("node-b").Scopes("Alpha"))
            .AddHandler<TestBroadcast, TestBroadcastHandler>()
            .WithHttpTransport(o => o.RequireAuthentication().RequireHttps()
                .RequireBearerToken("orders", "order-service", TestAuthenticationHandler.AuthenticationScheme)
                .RequireClientCertificate(certificate =>
                {
                    seen.Enqueue(certificate.Thumbprint);
                    return certificate.Thumbprint == active.Thumbprint;
                }));
        await using var app = builder.Build();
        app.MapEndpoints();
        await app.StartAsync();

        var services = new ServiceCollection();
        services.AddCertificates(certificates => certificates
            .Add("root", c => c.FromCertificate(root).ForPurpose(CertificatePurpose.CertificateAuthority))
            .Add("peer", c => c.FromFactory((_, _) => Task.FromResult(Result<X509Certificate2>.Success(active)))
                .WithOwnership(CertificateOwnership.Borrowed).ForClientAuthentication()));
        services.AddAccessTokens(tokens => tokens.Add("orders", t => t.FromToken("valid", now.AddHours(1))));
        var origin = app.Urls.Single();
        services.AddBroadcasting().WithHttpTransport(o => o.RequireHttps().WithTrustedOrigin(origin));
        services.AddHttpClient(HttpBroadcastTransport.ClientName).Configure(c => c
            .WithAccessToken("orders").WithClientCertificate("peer").WithTrustedCertificateAuthority("root"));
        await using var provider = services.BuildServiceProvider();
        var sut = provider.GetRequiredService<IBroadcastTransport>();

        // Act
        var original = await sut.SendAsync(Peer(origin), Envelope());
        active = second;
        var reload = await provider.GetRequiredService<ICertificateOperations>().ReloadAsync("peer");
        var replacement = await sut.SendAsync(Peer(origin), Envelope());

        // Assert
        original.Outcome.ShouldBe(BroadcastDeliveryOutcome.Accepted, original.Detail);
        reload.IsSuccess.ShouldBeTrue();
        replacement.Outcome.ShouldBe(BroadcastDeliveryOutcome.Accepted, replacement.Detail);
        seen.ToArray().ShouldBe([first.Thumbprint, second.Thumbprint]);

        X509Certificate2 IssueCertificate(bool serverIdentity)
        {
            using var key = ECDsa.Create();
            var request = new CertificateRequest("CN=broadcast-peer", key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            var usage = serverIdentity ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2";
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(usage)], true));
            if (serverIdentity)
            {
                var names = new SubjectAlternativeNameBuilder();
                names.AddIpAddress(IPAddress.Loopback);
                request.CertificateExtensions.Add(names.Build());
            }

            using var leaf = request.Create(root, now.AddMinutes(-5), now.AddDays(90), RandomNumberGenerator.GetBytes(16));
            return leaf.CopyWithPrivateKey(key);
        }
    }

    /// <summary>Confirms the named transport ignores redirects, challenges and transient retries even with write replay enabled.</summary>
    /// <example><code>await tests.SendAsync_RedirectOrChallenge_NeverReplaysPost();</code></example>
    [Fact]
    public async Task SendAsync_RedirectOrChallenge_NeverReplaysPost()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        var requests = new ConcurrentQueue<string>();
        app.MapPost("/{action}", (HttpContext context, string action) =>
        {
            requests.Enqueue(action);
            if (action == "redirect")
            {
                return Results.Redirect("/other", preserveMethod: true);
            }

            if (action == "challenge")
            {
                context.Response.Headers.WWWAuthenticate = "Bearer error=\"invalid_token\"";
                return Results.Unauthorized();
            }

            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        });
        await app.StartAsync();
        var origin = app.Urls.Single();
        var services = new ServiceCollection();
        services.AddAccessTokens(t => t.Add("orders", o => o.FromToken("valid", DateTimeOffset.UtcNow.AddHours(1))));
        services.AddBroadcasting().WithHttpTransport(o => o.WithTrustedOrigin(origin));
        services.AddHttpClient(HttpBroadcastTransport.ClientName).Configure(c => c.WithAccessToken("orders")
            .WithIdempotency().WithWriteRetries().WithResilience().WithAuthenticationReplay());
        await using var provider = services.BuildServiceProvider();
        var sut = provider.GetRequiredService<IBroadcastTransport>();

        foreach (var route in new[] { "redirect", "transient", "challenge" })
        {
            var peer = Peer() with { AdvertisedAddress = new Uri($"{origin}/{route}") };
            var result = await sut.SendAsync(peer, Envelope());
            result.Outcome.ShouldBe(route == "transient" ? BroadcastDeliveryOutcome.Failed : BroadcastDeliveryOutcome.Rejected);
        }

        requests.ToArray().ShouldBe(["redirect", "transient", "challenge"]);
    }

    /// <summary>Checks that custom receiver policies can be registered before or after selecting the transport.</summary>
    /// <example><code>await tests.WithHttpReceiverPolicy_IndependentOfSender_RejectsUnauthorizedRequests(true);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithHttpReceiverPolicy_IndependentOfSender_RejectsUnauthorizedRequests(bool policyFirst)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var broadcast = builder.Services.AddBroadcasting(o => o.Scopes("Alpha")).AddHandler<TestBroadcast, TestBroadcastHandler>();
        if (policyFirst)
        {
            broadcast.WithHttpReceiverPolicy<TestReceiverPolicy>();
        }

        broadcast.WithHttpTransport().WithHttpReceiverPolicy<TestReceiverPolicy>();
        builder.Services.AddHttpClient(HttpBroadcastTransport.ClientName).Configure(c => c.WithApiKey("outgoing"));
        await using var app = builder.Build();
        app.MapEndpoints();
        await app.StartAsync();

        using var sut = app.GetTestClient();
        using var denied = await sut.PostAsJsonAsync("/_bdk/api/broadcasting", Envelope());
        sut.DefaultRequestHeaders.Add("X-Orders-Peer", "incoming");
        using var accepted = await sut.PostAsJsonAsync("/_bdk/api/broadcasting", Envelope());

        denied.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        accepted.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    /// <summary>Confirms a credential lookup cannot extend an envelope's remaining lifetime.</summary>
    /// <example><code>await tests.SendAsync_ExpiredDuringLookup_StopsWithoutDispatch();</code></example>
    [Fact]
    public async Task SendAsync_ExpiredDuringLookup_StopsWithoutDispatch()
    {
        var services = new ServiceCollection();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        services.AddSingleton<TimeProvider>(time);
        var secrets = Substitute.For<ISecretProvider>();
        secrets.GetAsync("peer-key", Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());
            return Result<SecretValue>.Failure();
        });
        services.AddSingleton(secrets);
        var handler = new RecordingHandler(_ => Accepted());
        services.AddBroadcasting().WithHttpTransport(o => o.SharedSecretFromSecret("peer-key"));
        services.AddHttpClient(HttpBroadcastTransport.ClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        await using var provider = services.BuildServiceProvider();
        var sut = provider.GetRequiredService<IBroadcastTransport>();
        var expires = time.GetUtcNow().AddSeconds(1);

        var pending = sut.SendAsync(Peer(), Envelope() with { ExpiresUtc = expires });
        pending.IsCompleted.ShouldBeFalse();
        time.Advance(TimeSpan.FromSeconds(1));
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        var expired = await sut.SendAsync(Peer(), Envelope() with { ExpiresUtc = expires });

        result.Outcome.ShouldBe(BroadcastDeliveryOutcome.TimedOut);
        result.IsLocalFailure.ShouldBeTrue();
        expired.Outcome.ShouldBe(BroadcastDeliveryOutcome.Expired);
        handler.Destinations.ShouldBeEmpty();
        await secrets.Received(1).GetAsync("peer-key", Arg.Any<CancellationToken>());
    }

    /// <summary>Checks that both operations consult the same provider and reject unavailable or blank production keys.</summary>
    /// <example><code>await tests.SharedSecretFromSecret_ChangedProviderValue_AffectsBothDirectionsImmediately();</code></example>
    [Fact]
    public async Task SharedSecretFromSecret_ChangedProviderValue_AffectsBothDirectionsImmediately()
    {
        var services = new ServiceCollection();
        var secrets = Substitute.For<ISecretProvider>();
        var active = "initial";
        secrets.GetAsync("peer-key", Arg.Any<CancellationToken>()).Returns(_ => active == null
            ? Result<SecretValue>.Failure(new IntegrationError("SecretUnavailable", "Not available"))
            : Result<SecretValue>.Success(new SecretValue(SecretRecord.FromText("peer-key", active))));
        services.AddSingleton(secrets);
        var headers = new ConcurrentQueue<string>();
        var handler = new RecordingHandler(request =>
        {
            headers.Enqueue(request.Headers.GetValues(SharedSecretBroadcastHttpReceiverPolicy.HeaderName).Single());
            return Accepted();
        });
        services.AddBroadcasting().WithHttpTransport(o => o.RequireAuthentication().RequireHttps().SharedSecretFromSecret("peer-key"));
        services.AddHttpClient(HttpBroadcastTransport.ClientName).Configure(c => c.WithTrustedOrigin("https://node-b.dev.test"))
            .ConfigurePrimaryHttpMessageHandler(() => handler);
        await using var provider = services.BuildServiceProvider();
        var sut = provider.GetRequiredService<IBroadcastTransport>();
        var receiver = provider.GetRequiredService<IBroadcastHttpReceiverPolicy>();
        var context = new DefaultHttpContext { RequestServices = provider };

        foreach (var value in new[] { "initial", "  ", null, "replacement" })
        {
            active = value;
            context.Request.Headers[SharedSecretBroadcastHttpReceiverPolicy.HeaderName] = Convert.ToBase64String(Encoding.UTF8.GetBytes(value ?? ""));
            var result = await sut.SendAsync(Peer(), Envelope());
            var authorization = await receiver.AuthorizeAsync(context);

            result.IsLocalFailure.ShouldBe(string.IsNullOrWhiteSpace(value));
            authorization.IsSuccess.ShouldBe(!string.IsNullOrWhiteSpace(value));
        }

        headers.ToArray().ShouldBe([Convert.ToBase64String("initial"u8), Convert.ToBase64String("replacement"u8)]);
        await secrets.Received(8).GetAsync("peer-key", Arg.Any<CancellationToken>());
    }

    /// <summary>Only a timeout after a network attempt supplies evidence about peer reachability.</summary>
    /// <example><code>await tests.PublishAsync_DeliveryDeadline_RecordsOnlyNetworkTimeouts("basic");</code></example>
    [Theory]
    [InlineData("shared")]
    [InlineData("basic")]
    [InlineData("network")]
    public async Task PublishAsync_DeliveryDeadline_RecordsOnlyNetworkTimeouts(string phase)
    {
        // Arrange
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        var secrets = Substitute.For<ISecretProvider>();
        secrets.GetAsync("peer-key", Arg.Any<CancellationToken>()).Returns(async call =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());
            return Result<SecretValue>.Failure();
        });
        services.AddSingleton(secrets);
        var handler = new WaitingHandler(started);
        services.AddBroadcasting(o => o.NodeIdentity("node-a").Scopes("Alpha").DeliveryTimeout(TimeSpan.FromSeconds(1)))
            .WithHttpTransport(phase == "shared" ? o => o.SharedSecretFromSecret("peer-key") : null);
        var client = services.AddHttpClient(HttpBroadcastTransport.ClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        if (phase == "basic")
        {
            client.Configure(c => c.WithBasicAuthenticationFromSecret("app", "peer-key").WithTrustedOrigin("https://node-b.dev.test"));
        }

        await using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<IBroadcastRegistryStore>();
        await RegisterAsync(registry, Peer());
        var sut = provider.GetRequiredService<IBroadcastService>();

        // Act
        var pending = sut.PublishAsync(new TestBroadcast("wait"), ["Alpha"]);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        time.Advance(TimeSpan.FromSeconds(1));
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        var delivery = result.Value.Nodes.Single();
        delivery.Outcome.ShouldBe(BroadcastDeliveryOutcome.TimedOut);
        delivery.IsLocalFailure.ShouldBe(phase != "network");
        handler.Contacted.ShouldBe(phase == "network");
        (await registry.FindAsync("node-b")).ConsecutiveFailureCount.ShouldBe(phase == "network" ? 1 : 0);
    }

    private static Task RegisterAsync(IBroadcastRegistryStore registry, BroadcastNodeRegistration peer) =>
        registry.UpsertAsync(new BroadcastNodeRegistrationRequest(peer.NodeIdentity, peer.AdvertisedAddress, ["Alpha"],
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null));

    private static void AddPeerAuthentication(WebApplicationBuilder builder) =>
        builder.Services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>(
            TestAuthenticationHandler.AuthenticationScheme, _ => { });

    private static void SetRequest(HttpContext context, Stream body)
    {
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/_bdk/api/broadcasting";
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = body.Length;
        context.Request.Body = body;
    }

    private static async Task StartNodesAsync(WebApplication first, WebApplication second, IBroadcastRegistryStore registry)
    {
        await first.StartAsync();
        await second.StartAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while ((await registry.GetActiveAsync(["Alpha"], timeout.Token)).Count != 2)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token);
        }
    }

    private static BroadcastNodeRegistration Peer(string origin = "https://node-b.dev.test", string identity = "node-b") =>
        new() { NodeIdentity = identity, AdvertisedAddress = new Uri($"{origin}/_bdk/api/broadcasting") };

    private static BroadcastEnvelope Envelope() =>
        new(Guid.NewGuid(), typeof(TestBroadcast).FullName, ["Alpha"], Serialize(new TestBroadcast("value")),
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(1));

    private static HttpResponseMessage Accepted() =>
        new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new BroadcastNodeDeliveryResult("node-b", BroadcastDeliveryOutcome.Accepted))
        };

    private static byte[] Serialize(TestBroadcast value)
    {
        using var stream = new MemoryStream();
        new SystemTextJsonSerializer().Serialize(value, stream);
        return stream.ToArray();
    }

    private static WebApplication CreateNode(
        string identity,
        IBroadcastRegistryStore registry,
        BroadcastHandlerProbe probe,
        Action<BroadcastingHttpOptionsBuilder> configure,
        Action<WebApplicationBuilder> configureHost = null
    )
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(registry);
        builder.Services.AddSingleton(probe);
        builder
            .Services.AddBroadcasting(options => options.Scopes("Alpha").NodeIdentity(identity))
            .AddHandler<TestBroadcast, ProbedBroadcastHandler>()
            .WithHttpTransport(configure);
        builder.Services.AddHttpClient(HttpBroadcastTransport.ClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                UseProxy = false,
                ConnectCallback = async (context, token) =>
                {
                    var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                    try
                    {
                        await socket.ConnectAsync(IPAddress.Loopback, context.DnsEndPoint.Port, token);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                }
            });
        configureHost?.Invoke(builder);

        var app = builder.Build();
        app.MapEndpoints();
        return app;
    }

    private sealed class TestReceiverPolicy : IBroadcastHttpReceiverPolicy
    {
        /// <inheritdoc />
        /// <example><code>var result = await policy.AuthorizeAsync(context);</code></example>
        public ValueTask<Result> AuthorizeAsync(HttpContext context, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(context.Request.Headers["X-Orders-Peer"] == "incoming" ? Result.Success() : Result.Failure());
    }

    public sealed record TestBroadcast(string Value);

    public sealed record CorrelationResponse(string CorrelationId, string TraceId);

    public sealed class TestBroadcastHandler : IBroadcastHandler<TestBroadcast>
    {
        public Task HandleAsync(
            TestBroadcast payload,
            BroadcastContext context,
            CancellationToken cancellationToken
        ) => Task.CompletedTask;
    }

    public sealed class TestNodeAddressResolver : IBroadcastNodeAddressResolver
    {
        public ValueTask<Uri> ResolveAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new Uri("https://custom-node"));
    }

    public sealed class ProbedBroadcastHandler(
        IBroadcastNodeIdentityProvider identityProvider,
        BroadcastHandlerProbe probe
    ) : IBroadcastHandler<TestBroadcast>
    {
        public Task HandleAsync(
            TestBroadcast payload,
            BroadcastContext context,
            CancellationToken cancellationToken
        )
        {
            probe.Record(identityProvider.GetNodeIdentity());
            return Task.CompletedTask;
        }
    }

    public sealed class BroadcastHandlerProbe
    {
        private readonly ConcurrentDictionary<string, byte> nodes = new(StringComparer.Ordinal);
        private readonly TaskCompletionSource<IReadOnlyCollection<string>> completed = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public void Record(string nodeIdentity)
        {
            this.nodes.TryAdd(nodeIdentity, 0);
            if (this.nodes.Count == 2)
            {
                this.completed.TrySetResult(this.nodes.Keys.ToArray());
            }
        }

        public Task<IReadOnlyCollection<string>> WaitAsync(TimeSpan timeout) =>
            this.completed.Task.WaitAsync(timeout);
    }

    private sealed class SharedBroadcastRegistry(bool hosted = false) : IBroadcastRegistryStore
    {
        private readonly InMemoryBroadcastRegistryStore inner = new(
            new BroadcastingOptions(),
            TimeProvider.System
        );

        public BroadcastRegistryCapabilities Capabilities { get; } = new(true, true);

        /// <summary>Advertises the actual port and optionally a distinct hosted name for each local Kestrel process.</summary>
        /// <example><code>await registry.UpsertAsync(request);</code></example>
        public Task UpsertAsync(
            BroadcastNodeRegistrationRequest request,
            CancellationToken cancellationToken = default
        )
        {
            if (hosted)
            {
                request = request with
                {
                    AdvertisedAddress = new UriBuilder(request.AdvertisedAddress) { Host = $"{request.NodeIdentity}.dev.test" }.Uri
                };
            }

            return this.inner.UpsertAsync(request, cancellationToken);
        }

        public Task RemoveAsync(
            string nodeIdentity,
            CancellationToken cancellationToken = default
        ) => this.inner.RemoveAsync(nodeIdentity, cancellationToken);

        public Task<IReadOnlyList<BroadcastNodeRegistration>> GetActiveAsync(
            IReadOnlyCollection<string> scopes,
            CancellationToken cancellationToken = default
        ) => this.inner.GetActiveAsync(scopes, cancellationToken);

        public Task<BroadcastNodeRegistration> FindAsync(
            string nodeIdentity,
            CancellationToken cancellationToken = default
        ) => this.inner.FindAsync(nodeIdentity, cancellationToken);

        public Task RecordDeliveryAsync(
            string nodeIdentity,
            bool succeeded,
            string failure,
            CancellationToken cancellationToken = default
        ) => this.inner.RecordDeliveryAsync(nodeIdentity, succeeded, failure, cancellationToken);

        public Task RenewLeaseAsync(
            string nodeIdentity,
            DateTimeOffset leaseExpiresUtc,
            CancellationToken cancellationToken = default
        ) => this.inner.RenewLeaseAsync(nodeIdentity, leaseExpiresUtc, cancellationToken);

        public Task ExpireLeasesAsync(
            DateTimeOffset utcNow,
            CancellationToken cancellationToken = default
        ) => this.inner.ExpireLeasesAsync(utcNow, cancellationToken);

        public Task<IReadOnlyList<BroadcastNodeRegistration>> ListAsync(
            CancellationToken cancellationToken = default
        ) => this.inner.ListAsync(cancellationToken);
    }

    private sealed class WaitingHandler(TaskCompletionSource started) : HttpMessageHandler
    {
        /// <summary>Gets whether the pipeline reached the network.</summary>
        /// <example><code>handler.Contacted.ShouldBeTrue();</code></example>
        public bool Contacted { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            this.Contacted = true;
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return Accepted();
        }
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        /// <summary>Gets the destinations that reached the network.</summary>
        /// <example><code>handler.Destinations.ShouldBeEmpty();</code></example>
        public ConcurrentQueue<Uri> Destinations { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            this.Destinations.Enqueue(request.RequestUri);
            return Task.FromResult(respond(request));
        }
    }

    private sealed class CorrelationRecordingHandler : HttpMessageHandler
    {
        public string CapturedCorrelationId { get; private set; }

        public bool HasLegacyCorrelationHeader { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            this.CapturedCorrelationId = request
                .Headers.GetValues(CorrelationId.HeaderName)
                .Single();
            this.HasLegacyCorrelationHeader = request.Headers.Contains("X-Correlation-Id");
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(
                        new BroadcastNodeDeliveryResult(
                            "node-b",
                            BroadcastDeliveryOutcome.Accepted
                        )
                    ),
                }
            );
        }
    }

    private sealed class TestAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder
    ) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string AuthenticationScheme = "TestBearer";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var token = this.Request.Headers.Authorization.ToString();
            if (token is not ("Bearer valid" or "Bearer unrelated" or "Bearer wrong-audience" or "TestBearer valid"))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.Name, "test"),
                    new Claim("aud", token == "Bearer wrong-audience" ? "invoices" : "orders"),
                    new Claim("client_id", token == "Bearer unrelated" ? "other-service" : "order-service")
                ],
                AuthenticationScheme
            );
            var ticket = new AuthenticationTicket(
                new ClaimsPrincipal(identity),
                AuthenticationScheme
            );
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
}

/// <summary>
///     Prevents the Kestrel-based broadcasting tests from competing with other test hosts for runtime resources.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class BroadcastingHttpTestCollection
{
    /// <summary>
    ///     Gets the xUnit collection name used by the broadcasting HTTP tests.
    /// </summary>
    public const string Name = "Broadcasting HTTP tests";
}
