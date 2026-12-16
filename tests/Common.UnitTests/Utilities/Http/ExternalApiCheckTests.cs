// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities;

using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

/// <summary>Exercises the external endpoint through its named pipeline and checks passive readiness separately.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ExternalApiCheckTests</code></example>
[Trait("IntegrationPhase", "08")]
public sealed class ExternalApiCheckTests
{
    /// <summary>Rejects absent, disabled and untrusted endpoints before contacting the partner.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~TestAsync_Ineligible</code></example>
    [Theory]
    [InlineData("  ", true, "NotConfigured")]
    [InlineData("/health", false, "Disabled")]
    [InlineData("https://other.invalid/check", true, "DestinationDenied")]
    public async Task TestAsync_IneligibleEndpoint_SendsNothing(string endpoint, bool enabled, string expected)
    {
        using var wire = new IntegrationTestHost.Transport(_ => new HttpResponseMessage());
        await using var host = Build(wire, c => c.WithHealthCheck(endpoint, h => h.Enabled(enabled)));
        var sut = host.Services.GetRequiredService<IExternalApiCheck>();

        var result = await sut.TestAsync("shipping");
        result.Errors.Single().ShouldBeOfType<IntegrationError>().Code.ShouldBe(expected);
        wire.Calls.ShouldBe(0);
    }

    /// <summary>Uses the configured path and authentication with no ordinary retries and no traffic from passive reads.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~TestAsync_Authentication</code></example>
    [Theory]
    [InlineData(false, "sample")]
    [InlineData(true, null)]
    public async Task TestAsync_Authentication_IsIsolatedAndPassive(bool anonymous, string expected)
    {
        string header = null;
        Uri destination = null;
        using var wire = new IntegrationTestHost.Transport(request =>
        {
            header = request.Headers.TryGetValues("X-Api-Key", out var values) ? values.Single() : null;
            destination = request.RequestUri;
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
        await using var host = Build(wire, c => c.WithApiKey("sample").WithResilience()
            .WithHealthCheck("/health", h => h.AllowAnonymous(anonymous).WithReadiness("Required")));
        var sut = host.Services.GetRequiredService<IExternalApiCheck>();
        sut.GetStatus("shipping").Value.State.ShouldBe("Not tested");
        var result = await sut.TestAsync("shipping");

        result.Value.State.ShouldBe("Unhealthy");
        header.ShouldBe(expected);
        destination.ShouldBe(new Uri("https://shipping.invalid/health"));
        sut.GetStatus("shipping").Value.ReadinessContribution.ShouldBeNull();
        var readiness = await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync();
        readiness.Status.ShouldBe(HealthStatus.Healthy);
        wire.Calls.ShouldBe(1);
    }

    /// <summary>Rejects an anonymous exception only for a check on a client that requires authentication.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~TestAsync_RequiredAuthentication</code></example>
    [Fact]
    public async Task TestAsync_RequiredAuthenticationAnonymousOverride_LeavesApiUsable()
    {
        using var wire = new IntegrationTestHost.Transport(_ => new HttpResponseMessage());
        await using var host = Build(wire, c => c.RequireAuthentication().WithApiKey("sample").WithHealthCheck("/health", h => h.AllowAnonymous()));
        var sut = host.Services.GetRequiredService<IExternalApiCheck>();
        (await sut.TestAsync("shipping")).IsFailure.ShouldBeTrue();
        wire.Calls.ShouldBe(0);
        using var client = host.Services.GetRequiredService<IHttpClientFactory>().CreateClient("shipping");
        using var response = await client.GetAsync("/orders");
        response.IsSuccessStatusCode.ShouldBeTrue();
        wire.Calls.ShouldBe(1);
    }

    /// <summary>Changes freshness and severity independently of the partner response and preserves outages through blocked reads.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~CheckHealth_Scheduled</code></example>
    [Theory]
    [InlineData("DiagnosticsOnly", HealthStatus.Healthy, HealthStatus.Healthy)]
    [InlineData("Optional", HealthStatus.Degraded, HealthStatus.Degraded)]
    [InlineData("Required", HealthStatus.Degraded, HealthStatus.Unhealthy)]
    public async Task CheckHealth_Scheduled_UsesOnlyLastObservation(string policy, HealthStatus pending, HealthStatus failed)
    {
        var time = new FakeTimeProvider();
        var transport = Transport(new HttpClientHealthOptions("/probe", Timeout: TimeSpan.FromSeconds(5),
            Interval: TimeSpan.FromMinutes(1), Readiness: policy));
        transport.SendAsync("shipping", Arg.Any<CancellationToken>()).Returns(
            Reply(HttpStatusCode.ServiceUnavailable),
            Result<HttpResponseMessage>.Failure(new IntegrationError("SecretsNotReady", "Blocked.")),
            Reply(HttpStatusCode.NoContent));
        var checks = new ExternalApiCheck(transport, time, Clients());
        var sut = new ExternalApiHealthCheck(transport, checks);
        async Task<HealthStatus> ReadAsync() => (await sut.CheckHealthAsync(new HealthCheckContext())).Status;

        (await ReadAsync()).ShouldBe(pending);
        var first = await checks.TestAsync("shipping");
        (await ReadAsync()).ShouldBe(failed);
        time.Advance(TimeSpan.FromMinutes(2));
        checks.GetStatus("shipping").Value.IsStale.ShouldBeTrue();
        (await checks.TestAsync("shipping")).IsFailure.ShouldBeTrue();
        var blocked = checks.GetStatus("shipping").Value;
        blocked.TestedAt.ShouldBe(first.Value.TestedAt);
        blocked.BlockedReason.ShouldBe("SecretsNotReady");
        (await ReadAsync()).ShouldBe(failed);
        var recovered = await checks.TestAsync("shipping");
        recovered.Value.BlockedReason.ShouldBeNull();
        recovered.Value.State.ShouldBe("Healthy");
        (await ReadAsync()).ShouldBe(HealthStatus.Healthy);
        time.Advance(TimeSpan.FromMinutes(2));
        (await ReadAsync()).ShouldBe(pending);
        await transport.Received(3).SendAsync("shipping", Arg.Any<CancellationToken>());
    }

    /// <summary>Validates only accepted statuses and distinguishes the exact latency boundary from a slow success.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~TestAsync_Status</code></example>
    [Theory]
    [InlineData(204, true, 0, "Unhealthy", 0)]
    [InlineData(200, false, 3, "Unhealthy", 1)]
    [InlineData(200, true, 2, "Healthy", 1)]
    [InlineData(200, true, 3, "Degraded", 1)]
    public async Task TestAsync_StatusAndLatency_RespectValidator(int status, bool healthy, int seconds, string state, int expected)
    {
        var clock = new FakeTimeProvider();
        var calls = 0;
        var transport = Transport(new HttpClientHealthOptions("/probe", Timeout: TimeSpan.FromSeconds(5), ExpectedStatusCodes: [200],
            LatencyWarning: TimeSpan.FromSeconds(2), Validator: (_, _) =>
            {
                calls++;
                clock.Advance(TimeSpan.FromSeconds(seconds));
                return Task.FromResult(healthy ? Result.Success() : Result.Failure("sentinel"));
            }));
        transport.SendAsync("shipping", Arg.Any<CancellationToken>()).Returns(Reply((HttpStatusCode)status));
        var sut = new ExternalApiCheck(transport, clock, Clients());
        (await sut.TestAsync("shipping")).Value.State.ShouldBe(state);
        calls.ShouldBe(expected);
        sut.GetStatus("shipping").Value.ToString().ShouldNotContain("sentinel");
    }

    /// <summary>Time-boxes a validator that ignores cancellation without changing a caller cancellation into a remote failure.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~TestAsync_Cancellation</code></example>
    [Fact]
    public async Task TestAsync_Cancellation_DistinguishesTimeout()
    {
        var clock = new FakeTimeProvider();
        var blocked = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = Transport(new HttpClientHealthOptions("/probe", Timeout: TimeSpan.FromSeconds(5), Validator: (_, _) => blocked.Task));
        transport.SendAsync("shipping", Arg.Any<CancellationToken>()).Returns(_ => Reply(HttpStatusCode.OK));
        var sut = new ExternalApiCheck(transport, clock, Clients());

        using var cancellation = new CancellationTokenSource();
        var cancelled = sut.TestAsync("shipping", cancellation.Token);
        cancellation.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => cancelled);
        sut.GetStatus("shipping").Value.TestedAt.ShouldBeNull();

        var pending = sut.TestAsync("shipping");
        clock.Advance(TimeSpan.FromSeconds(5));
        var timeout = (await pending.WaitAsync(TimeSpan.FromSeconds(5))).Value;
        timeout.State.ShouldBe("Unhealthy");
        timeout.FailureReason.ShouldBe("Timeout");
        blocked.SetResult(Result.Success());
    }

    /// <summary>Starts the real worker and verifies that it ignores disabled and manual checks on every iteration.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Worker_OnlyScheduled</code></example>
    [Fact]
    public async Task Worker_OnlyScheduled_ContactTheirEndpoint()
    {
        var clock = new FakeTimeProvider();
        var transport = Transport(new HttpClientHealthOptions("/probe", Timeout: TimeSpan.FromSeconds(5), Interval: TimeSpan.FromSeconds(1)));
        transport.Names.Returns(["shipping", "manual", "disabled"]);
        var checks = Substitute.For<IExternalApiCheck>();
        foreach (var name in transport.Names)
        {
            var status = new ExternalApiStatus(name, "Not tested", name != "disabled", name == "shipping", "DiagnosticsOnly");
            checks.GetStatus(name).Returns(Result<ExternalApiStatus>.Success(status));
        }

        var calls = 0;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        checks.TestAsync("shipping", Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (Interlocked.Increment(ref calls) == 2)
            {
                ready.TrySetResult();
            }

            return Result<ExternalApiStatus>.Success(new ExternalApiStatus("shipping", "Healthy", true, true, "DiagnosticsOnly"));
        });
        using var sut = new ExternalApiCheckWorker(clock, transport, checks);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await sut.StartAsync(deadline.Token);
        try
        {
            while (!ready.Task.IsCompleted)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                await Task.Delay(5, deadline.Token);
            }
        }
        finally
        {
            await sut.StopAsync(CancellationToken.None);
        }

        await checks.DidNotReceive().TestAsync("manual", Arg.Any<CancellationToken>());
        await checks.DidNotReceive().TestAsync("disabled", Arg.Any<CancellationToken>());
    }

    private static IntegrationTestHost Build(HttpMessageHandler handler, Action<HttpClientConfigurationBuilder> configure) =>
        IntegrationTestHost.BuildHost(services =>
        {
            services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
            services.AddHttpClient("shipping").ConfigurePrimaryHttpMessageHandler(() => handler)
                .Configure(c =>
                {
                    c.WithBaseAddress("https://shipping.invalid");
                    configure(c);
                });
        });

    private static IHttpClientHealthTransport Transport(HttpClientHealthOptions options)
    {
        var transport = Substitute.For<IHttpClientHealthTransport>();
        transport.Names.Returns(["shipping"]);
        transport.GetOptions("shipping").Returns(Result<HttpClientHealthOptions>.Success(options));
        return transport;
    }

    private static IHttpClientStatusProvider Clients()
    {
        var clients = Substitute.For<IHttpClientStatusProvider>();
        clients.GetStatus("shipping").Returns(Result<HttpClientStatus>.Success(new HttpClientStatus(
            "shipping", "https://shipping.invalid", TimeSpan.FromSeconds(30), false, false, false, "Anonymous", false,
            null, null, [], [], false, false, false, false, false, [], null, [])));
        return clients;
    }

    private static Result<HttpResponseMessage> Reply(HttpStatusCode code) =>
        Result<HttpResponseMessage>.Success(new HttpResponseMessage(code));
}
