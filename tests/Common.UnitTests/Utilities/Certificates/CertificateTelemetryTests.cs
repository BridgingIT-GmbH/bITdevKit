// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities;

using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static CertificateFixture;

/// <summary>Observes the actual DevKit meter and structured logs across acquisition and recovery.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~CertificateTelemetryTests</code></example>
[Trait("IntegrationPhase", "10")]
[Collection(ProcessWideStateTestCollection.Name)]
public sealed class CertificateTelemetryTests
{
    /// <summary>Checks separate cardinalities for attempts, leases, callers, rotations and recoveries.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Attempts_AreCounted</code></example>
    [Fact]
    public async Task Attempts_AreCountedOnceAndNeverExposeInputs()
    {
        // Arrange
        const string Name = "synthetic-purpose";
        const string Marker = "synthetic-secret";
        var first = new IntegrationTestHost.PendingSource<Result<X509Certificate2>>();
        using var original = Create();
        var candidate = original;
        var failing = false;
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            services.AddSingleton<IMetricsService, MetricsService>();
            services.AddCertificates(c => c.WithMetrics().Add(Name, b => b.FromFactory((_, ct) =>
            {
                if (failing) { throw new IOException(Marker); }

                return first.Calls == 0 ? first.ReadAsync(ct) : Task.FromResult(Result<X509Certificate2>.Success(candidate));
            }).WithOwnership(CertificateOwnership.Borrowed)));
        });
        using var meter = new MetricsRecorder();
        host.Clock.SetUtcNow(Now);
        var sut = host.Services.GetRequiredService<CertificateProvider>();

        // Act
        var waiting = Enumerable.Range(0, 10).Select(_ => sut.GetRequiredAsync(Name)).ToArray();
        await Eventually(() => first.Calls == 1);
        host.Clock.Advance(TimeSpan.FromMilliseconds(125));
        first.Release(Result<X509Certificate2>.Success(original));
        var leases = await Task.WhenAll(waiting);

        // Assert
        meter.CounterSum("bdk_certificates_loads").ShouldBe(1);
        meter.DoubleHistogramValues("bdk_certificates_load_duration").Single().ShouldBe(125);
        meter.Unit("bdk_certificates_load_duration").ShouldBe("ms");
        meter.CounterSum("bdk_certificates_acquisitions").ShouldBe(10);
        meter.CounterSum("bdk_certificates_leases_current").ShouldBe(10);
        var tags = meter.LastTags("bdk_certificates_loads");
        tags["source"].ShouldBe("Factory");
        tags["operation"].ShouldBe("load");
        tags.Values.ShouldNotContain(Name);
        tags.Values.ShouldNotContain(original.Thumbprint);
        failing = true;
        (await sut.ReloadAsync(Name)).IsFailure.ShouldBeTrue();
        (await sut.ReloadAsync(Name)).IsFailure.ShouldBeTrue();
        host.Observe();
        Gauge("failed").ShouldBe(1);
        Gauge("registered").ShouldBe(1);
        Gauge("missing").ShouldBe(0);
        failing = false;
        (await sut.RetryAsync(Name)).IsSuccess.ShouldBeTrue();
        (await sut.ReloadAsync(Name)).IsSuccess.ShouldBeTrue();
        meter.CounterSum("bdk_certificates_reload_recoveries").ShouldBe(1);
        meter.CounterSum("bdk_certificates_rotations").ShouldBe(0);
        host.Observe();
        Gauge("failed").ShouldBe(0);
        host.Clock.Advance(TimeSpan.FromDays(31));
        sut.CheckDates();
        sut.CheckDates();
        host.Observe();
        Gauge("expiring").ShouldBe(1);
        host.Clock.Advance(TimeSpan.FromDays(23));
        sut.CheckDates();
        host.Observe();
        Gauge("expiring").ShouldBe(0);
        Gauge("critical").ShouldBe(1);
        host.Clock.Advance(TimeSpan.FromDays(6));
        sut.CheckDates();
        host.Observe();
        Gauge("critical").ShouldBe(0);
        Gauge("expired").ShouldBe(1);
        host.Events.Count(item => item.Level == LogLevel.Warning && item.Text.Contains("ExpiringSoon")).ShouldBe(1);
        host.Events.Count(item => item.Level == LogLevel.Error && item.Text.Contains("Expired")).ShouldBe(1);
        host.Events.Any(item => item.Text.Contains(Marker) || JsonSerializer.Serialize(item.Fields).Contains(Marker)).ShouldBeFalse();
        using var replacement = Create(to: Now.AddDays(130));
        candidate = replacement;
        (await sut.ReloadAsync(Name)).IsSuccess.ShouldBeTrue();
        meter.CounterSum("bdk_certificates_rotations").ShouldBe(1);
        meter.CounterSum("bdk_certificates_leases_current").ShouldBe(10);
        foreach (var lease in leases) { lease.Dispose(); }

        meter.CounterSum("bdk_certificates_leases_current").ShouldBe(0);
        host.Observe();
        Gauge("expired").ShouldBe(0);

        double Gauge(string suffix) => host.Measurements.Last(x => x.Name == "bdk_certificates_" + suffix).Value;
    }

    /// <summary>Checks two cancelled waits and a successful background completion without any lease.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Cancellation_Records</code></example>
    [Fact]
    public async Task Cancellation_RecordsEachWaitWithoutFailingTheAttempt()
    {
        // Arrange
        var blocked = new IntegrationTestHost.PendingSource<Result<X509Certificate2>>();
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            services.AddSingleton<IMetricsService, MetricsService>();
            services.AddCertificates(c => c.WithMetrics().Add("partner", b => b.FromFactory((_, ct) => blocked.ReadAsync(ct))));
        });
        using var meter = new MetricsRecorder();
        host.Clock.SetUtcNow(Now);
        var sut = host.Services.GetRequiredService<CertificateProvider>();
        using var cancel = new CancellationTokenSource();

        // Act
        var a = sut.GetAsync("partner", cancel.Token);
        var b = sut.GetAsync("partner", cancel.Token);
        await Eventually(() => blocked.Calls == 1);
        cancel.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => a);
        await Should.ThrowAsync<OperationCanceledException>(() => b);
        blocked.Release(Result<X509Certificate2>.Success(Create()));
        await Eventually(() => meter.CounterSum("bdk_certificates_loads") == 1);

        // Assert
        meter.CounterSum("bdk_certificates_acquisitions").ShouldBe(2);
        meter.LastTags("bdk_certificates_acquisitions")["outcome"].ShouldBe("cancelled");
        meter.CounterSum("bdk_certificates_leases_current").ShouldBe(0);
        sut.GetStatus("partner").Value.IsAvailable.ShouldBeTrue();
    }
}
