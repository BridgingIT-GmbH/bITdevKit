// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common.UnitTests.Utilities.Http;

using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Verifies retry eligibility, challenge limits and stable write keys.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ClientPipelineTests</code></example>
public sealed partial class ClientPipelineTests
{
    /// <summary>Exhausts two transient retries but never restarts the budget after a challenge.</summary>
    /// <example><code>await SendAsync_InterleavedFailures_UsesIndependentBudgets();</code></example>
    [Fact]
    public async Task SendAsync_InterleavedFailures_UsesIndependentBudgets()
    {
        var seen = new List<string>();
        var acquisitions = 0;
        using var wire = new IntegrationTestHost.Transport(request =>
        {
            seen.Add(request.Headers.Authorization.Parameter);
            return seen.Count == 2 ? Challenge() : new(HttpStatusCode.ServiceUnavailable);
        });
        await using var host = Build(wire, c => c.WithAccessToken("ticket").WithResilience(r => r.WithRetryDelay(TimeSpan.Zero)),
            s => s.AddAccessTokens(tokens => tokens.Add("ticket", t => t.FromFactory((_, _) =>
                Task.FromResult(Token($"ticket-{Interlocked.Increment(ref acquisitions)}"))))));
        using var sut = Create(host);

        using var result = await sut.GetAsync("orders");

        result.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        seen.ShouldBe(new[] { "ticket-1", "ticket-1", "ticket-2", "ticket-2" });
        var traffic = Status(host).Traffic;
        traffic.AuthenticationReplays.ShouldBe(1);
        traffic.Retries.ShouldBe(2);
        traffic.PartnerFailures.ShouldBe(4);
    }

    /// <summary>Only a Bearer invalid_token error on a 401 permits one replay.</summary>
    /// <example><code>await SendAsync_Challenge_RejectsOnlyTheSentToken(403, "Bearer error=invalid_token", 1);</code></example>
    [Theory]
    [InlineData(403, "Bearer error=\"invalid_token\"", 1)]
    [InlineData(401, "Bearer error=\"insufficient_scope\"", 1)]
    [InlineData(401, "Basic error=invalid_token", 1)]
    [InlineData(401, "Bearer error_description=\"no, error=invalid_token\"", 1)]
    [InlineData(401, "Bearer realm=\"test\", error=\"invalid_token\"", 2)]
    public async Task SendAsync_Challenge_RejectsOnlyTheSentToken(int status, string challenge, int attempts)
    {
        var acquisitions = 0;
        using var wire = new IntegrationTestHost.Transport(_ =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)status);
            response.Headers.TryAddWithoutValidation("WWW-Authenticate", challenge);
            return response;
        });
        await using var host = Build(wire, c => c.WithAccessToken("ticket").WithResilience(),
            s => s.AddAccessTokens(tokens => tokens.Add("ticket", t => t.FromFactory((_, _) =>
                Task.FromResult(Token($"ticket-{Interlocked.Increment(ref acquisitions)}"))))));
        using var sut = Create(host);

        using var result = await sut.GetAsync("orders");

        ((int)result.StatusCode).ShouldBe(status);
        acquisitions.ShouldBe(attempts);
        wire.Calls.ShouldBe(attempts);
        host.Services.GetRequiredService<IAccessTokenStatusProvider>().GetStatus("ticket").Value.IsUsable.ShouldBe(attempts == 1);
    }

    /// <summary>Honors a Retry-After beyond the remaining operation budget on both real and synthetic responses.</summary>
    /// <example><code>await SendAsync_LongRetryAfter_SkipsDelay(true);</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendAsync_LongRetryAfter_SkipsDelay(bool simulated)
    {
        var delay = TimeSpan.FromMinutes(1);
        using var wire = new IntegrationTestHost.Transport(_ => new(HttpStatusCode.TooManyRequests)
        {
            Headers = { RetryAfter = new RetryConditionHeaderValue(delay) }
        });
        await using var host = Build(wire, c => c.WithResilience().WithChaos(x => x.Enabled(simulated).InjectRateLimit(1, delay)));
        using var sut = Create(host);

        using var result = await sut.GetAsync("orders").WaitAsync(TimeSpan.FromSeconds(5));

        result.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        wire.Calls.ShouldBe(simulated ? 0 : 1);
        Status(host).Traffic.Attempts.ShouldBe(1);
        Status(host).Traffic.Throttled.ShouldBe(1);
        Status(host).Traffic.PartnerFailures.ShouldBe(simulated ? 0 : 1);
    }

    /// <summary>Preserves the host retry count in either registration order, including on health exclusions.</summary>
    /// <example><code>await Configure_ExistingResilience_DoesNotMultiplyAttempts(true);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Configure_ExistingResilience_DoesNotMultiplyAttempts(bool hostFirst)
    {
        using var wire = new IntegrationTestHost.Transport(_ => new(HttpStatusCode.ServiceUnavailable));
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            var builder = services.AddHttpClient("shipping").ConfigurePrimaryHttpMessageHandler(() => wire);
            if (hostFirst) { AddHost(); }

            builder.Configure(c => c.WithBaseAddress(BaseAddress).WithResilience().WithHealthCheck("/probe"));
            if (!hostFirst) { AddHost(); }

            void AddHost() => builder.AddStandardResilienceHandler(options =>
            {
                options.Retry.MaxRetryAttempts = 1;
                options.Retry.Delay = TimeSpan.Zero;
            });
        });
        using var sut = Create(host);

        using var result = await sut.GetAsync("orders").WaitAsync(TimeSpan.FromSeconds(5));
        wire.Calls.ShouldBe(2);
        var probe = await host.Services.GetRequiredService<IHttpClientHealthTransport>().SendAsync("shipping");
        using var check = probe.Value;

        result.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        check.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        wire.Calls.ShouldBe(3);
        Status(host).Traffic.Retries.ShouldBe(1);
    }

    /// <summary>Retries replayable reads on transient status codes and network failures.</summary>
    /// <example><code>await SendAsync_TransientFailure_ExhaustsTwoRetries(503);</code></example>
    [Theory]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(503)]
    [InlineData(0)]
    public async Task SendAsync_TransientFailure_ExhaustsTwoRetries(int status)
    {
        using var wire = new IntegrationTestHost.Transport(_ => status == 0 ? throw new HttpRequestException(Marker) : new((HttpStatusCode)status));
        await using var host = Build(wire, c => c.WithResilience(r => r.WithRetryDelay(TimeSpan.Zero)));
        using var sut = Create(host);
        if (status == 0)
        {
            var error = await Should.ThrowAsync<HttpRequestException>(() => sut.GetAsync("orders"));
            error.ToString().ShouldNotContain(Marker);
        }
        else
        {
            using var response = await sut.GetAsync("orders");
            ((int)response.StatusCode).ShouldBe(status);
        }

        wire.Calls.ShouldBe(3);
        Status(host).Traffic.Retries.ShouldBe(2);
        AssertRedacted(host);
    }

    /// <summary>Reuses one key and the same payload after a lost response and requires explicit write replay.</summary>
    /// <example><code>await SendAsync_Idempotency_ProtectsOnlyEligibleWrites();</code></example>
    [Fact]
    public async Task SendAsync_Idempotency_ProtectsOnlyEligibleWrites()
    {
        using var carrier = new CarrierTransport();
        await using var host = Build(carrier, c => c.WithResilience(r => r.WithRetryDelay(TimeSpan.Zero)).WithIdempotency("Shipment-Key"));
        using var sut = Create(host);

        using var shipment = new HttpRequestMessage(HttpMethod.Post, "orders") { Content = new StringContent("box") };
        using var accepted = await sut.SendAsync(shipment.WithWriteRetries());
        using var next = new HttpRequestMessage(HttpMethod.Post, "orders") { Content = new StringContent("parcel") };
        using var separate = await sut.SendAsync(next);
        using var supplied = new HttpRequestMessage(HttpMethod.Post, "orders") { Content = new StringContent("gift") };
        using var retry = await sut.SendAsync(supplied.WithIdempotencyKey("provided").WithWriteRetries());
        using var streaming = new HttpRequestMessage(HttpMethod.Post, "orders") { Content = new StreamContent(new MemoryStream([1, 2])) };
        using var upload = await sut.SendAsync(streaming.WithWriteRetries());

        accepted.IsSuccessStatusCode.ShouldBeTrue();
        separate.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        retry.IsSuccessStatusCode.ShouldBeTrue();
        upload.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        carrier.writes.Count.ShouldBe(6);
        carrier.writes[0].ShouldBe(carrier.writes[1]);
        Guid.TryParse(carrier.writes[0].Key, out _).ShouldBeTrue();
        carrier.writes[2].Key.ShouldNotBe(carrier.writes[0].Key);
        carrier.writes[3].ShouldBe(("provided", "gift"));
        carrier.writes[4].ShouldBe(carrier.writes[3]);
        carrier.shipments.Count.ShouldBe(4);
        shipment.WasDispatched().ShouldBeTrue();
    }

    /// <summary>Keeps one host retry budget when the first retry receives an invalid token challenge.</summary>
    /// <example><code>await SendAsync_HostResilience_ChallengeKeepsOriginalBudget();</code></example>
    [Fact]
    public async Task SendAsync_HostResilience_ChallengeKeepsOriginalBudget()
    {
        var attempts = 0;
        var acquisitions = 0;
        using var wire = new IntegrationTestHost.Transport(_ =>
            ++attempts == 2 ? Challenge() : new(HttpStatusCode.ServiceUnavailable));
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            services.AddAccessTokens(tokens => tokens.Add("ticket", t => t.FromFactory((_, _) =>
                Task.FromResult(Token($"ticket-{Interlocked.Increment(ref acquisitions)}")))));
            services.AddHttpClient("shipping").Configure(c => c.WithBaseAddress(BaseAddress).WithAccessToken("ticket").WithResilience())
                .ConfigurePrimaryHttpMessageHandler(() => wire).AddStandardResilienceHandler(options =>
                {
                    options.Retry.MaxRetryAttempts = 1;
                    options.Retry.Delay = TimeSpan.Zero;
                });
        });
        using var sut = Create(host);

        using var response = await sut.GetAsync("orders").WaitAsync(TimeSpan.FromSeconds(5));

        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        attempts.ShouldBe(3);
        acquisitions.ShouldBe(2);
        Status(host).Traffic.Retries.ShouldBe(1);
        Status(host).Traffic.AuthenticationReplays.ShouldBe(1);
    }

    /// <summary>Obtains one secret for the write, keeps the partner key and never replays streaming bodies.</summary>
    /// <example><code>await SendAsync_WriteChallenge_PreservesKeys(false);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SendAsync_WriteChallenge_PreservesKeys(bool streaming)
    {
        var secrets = Substitute.For<ISecretProvider>();
        secrets.GetAsync("key", Arg.Any<CancellationToken>()).Returns(Secret(Marker));
        var acquisitions = 0;
        var writes = new List<(string Key, string ApiKey, string Token)>();
        using var wire = new IntegrationTestHost.Transport(request =>
        {
            writes.Add((request.Headers.GetValues("Idempotency-Key").Single(),
                request.Headers.GetValues("X-Api-Key").Single(), request.Headers.Authorization.Parameter));
            return writes.Count == 1 ? Challenge() : new(HttpStatusCode.OK);
        });
        await using var host = Build(wire, c => c.WithIdempotency().WithWriteRetries().WithApiKeyFromSecret("key")
            .WithAccessToken("ticket").WithResilience(), services =>
        {
            services.AddSingleton(secrets);
            services.AddAccessTokens(tokens => tokens.Add("ticket", t => t.FromFactory((_, _) =>
                Task.FromResult(Token($"ticket-{Interlocked.Increment(ref acquisitions)}")))));
        });
        using var sut = Create(host);
        using var message = new HttpRequestMessage(HttpMethod.Post, "orders")
        {
            Content = streaming ? new StreamContent(new MemoryStream([1, 2])) : new StringContent("box")
        };
        message.Headers.Add("Idempotency-Key", "order-201");

        using var response = await sut.SendAsync(message);

        response.StatusCode.ShouldBe(streaming ? HttpStatusCode.Unauthorized : HttpStatusCode.OK);
        writes.Count.ShouldBe(streaming ? 1 : 2);
        writes[0].ShouldBe(("order-201", Marker, "ticket-1"));
        if (!streaming) { writes[1].ShouldBe(("order-201", Marker, "ticket-2")); }

        await secrets.Received(1).GetAsync("key", Arg.Any<CancellationToken>());
        acquisitions.ShouldBe(2);
        AssertRedacted(host);
    }

    /// <summary>A deadline while waiting on Secrets prevents all network attempts and reports the timeout locally.</summary>
    /// <example><code>await SendAsync_SecretDeadline_DoesNotMarkDispatched();</code></example>
    [Fact]
    public async Task SendAsync_SecretDeadline_DoesNotMarkDispatched()
    {
        var source = new IntegrationTestHost.PendingSource<Result<SecretValue>>();
        var secrets = Substitute.For<ISecretProvider>();
        secrets.GetAsync("key", Arg.Any<CancellationToken>()).Returns(call => source.ReadAsync(call.Arg<CancellationToken>()));
        using var wire = new IntegrationTestHost.Transport(_ => new());
        await using var host = Build(wire, c => c.WithApiKeyFromSecret("key").WithResilience(r =>
            r.WithTotalTimeout(TimeSpan.FromSeconds(2))), s => s.AddSingleton(secrets));
        using var sut = Create(host);
        using var request = new HttpRequestMessage(HttpMethod.Get, "orders");

        var pending = sut.SendAsync(request);
        source.Calls.ShouldBe(1);
        host.Clock.Advance(TimeSpan.FromSeconds(3));
        await Should.ThrowAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));

        wire.Calls.ShouldBe(0);
        request.WasDispatched().ShouldBeFalse();
        Status(host).Traffic.Timeouts.ShouldBe(1);
        Status(host).History.Single().Attempts.ShouldBe(0);
    }

    private static HttpResponseMessage Challenge()
    {
        var response = new HttpResponseMessage(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue("Bearer", "error=\"invalid_token\""));
        return response;
    }

    private sealed class CarrierTransport : HttpMessageHandler
    {
        internal readonly List<(string Key, string Payload)> writes = [];
        internal readonly HashSet<string> shipments = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var key = request.Headers.GetValues("Shipment-Key").Single();
            this.writes.Add((key, await request.Content.ReadAsStringAsync(cancellationToken)));
            if (!this.shipments.Add(key)) { return new(HttpStatusCode.OK); }

            if (this.writes.Count == 1) { throw new HttpRequestException("Response lost."); }

            return new(HttpStatusCode.ServiceUnavailable);
        }
    }
}
