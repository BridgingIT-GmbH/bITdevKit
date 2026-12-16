// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common.UnitTests.Utilities.Http;

using System.Net;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Exercises simulation selection, request exclusions and bounded diagnostics.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ClientPipelineTests</code></example>
public sealed partial class ClientPipelineTests
{
    /// <summary>A successful third attempt records two injections and zero partner failures independently of checks.</summary>
    /// <example><code>await SendAsync_SimulatedRecovery_SeparatesRequestsAttemptsAndChecks();</code></example>
    [Fact]
    public async Task SendAsync_SimulatedRecovery_SeparatesRequestsAttemptsAndChecks()
    {
        using var wire = new IntegrationTestHost.Transport(_ => new());
        await using var host = Build(wire, c => c.WithApiKey(Marker).WithMetrics().WithHealthCheck("/probe")
            .WithResilience(r => r.WithRetryDelay(TimeSpan.Zero))
            .WithChaos(x => x.Enabled().InjectStatusCode(HttpStatusCode.ServiceUnavailable, t => t.First(2))));
        using var sut = Create(host);

        using var response = await sut.GetAsync("orders?" + Marker).WaitAsync(TimeSpan.FromSeconds(5));
        wire.Calls.ShouldBe(1);
        var check = await host.Services.GetRequiredService<IHttpClientHealthTransport>().SendAsync("shipping");
        using var probe = check.Value;

        response.IsSuccessStatusCode.ShouldBeTrue();
        probe.IsSuccessStatusCode.ShouldBeTrue();
        wire.Calls.ShouldBe(2);
        var traffic = Status(host).Traffic;
        traffic.Requests.ShouldBe(1);
        traffic.Successes.ShouldBe(1);
        traffic.Attempts.ShouldBe(3);
        traffic.Retries.ShouldBe(2);
        traffic.Recoveries.ShouldBe(1);
        traffic.Simulations["StatusCode"].ShouldBe(2);
        traffic.PartnerFailures.ShouldBe(0);
        host.Measurements.ShouldContain(m => m.Name == "bdk_httpclients_retries" && m.Value == 2);
        host.Measurements.ShouldContain(m => m.Name == "bdk_httpclients_recoveries" && m.Value == 1);
        AssertRedacted(host);
    }

    /// <summary>The first firing rule wins while all matching counters progress, regardless of excluded traffic.</summary>
    /// <example><code>await SendAsync_FilteredRules_AdvanceOnlyMatchingAttempts();</code></example>
    [Fact]
    public async Task SendAsync_FilteredRules_AdvanceOnlyMatchingAttempts()
    {
        using var wire = new IntegrationTestHost.Transport(_ => new());
        await using var host = Build(wire, c => c.WithHealthCheck("/orders").WithChaos(x => x.Enabled()
            .InjectStatusCode(0, HttpStatusCode.BadRequest)
            .InjectStatusCode(HttpStatusCode.ServiceUnavailable, t => t.First(2).ForMethod(HttpMethod.Get).ForPath("/orders"))
            .InjectStatusCode(HttpStatusCode.BadGateway, t => t.Every(2).ForMethod(HttpMethod.Get).ForPath("/orders"))));
        using var sut = Create(host);
        foreach (var purpose in new[] { RequestPurpose.Discovery, RequestPurpose.Token, RequestPurpose.Secret })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "orders");
            using var response = await sut.SendAsync(request.ForIntegration(purpose));
            response.IsSuccessStatusCode.ShouldBeTrue();
        }

        using var probe = (await host.Services.GetRequiredService<IHttpClientHealthTransport>().SendAsync("shipping")).Value;
        using var unmatched = await sut.GetAsync("other");
        using var write = await sut.PostAsync("orders", null);
        var statuses = new List<int>();
        for (var index = 0; index < 5; index++)
        {
            using var response = await sut.GetAsync($"orders?index={index}");
            statuses.Add((int)response.StatusCode);
        }

        statuses.ShouldBe(new[] { 503, 503, 200, 502, 200 });
        wire.Calls.ShouldBe(8);
        Status(host).Traffic.Requests.ShouldBe(7);
        Status(host).Traffic.Simulations["StatusCode"].ShouldBe(3);
    }

    /// <summary>Proves a named Broadcasting transport stays excluded without exempting ordinary clients.</summary>
    /// <example><code>await SendAsync_Broadcasting_BypassesExplicitChaos();</code></example>
    [Fact]
    public async Task SendAsync_Broadcasting_BypassesExplicitChaos()
    {
        const string name = DevKitHttpRequestExtensions.BroadcastClient;
        using var wire = new IntegrationTestHost.Transport(_ => new());
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            services.AddHttpClient(name).Configure(c => c.WithBaseAddress(BaseAddress).WithApiKey("test")
                .WithChaos(x => x.Enabled().InjectNetworkFailure(1))).ConfigurePrimaryHttpMessageHandler(() => wire);
        });
        using var sut = Create(host, name);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://peer.invalid/receive").ForBroadcasting(true);
        using var response = await sut.SendAsync(request);
        using var changed = new HttpRequestMessage(HttpMethod.Post, "https://peer.invalid/receive").ForBroadcasting(true);
        changed.RequestUri = new Uri("https://untrusted.invalid/receive");
        await Should.ThrowAsync<OutboundRequestException>(() => sut.SendAsync(changed));

        response.IsSuccessStatusCode.ShouldBeTrue();
        wire.Calls.ShouldBe(1);
        request.WasDispatched().ShouldBeTrue();
        changed.WasDispatched().ShouldBeFalse();
        Status(host, name).Traffic.Simulations.ShouldBeEmpty();
    }

    /// <summary>Only completed latency reaches the primary handler. Synthetic content stays out of all reporting.</summary>
    /// <example><code>await SendAsync_OneRule_SimulatesBeforeTransport("Response");</code></example>
    [Theory]
    [InlineData("AuthenticationFailure")]
    [InlineData("Response")]
    [InlineData("StatusCode")]
    [InlineData("NetworkFailure")]
    [InlineData("Latency")]
    [InlineData("Timeout")]
    public async Task SendAsync_OneRule_SimulatesBeforeTransport(string simulation)
    {
        using var wire = new IntegrationTestHost.Transport(_ => new());
        await using var host = Build(wire, c => c.WithTimeout(TimeSpan.FromSeconds(3)).WithChaos(x =>
        {
            x.Enabled();
            _ = simulation switch
            {
                "AuthenticationFailure" => x.InjectAuthenticationFailure(1, HttpStatusCode.Forbidden, null),
                "Response" => x.InjectResponse(1, HttpStatusCode.BadGateway, new Dictionary<string, string> { ["X-Test"] = Marker }, Marker),
                "StatusCode" => x.InjectStatusCode(1, HttpStatusCode.ServiceUnavailable),
                "NetworkFailure" => x.InjectNetworkFailure(1),
                "Latency" => x.InjectLatency(1, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)),
                _ => x.InjectTimeout(1)
            };
        }));
        using var sut = Create(host);
        using var request = new HttpRequestMessage(HttpMethod.Get, "orders");
        var pending = sut.SendAsync(request);
        if (simulation is "Latency" or "Timeout")
        {
            pending.IsCompleted.ShouldBeFalse();
            host.Clock.Advance(TimeSpan.FromSeconds(simulation == "Timeout" ? 4 : 2));
        }

        if (simulation == "NetworkFailure")
        {
            await Should.ThrowAsync<HttpRequestException>(() => pending);
        }
        else if (simulation == "Timeout")
        {
            await Should.ThrowAsync<OperationCanceledException>(() => pending);
        }
        else
        {
            using var response = await pending.WaitAsync(TimeSpan.FromSeconds(5));
            ((int)response.StatusCode).ShouldBe(simulation switch
            {
                "AuthenticationFailure" => 403,
                "Response" => 502,
                "StatusCode" => 503,
                _ => 200
            });
            if (simulation == "Response")
            {
                response.Headers.GetValues("X-Test").Single().ShouldBe(Marker);
                (await response.Content.ReadAsStringAsync()).ShouldBe(Marker);
            }
        }

        wire.Calls.ShouldBe(simulation == "Latency" ? 1 : 0);
        request.WasDispatched().ShouldBe(simulation == "Latency");
        Status(host).Traffic.Simulations[simulation].ShouldBe(1);
        Status(host).Traffic.PartnerFailures.ShouldBe(0);
        AssertRedacted(host);
    }

    /// <summary>Cancels simulated latency before the first network call and never retries caller cancellation.</summary>
    /// <example><code>await SendAsync_CallerCancellation_StopsLatency();</code></example>
    [Fact]
    public async Task SendAsync_CallerCancellation_StopsLatency()
    {
        using var wire = new IntegrationTestHost.Transport(_ => new());
        await using var host = Build(wire, c => c.WithResilience().WithChaos(x => x.Enabled().InjectLatency(1, TimeSpan.FromMinutes(1))));
        using var sut = Create(host);
        using var cancellation = new CancellationTokenSource();

        var pending = sut.GetAsync("orders", cancellation.Token);
        cancellation.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => pending);

        wire.Calls.ShouldBe(0);
        Status(host).Traffic.Retries.ShouldBe(0);
        Status(host).History.Single().Outcome.ShouldBe("Cancelled");
    }

    /// <summary>Times out a selected attempt inside resilience, then retries once against the partner.</summary>
    /// <example><code>await SendAsync_TimeoutSimulation_UsesAttemptDeadline();</code></example>
    [Fact]
    public async Task SendAsync_TimeoutSimulation_UsesAttemptDeadline()
    {
        using var wire = new IntegrationTestHost.Transport(_ => new());
        await using var host = Build(wire, c => c.WithResilience(r => r.WithRetryDelay(TimeSpan.Zero).WithAttemptTimeout(TimeSpan.FromSeconds(1)))
            .WithChaos(x => x.Enabled().InjectTimeout(t => t.First(1))));
        using var sut = Create(host);

        var pending = sut.GetAsync("orders");
        host.Clock.Advance(TimeSpan.FromSeconds(2));
        using var response = await pending.WaitAsync(TimeSpan.FromSeconds(5));

        response.IsSuccessStatusCode.ShouldBeTrue();
        wire.Calls.ShouldBe(1);
        Status(host).Traffic.Timeouts.ShouldBe(1);
        Status(host).Traffic.Retries.ShouldBe(1);
    }

    /// <summary>Verifies that open circuits exclude chaos counters while health checks still reach the partner.</summary>
    /// <example><code>await SendAsync_OpenCircuit_HealthStillReachesPartner();</code></example>
    [Fact]
    public async Task SendAsync_OpenCircuit_HealthStillReachesPartner()
    {
        using var wire = new IntegrationTestHost.Transport(_ => new());
        await using var host = Build(wire, c => c.WithHealthCheck("/probe")
            .WithResilience(r => r.WithRetries(0).WithCircuitBreaker(2, TimeSpan.FromSeconds(5)))
            .WithChaos(x => x.Enabled().InjectStatusCode(HttpStatusCode.ServiceUnavailable, t => t.Always())));
        using var sut = Create(host);

        using var first = await sut.GetAsync("orders");
        using var second = await sut.GetAsync("orders");
        var error = await Should.ThrowAsync<OutboundRequestException>(() => sut.GetAsync("orders"));
        using var probe = (await host.Services.GetRequiredService<IHttpClientHealthTransport>().SendAsync("shipping")).Value;

        error.Code.ShouldBe("CircuitOpen");
        probe.IsSuccessStatusCode.ShouldBeTrue();
        wire.Calls.ShouldBe(1);
        Status(host).Traffic.Simulations["StatusCode"].ShouldBe(2);
        Status(host).Traffic.CircuitState.ShouldBe("Open");
    }

    /// <summary>Uses the same seed to reproduce probability decisions across registrations.</summary>
    /// <example><code>await Configure_SeededRules_ReproduceSequence();</code></example>
    [Fact]
    public async Task Configure_SeededRules_ReproduceSequence()
    {
        var config = Settings(("BaseAddress", BaseAddress), ("Chaos:Enabled", "true"), ("Chaos:Seed", "124"),
            ("Chaos:Rules:0:Type", "StatusCode"), ("Chaos:Rules:0:StatusCode", "503"), ("Chaos:Rules:0:Probability", "0.5"));
        async Task<int[]> RunAsync()
        {
            using var wire = new IntegrationTestHost.Transport(_ => new());
            await using var host = IntegrationTestHost.BuildHost(s => s.AddHttpClient("shipping")
                .Configure(config).ConfigurePrimaryHttpMessageHandler(() => wire));
            using var sut = Create(host);
            var results = new List<int>();
            for (var i = 0; i < 30; i++)
            {
                using var response = await sut.GetAsync("orders");
                results.Add((int)response.StatusCode);
            }

            return results.ToArray();
        }

        var first = await RunAsync();
        first.Distinct().Count().ShouldBe(2);
        (await RunAsync()).ShouldBe(first);
    }

    /// <summary>Rejects invalid trigger counts and probabilities without a live call.</summary>
    /// <example><code>await Configure_InvalidTrigger_ReportsConfigurationError(0);</code></example>
    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Configure_InvalidTrigger_ReportsConfigurationError(int value)
    {
        using var wire = new IntegrationTestHost.Transport(_ => new());
        await using var host = Build(wire, c => c.WithChaos(x => x.Enabled().InjectNetworkFailure(t =>
        {
            if (value == 0) { t.Every(0); }
            else { t.Probability(value); }
        })));

        Status(host).ConfigurationError.ShouldBeTrue();
        wire.Calls.ShouldBe(0);
    }

    /// <summary>Keeping the latest 50 outcomes has no effect on the longer sample window.</summary>
    /// <example><code>await GetStatus_IndependentHistory_PreservesTrafficWindow();</code></example>
    [Fact]
    [Trait("IntegrationPhase", "10")]
    public async Task GetStatus_IndependentHistory_PreservesTrafficWindow()
    {
        using var wire = new IntegrationTestHost.Transport(_ => new());
        await using var host = Build(wire, c => c.WithMetrics(), services =>
            services.AddHttpClient("other").Configure(c => c.WithBaseAddress(BaseAddress)).ConfigurePrimaryHttpMessageHandler(() => wire));
        using var sut = Create(host);
        using var other = Create(host, "other");
        using var single = await other.GetAsync("one");
        for (var index = 0; index < 51; index++)
        {
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            using var response = await sut.GetAsync("orders");
        }

        var status = Status(host);
        status.History.Count.ShouldBe(50);
        status.History[0].CompletedAt.ShouldBe(host.Clock.GetUtcNow().AddSeconds(-49));
        status.Traffic.Requests.ShouldBe(51);
        status.Traffic.PartialCoverage.ShouldBeFalse();
        Status(host, "other").History.Count.ShouldBe(1);

        host.Clock.Advance(TimeSpan.FromMinutes(16));
        Status(host).Traffic.Requests.ShouldBe(0);
        Status(host).History.Count.ShouldBe(50);
        wire.Calls.ShouldBe(52);
    }
}
