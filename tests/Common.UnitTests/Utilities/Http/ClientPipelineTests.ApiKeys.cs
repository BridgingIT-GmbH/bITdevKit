// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities.Http;

using System.Net;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Verifies API key placement at the transport boundary.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ApiKey</code></example>
public sealed partial class ClientPipelineTests
{
    /// <summary>Checks conventional and custom names for both API key locations.</summary>
    /// <example><code>await Configure_ApiKeyLocation_SendsOneCredential("Query", null, null, "apikey");</code></example>
    [Theory]
    [InlineData(null, null, null, "X-Api-Key")]
    [InlineData("Header", "X-Partner", null, "X-Partner")]
    [InlineData("Query", null, null, "apikey")]
    [InlineData("query", null, "access_key", "access_key")]
    [InlineData(null, null, "api-key", "api-key")]
    public async Task Configure_ApiKeyLocation_SendsOneCredential(string location, string header, string query, string name)
    {
        var settings = Settings(("BaseAddress", BaseAddress), ("ApiKey:Value", Marker),
            ("ApiKey:Location", location), ("ApiKey:HeaderName", header), ("ApiKey:QueryParameterName", query));
        var seen = new List<(string Query, string Header)>();
        using var wire = new IntegrationTestHost.Transport(request =>
        {
            seen.Add((request.RequestUri.Query, request.Headers.TryGetValues(header ?? "X-Api-Key", out var keys) ? keys.Single() : null));
            return new() { RequestMessage = request };
        });
        await using var host = IntegrationTestHost.BuildHost(services =>
            services.AddHttpClient("shipping").Configure(settings).ConfigurePrimaryHttpMessageHandler(() => wire));
        using var sut = Create(host);

        using var response = await sut.GetAsync("forecast");

        var isQuery = query != null || location == "Query";
        seen.Single().ShouldBe(isQuery ? ($"?{name}={Marker}", (string)null) : ("", Marker));
        Status(host).Authentication.ShouldBe(isQuery ? "API key (query)" : "API key");
        response.RequestMessage.RequestUri.AbsoluteUri.ShouldBe(BaseAddress + "forecast");
        response.RequestMessage.Headers.Contains(header ?? "X-Api-Key").ShouldBeFalse();
        AssertRedacted(host);
    }

    /// <summary>Ensures retries share a single lookup, encoding is preserved and the next operation picks up rotation.</summary>
    /// <example><code>await SendAsync_QueryApiKey_RetriesOnceAndRestoresUri();</code></example>
    [Fact]
    public async Task SendAsync_QueryApiKey_RetriesOnceAndRestoresUri()
    {
        const string Path = "orders?city=New%20York&ampersand=%26#details";
        var secrets = Substitute.For<ISecretProvider>();
        secrets.GetAsync("key", Arg.Any<CancellationToken>()).Returns(Secret(Marker + "+&=/#?% ü"), Secret("next"));
        var seen = new List<string>();
        using var wire = new IntegrationTestHost.Transport(request =>
        {
            seen.Add(request.RequestUri.AbsoluteUri);
            return new(seen.Count == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK) { RequestMessage = request };
        });
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            services.AddSingleton(secrets);
            services.AddHttpClient("shipping")
                .WithApiKeyFromSecret("key", ApiKeyLocation.Query, "access_key")
                .Configure(c => c.WithBaseAddress(BaseAddress).WithResilience(r => r.WithRetries(1).WithRetryDelay(TimeSpan.Zero)))
                .ConfigurePrimaryHttpMessageHandler(() => wire);
        });
        using var sut = Create(host);

        using var first = await sut.GetAsync(Path);
        using var second = await sut.GetAsync(Path);

        var original = BaseAddress + Path;
        var expected = original.Replace("#details", $"&access_key={Marker}%2B%26%3D%2F%23%3F%25%20%C3%BC#details");
        seen.ShouldBe(new[] { expected, expected, original.Replace("#details", "&access_key=next#details") });
        first.RequestMessage.RequestUri.AbsoluteUri.ShouldBe(original);
        second.RequestMessage.RequestUri.AbsoluteUri.ShouldBe(original);
        await secrets.Received(2).GetAsync("key", Arg.Any<CancellationToken>());
        AssertRedacted(host);
    }

    /// <summary>Refuses duplicate parameter names before looking up credentials, including differently encoded names.</summary>
    /// <example><code>await SendAsync_DuplicateApiKey_RejectsRequest("apikey=old");</code></example>
    [Theory]
    [InlineData("apikey=old")]
    [InlineData("q=one&key=value&APIKEY")]
    [InlineData("%61pike%79=old")]
    public async Task SendAsync_DuplicateApiKey_RejectsRequest(string query)
    {
        var secrets = Substitute.For<ISecretProvider>();
        using var wire = new IntegrationTestHost.Transport(_ => new());
        await using var host = Build(wire, c => c.WithApiKeyFromSecret("key", ApiKeyLocation.Query), s => s.AddSingleton(secrets));
        using var sut = Create(host);

        var error = await Should.ThrowAsync<OutboundRequestException>(() => sut.GetAsync($"forecast?{query}"));

        error.Code.ShouldBe("ConfigurationError");
        await secrets.DidNotReceiveWithAnyArgs().GetAsync(default, default);
        wire.Calls.ShouldBe(0);
    }

    /// <summary>Rejects inconsistent or unsafe placement settings before reaching the primary handler.</summary>
    /// <example><code>await Configure_ApiKeyConflict_RejectsClient("Query", "X-Key", "key");</code></example>
    [Theory]
    [InlineData("Query", "X-Key", "key")]
    [InlineData("Header", null, "key")]
    [InlineData("Query", null, "")]
    [InlineData("Query", null, "name&extra")]
    [InlineData("Body", null, null)]
    [InlineData("Header,Query", null, null)]
    public async Task Configure_ApiKeyConflict_RejectsClient(string location, string header, string query)
    {
        var settings = Settings(("BaseAddress", BaseAddress), ("ApiKey:Value", Marker),
            ("ApiKey:Location", location), ("ApiKey:HeaderName", header), ("ApiKey:QueryParameterName", query));
        using var wire = new IntegrationTestHost.Transport(_ => new());
        await using var host = IntegrationTestHost.BuildHost(services =>
            services.AddHttpClient("shipping").Configure(settings).ConfigurePrimaryHttpMessageHandler(() => wire));
        using var sut = Create(host);

        var error = await Should.ThrowAsync<OutboundRequestException>(() => sut.GetAsync("forecast"));

        error.Code.ShouldBe("ConfigurationError");
        wire.Calls.ShouldBe(0);
        AssertRedacted(host);
    }

    /// <summary>Restores the caller's URI even if a transport exception contains the authenticated URI.</summary>
    /// <example><code>await SendAsync_ApiKeyTransportFailure_RemovesCredentials();</code></example>
    [Fact]
    public async Task SendAsync_ApiKeyTransportFailure_RemovesCredentials()
    {
        var config = Settings(("BaseAddress", BaseAddress), ("ApiKey:HeaderName", "X-Other"), ("ApiKey:Value", "overridden"));
        config["External:Key"] = Marker;
        string target = null;
        using var wire = new IntegrationTestHost.Transport(request =>
        {
            target = request.RequestUri.AbsoluteUri;
            throw new HttpRequestException(target);
        });
        await using var host = IntegrationTestHost.BuildHost(services => services.AddHttpClient("shipping")
            .Configure(config).WithApiKeyFromConfiguration(config, "External:Key", ApiKeyLocation.Query)
            .ConfigurePrimaryHttpMessageHandler(() => wire));
        using var sut = Create(host);
        using var request = new HttpRequestMessage(HttpMethod.Get, "forecast");

        var error = await Should.ThrowAsync<HttpRequestException>(() => sut.SendAsync(request));

        target.ShouldBe(BaseAddress + "forecast?apikey=" + Marker);
        error.ToString().ShouldNotContain(Marker);
        request.RequestUri.AbsoluteUri.ShouldBe(BaseAddress + "forecast");
        AssertRedacted(host);
    }

    /// <summary>Checks that only authenticated probes carry the key and that each response retains its original URI.</summary>
    /// <example><code>await SendAsync_ApiKeyProbe_RespectsAnonymousSetting(true);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SendAsync_ApiKeyProbe_RespectsAnonymousSetting(bool anonymous)
    {
        string target = null;
        using var wire = new IntegrationTestHost.Transport(request =>
        {
            target = request.RequestUri.Query;
            return new() { RequestMessage = request };
        });
        await using var host = Build(wire, c => c.WithApiKey(Marker, ApiKeyLocation.Query)
            .WithHealthCheck(h => h.WithEndpoint("/health?light=true").AllowAnonymous(anonymous)));
        var sut = host.Services.GetRequiredService<IHttpClientHealthTransport>();

        using var response = (await sut.SendAsync("shipping")).Value;

        target.ShouldBe(anonymous ? "?light=true" : "?light=true&apikey=" + Marker);
        response.RequestMessage.RequestUri.Query.ShouldBe("?light=true");
        AssertRedacted(host);
    }

    /// <summary>Ensures cancellation during dispatch cannot leave the credential on the request.</summary>
    /// <example><code>await SendAsync_QueryApiKeyCancellation_RestoresOriginalUri();</code></example>
    [Fact]
    public async Task SendAsync_QueryApiKeyCancellation_RestoresOriginalUri()
    {
        using var source = new CancellationTokenSource();
        using var wire = new IntegrationTestHost.Transport(_ =>
        {
            source.Cancel();
            throw new OperationCanceledException(source.Token);
        });
        await using var host = Build(wire, c => c.WithApiKey(Marker, ApiKeyLocation.Query));
        using var sut = Create(host);
        using var request = new HttpRequestMessage(HttpMethod.Get, "rates?region=north");

        await Should.ThrowAsync<OperationCanceledException>(() => sut.SendAsync(request, source.Token));

        wire.Calls.ShouldBe(1);
        request.RequestUri.AbsoluteUri.ShouldBe(BaseAddress + "rates?region=north");
        AssertRedacted(host);
    }
}
