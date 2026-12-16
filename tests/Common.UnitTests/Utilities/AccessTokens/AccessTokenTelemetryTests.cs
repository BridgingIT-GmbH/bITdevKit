// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common.UnitTests.Utilities;

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>Observes the real DevKit meter and captured structured events for shared attempts.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~AccessTokenTelemetryTests</code></example>
[Trait("IntegrationPhase", "10")]
[Collection(ProcessWideStateTestCollection.Name)]
public sealed class AccessTokenTelemetryTests
{
    /// <summary>Counts ten callers but only one acquisition, one duration and a matched pair of structured log events.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GetAsync_SharedAttempt_RecordsOnlySafeBoundedTelemetry</code></example>
    [Fact]
    public async Task GetAsync_SharedAttempt_RecordsOnlySafeBoundedTelemetry()
    {
        const string Purpose = "shipping-internal-registration";
        const string Marker = "synthetic-credential-marker";
        var completion = new TaskCompletionSource<Result<AccessToken>>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            services.AddSingleton<IMetricsService, MetricsService>();
            services.AddAccessTokens(tokens => tokens.WithMetrics().Add(Purpose, token =>
                token.WithScopes("shipping.read").FromFactory((_, _) => completion.Task)));
        });
        using var recorder = new MetricsRecorder();
        var sut = host.Services.GetRequiredService<IAccessTokenProvider>();
        var requests = Enumerable.Range(1, 10).Select(_ => sut.GetAsync(Purpose)).ToArray();
        completion.SetResult(new AccessToken(Marker, host.Clock.GetUtcNow().AddHours(1)));
        (await Task.WhenAll(requests)).All(r => r.IsSuccess).ShouldBeTrue();

        recorder.CounterSum("bdk_access_tokens_requests").ShouldBe(10);
        recorder.CounterSum("bdk_access_tokens_acquisitions").ShouldBe(1);
        recorder.HistogramCount("bdk_access_tokens_acquisition_duration").ShouldBe(1);
        recorder.Unit("bdk_access_tokens_acquisition_duration").ShouldBe("ms");
        var tags = recorder.LastTags("bdk_access_tokens_acquisitions");
        tags["source"].ShouldBe("Factory");
        tags["operation"].ShouldBe("acquire");
        tags["trigger"].ShouldBe("demand");
        tags["outcome"].ShouldBe("success");
        tags.Values.ShouldNotContain(Purpose);
        tags.Values.ShouldNotContain("shipping.read");

        await sut.GetAsync(Purpose);
        var attempts = host.Events.Where(item => item.Level == LogLevel.Information)
            .SelectMany(item => item.Fields).Where(pair => pair.Key == "AttemptId").Select(pair => pair.Value).ToArray();
        attempts.Length.ShouldBe(2);
        attempts.Distinct().Count().ShouldBe(1);
        host.Events.Count(item => item.Level == LogLevel.Debug && item.Text.Contains("joined")).ShouldBe(9);
        host.Events.Any(item => item.Text.Contains(Marker) || JsonSerializer.Serialize(item.Fields).Contains(Marker)).ShouldBeFalse();
    }

    /// <summary>Verifies one recovery, bounded history and safe diagnostics after a throwing provider.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~RenewAsync_ProviderFailureThenRecovery_RedactsAndBoundsHistory</code></example>
    [Fact]
    public async Task RenewAsync_ProviderFailureThenRecovery_RedactsAndBoundsHistory()
    {
        var calls = 0;
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            services.AddSingleton<IMetricsService, MetricsService>();
            services.AddAccessTokens(tokens => tokens.WithMetrics().Add("orders", token => token
                .WithLifetime(TimeSpan.FromMinutes(10)).FromFactory((_, _) => ++calls == 1
                    ? throw new InvalidOperationException("issuer-secret-marker")
                    : Task.FromResult(Result<AccessToken>.Success(new AccessToken($"response-marker-{calls}"))))));
        });
        using var recorder = new MetricsRecorder();
        var sut = host.Services.GetRequiredService<AccessTokenProvider>();
        (await sut.GetAsync("orders")).IsFailure.ShouldBeTrue();
        for (var index = 0; index < 70; index++)
        {
            (await sut.RenewAsync("orders")).IsSuccess.ShouldBeTrue();
        }

        var status = sut.GetStatus("orders").Value;
        status.History.Count.ShouldBe(64);
        status.LastFailure.ShouldBeNull();
        recorder.CounterSum("bdk_access_tokens_recoveries").ShouldBe(1);
        recorder.CounterSum("bdk_access_tokens_acquisitions").ShouldBe(71);
        recorder.HistogramCount("bdk_access_tokens_acquisition_duration").ShouldBe(71);
        host.Events.Count(e => e.Level == LogLevel.Error).ShouldBe(1);
        host.Events.Count(e => e.Text.Contains("Recovered")).ShouldBe(1);
        JsonSerializer.Serialize(status).ShouldNotContain("marker");
        host.Events.Any(e => e.Text.Contains("marker") || JsonSerializer.Serialize(e.Fields).Contains("marker")).ShouldBeFalse();
    }
}
