// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities;

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Checks that observations count source attempts separately from requests sharing an attempt.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~TelemetryTests</code></example>
[Collection(ProcessWideStateTestCollection.Name)]
[Trait("IntegrationPhase", "10")]
public sealed class TelemetryTests
{
    /// <summary>Records ten callers, one attempt, paired structured logs, a failed renewal and one recovery.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~SharedAcquisition_</code></example>
    [Fact]
    public async Task SharedAcquisition_ReportsEachCallerAndOneRecovery()
    {
        var pending = new IntegrationTestHost.PendingSource<Result<AccessToken>>();
        var attempts = 0;
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            services.AddSingleton<IMetricsService, MetricsService>();
            services.AddAccessTokens(tokens => tokens.WithMetrics().Add("shipping", token =>
                token.FromFactory((_, ct) => Interlocked.Increment(ref attempts) switch
                {
                    1 => pending.ReadAsync(ct),
                    2 => Task.FromResult(Result<AccessToken>.Failure("sentinel-body")),
                    _ => Task.FromResult(Result<AccessToken>.Success(new AccessToken("sentinel-new", DateTimeOffset.UtcNow.AddHours(2))))
                })));
        });

        var sut = host.Services.GetRequiredService<IAccessTokenProvider>();
        var requests = Enumerable.Range(0, 10).Select(_ => sut.GetAsync("shipping")).ToArray();
        pending.Release(Result<AccessToken>.Success(new AccessToken("sentinel-token", host.Clock.GetUtcNow().AddHours(1))));
        var results = await Task.WhenAll(requests);

        results.All(r => r.IsSuccess).ShouldBeTrue();
        attempts.ShouldBe(1);
        host.Measurements.Count(m => m.Name == "bdk_access_tokens_requests").ShouldBe(10);
        host.Measurements.Count(m => m.Name == "bdk_access_tokens_acquisitions").ShouldBe(1);
        host.Measurements.Count(m => m.Name == "bdk_access_tokens_acquisition_duration").ShouldBe(1);
        var started = host.Events.Single(e => e.Text.Contains("[AccessTokens] Started"));
        var completed = host.Events.Single(e => e.Text.Contains("[AccessTokens] Completed"));
        started.Fields.Single(f => f.Key == "AttemptId").Value.ShouldBe(completed.Fields.Single(f => f.Key == "AttemptId").Value);

        (await sut.RenewAsync("shipping")).IsFailure.ShouldBeTrue();
        host.Clock.Advance(TimeSpan.FromMinutes(5));
        (await sut.RenewAsync("shipping")).IsSuccess.ShouldBeTrue();
        host.Measurements.Count(m => m.Name == "bdk_access_tokens_recoveries").ShouldBe(1);
        host.Events.ShouldNotContain(e => e.Text.Contains("sentinel") || e.Fields.Any(f => (f.Value ?? "").ToString().Contains("sentinel")));
    }

    /// <summary>Verifies failure and lease state after replacing a failed load with a usable certificate.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Retry_ValidCertificate</code></example>
    [Fact]
    public async Task Retry_ValidCertificate_ClearsFailureGaugeAndBalancesLeases()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=shipping", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(90));
        var attempts = 0;
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            services.AddSingleton<IMetricsService, MetricsService>();
            services.AddCertificates(certificates => certificates.WithMetrics().Add("shipping", c =>
                c.OnDemand().FromFactory((_, _) => Task.FromResult(Interlocked.Increment(ref attempts) == 1
                    ? Result<X509Certificate2>.Failure("sentinel")
                    : Result<X509Certificate2>.Success(certificate)))));
        });

        var sut = host.Services.GetRequiredService<ICertificateProvider>();
        (await sut.GetAsync("shipping")).IsFailure.ShouldBeTrue();
        host.Observe();
        host.Measurements.Last(m => m.Name == "bdk_certificates_failed").Value.ShouldBe(1);
        (await host.Services.GetRequiredService<ICertificateOperations>().RetryAsync("shipping")).IsSuccess.ShouldBeTrue();
        host.Observe();
        host.Measurements.Last(m => m.Name == "bdk_certificates_failed").Value.ShouldBe(0);
        // A successful first load clears the gauge. Only a previously active certificate can recover from a failed reload.
        host.Measurements.Count(m => m.Name == "bdk_certificates_reload_recoveries").ShouldBe(0);
        var lease = (await sut.GetAsync("shipping")).Value;
        host.Measurements.Where(m => m.Name == "bdk_certificates_leases_current").Sum(m => m.Value).ShouldBe(1);
        lease.Dispose();
        lease.Dispose();
        host.Measurements.Where(m => m.Name == "bdk_certificates_leases_current").Sum(m => m.Value).ShouldBe(0);
    }
}
