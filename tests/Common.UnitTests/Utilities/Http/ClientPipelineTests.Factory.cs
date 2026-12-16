// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities.Http;

using Microsoft.Extensions.DependencyInjection;

public sealed partial class ClientPipelineTests
{
    /// <summary>Neither an approved nor a denied synchronous request can bypass the async credential checks.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Send_ManagedClient</code></example>
    [Theory]
    [InlineData("orders")]
    [InlineData("http://different.invalid/orders")]
    public async Task Send_ManagedClient_BlocksBeforeTransport(string target)
    {
        using var wire = new SynchronousTransport();
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            services.AddHttpClient("shipping").Configure(c => c.WithBaseAddress(BaseAddress)
                .WithApiKey(Marker).RequireAuthentication().RequireHttps()).ConfigurePrimaryHttpMessageHandler(() => wire);
            services.AddHttpClient("ordinary").ConfigurePrimaryHttpMessageHandler(() => wire);
        });
        using var sut = Create(host);
        using var message = new HttpRequestMessage(HttpMethod.Get, target);

        Should.Throw<NotSupportedException>(() => sut.Send(message)).Message.ShouldContain("SendAsync");
        var handlers = host.Services.GetRequiredService<IHttpMessageHandlerFactory>();
        using var invoker = new HttpMessageInvoker(handlers.CreateHandler("shipping"), disposeHandler: false);
        using var direct = new HttpRequestMessage(HttpMethod.Get, new Uri(sut.BaseAddress, target));
        Should.Throw<NotSupportedException>(() => invoker.Send(direct, default)).Message.ShouldContain("SendAsync");
        wire.Calls.ShouldBe(0);

        using var ordinary = Create(host, "ordinary");
        using var normal = new HttpRequestMessage(HttpMethod.Get, BaseAddress);
        using var response = ordinary.Send(normal);
        wire.Calls.ShouldBe(1);
    }

    /// <summary>Each factory creation uses its own configured address, even when the pooled handler is shared.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~CreateClient_ChangingAddress</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateClient_ChangingAddress_IsolatesClientOriginsInEitherOrder(bool configureFirst)
    {
        var firstAddress = new Uri(BaseAddress);
        var secondAddress = new Uri("https://second.invalid/api/");
        var address = firstAddress;
        var destinations = new List<Uri>();
        var builds = 0;
        using var wire = new IntegrationTestHost.Transport(request =>
        {
            request.Headers.GetValues("X-Api-Key").Single().ShouldBe(Marker);
            destinations.Add(request.RequestUri);
            return new();
        });
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            var builder = services.AddHttpClient("shipping");
            if (configureFirst)
            {
                builder.ConfigureHttpClient(client => client.BaseAddress = address);
            }

            builder.Configure(c => c.WithApiKey(Marker).RequireHttps().WithHealthCheck("health"));
            if (!configureFirst)
            {
                builder.ConfigureHttpClient(client => client.BaseAddress = address);
            }

            builder.ConfigurePrimaryHttpMessageHandler(() =>
            {
                builds++;
                return wire;
            });
        });
        using var first = Create(host);
        Status(host).BaseAddress.ShouldBe("https://shipping.invalid");
        address = secondAddress;
        using var sut = Create(host);
        Status(host).BaseAddress.ShouldBe("https://second.invalid");

        using var secondCall = await sut.GetAsync("orders");
        using var firstCall = await first.GetAsync("orders");
        var check = await host.Services.GetRequiredService<IHttpClientHealthTransport>().SendAsync("shipping");
        check.IsSuccess.ShouldBeTrue();
        using var health = check.Value;
        var denied = await Should.ThrowAsync<OutboundRequestException>(() => sut.GetAsync(firstAddress));
        denied.Code.ShouldBe("DestinationDenied");
        await Should.ThrowAsync<OutboundRequestException>(() => first.GetAsync(secondAddress));

        builds.ShouldBe(1);
        destinations.ShouldBe(new[] { new Uri(secondAddress, "orders"), new Uri(firstAddress, "orders"), new Uri(secondAddress, "health") });
    }

    /// <summary>Changing the address after factory creation cannot grant permission to send credentials elsewhere.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~SendAsync_ReassignedBaseAddress</code></example>
    [Fact]
    public async Task SendAsync_ReassignedBaseAddress_DeniesNewOrigin()
    {
        using var wire = new IntegrationTestHost.Transport(_ => new());
        await using var host = IntegrationTestHost.BuildHost(services => services.AddHttpClient("shipping")
            .Configure(c => c.WithApiKey(Marker))
            .ConfigureHttpClient(client => client.BaseAddress = new Uri(BaseAddress))
            .ConfigurePrimaryHttpMessageHandler(() => wire));
        using var sut = Create(host);
        sut.BaseAddress = new Uri("https://different.invalid/");

        var denied = await Should.ThrowAsync<OutboundRequestException>(() => sut.GetAsync("orders"));

        denied.Code.ShouldBe("DestinationDenied");
        wire.Calls.ShouldBe(0);
    }

    /// <summary>A late .NET callback cannot relax a fixed origin configured by the application.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~SendAsync_ExplicitOrigin</code></example>
    [Fact]
    public async Task SendAsync_ExplicitOrigin_RejectsLateOverrideBeforeCredentialAcquisition()
    {
        var acquisitions = 0;
        using var wire = new IntegrationTestHost.Transport(_ => new());
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            services.AddAccessTokens(tokens => tokens.Add("ticket", t => t.FromFactory((_, _) =>
            {
                acquisitions++;
                return Task.FromResult(Token("ticket"));
            })));
            services.AddHttpClient("shipping")
                .Configure(c => c.WithBaseAddress(BaseAddress).WithAccessToken("ticket"))
                .ConfigureHttpClient(client => client.BaseAddress = new Uri("https://different.invalid/"))
                .ConfigurePrimaryHttpMessageHandler(() => wire);
        });
        using var sut = Create(host);

        var denied = await Should.ThrowAsync<OutboundRequestException>(() => sut.GetAsync("orders"));

        denied.Code.ShouldBe("DestinationDenied");
        acquisitions.ShouldBe(0);
        wire.Calls.ShouldBe(0);
    }

    /// <summary>Two clients sharing the same handler retain independent deadlines.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~SendAsync_ConcurrentClients</code></example>
    [Fact]
    public async Task SendAsync_ConcurrentClients_UseTheirOwnFactoryTimeout()
    {
        var timeout = TimeSpan.FromMinutes(1);
        using var wire = new IntegrationTestHost.Transport(request => new() { RequestMessage = request });
        await using var host = IntegrationTestHost.BuildHost(services => services.AddHttpClient("shipping")
            .Configure(c => c.WithBaseAddress(BaseAddress).WithChaos(x => x.Enabled()
                .InjectLatency(1, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(12))))
            .ConfigureHttpClient(client => client.Timeout = timeout)
            .ConfigurePrimaryHttpMessageHandler(() => wire));
        using var first = Create(host);
        timeout = TimeSpan.FromSeconds(5);
        using var sut = Create(host);
        Status(host).Timeout.ShouldBe(timeout);

        var earlier = first.GetAsync("first");
        var later = sut.GetAsync("second");
        host.Clock.Advance(TimeSpan.FromSeconds(6));

        await Should.ThrowAsync<OperationCanceledException>(() => later.WaitAsync(TimeSpan.FromSeconds(5)));
        earlier.IsCompleted.ShouldBeFalse();
        host.Clock.Advance(TimeSpan.FromSeconds(7));
        using var response = await earlier.WaitAsync(TimeSpan.FromSeconds(5));
        wire.Calls.ShouldBe(1);
        response.RequestMessage.RequestUri.AbsolutePath.ShouldBe("/first");
    }

    private sealed class SynchronousTransport : HttpMessageHandler
    {
        public int Calls;

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            this.Calls++;
            return new();
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
