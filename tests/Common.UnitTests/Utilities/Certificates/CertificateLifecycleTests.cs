// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities;

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using static CertificateFixture;

/// <summary>Checks host scheduling, controlled deadlines and independent readiness contributions.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~CertificateLifecycleTests</code></example>
[Trait("IntegrationPhase", "03")]
public sealed class CertificateLifecycleTests
{
    /// <summary>Ensures probes never start a lazy load or override a more severe state.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Startup_</code></example>
    [Theory]
    [InlineData(true, HealthStatus.Unhealthy)]
    [InlineData(false, HealthStatus.Degraded)]
    public async Task Startup_AwaitsOnlyInitialChecksAndKeepsLazyNamesNeutral(bool required, HealthStatus expected)
    {
        // Arrange
        var clock = Clock();
        var blocked = new IntegrationTestHost.PendingSource<Result<X509Certificate2>>();
        var ready = false;
        var services = new ServiceCollection().AddSingleton<TimeProvider>(clock);
        services.AddCertificates(c => c.WithHealthChecks()
            .Add("first", b =>
            {
                b.FromFactory((_, _) => Task.FromResult(Result<X509Certificate2>.Success(ready ? Create() : null)));
                if (!required) { b.Optional(); }
            })
            .Add("background", b => b.FromFactory((_, _) => Task.FromResult(Result<X509Certificate2>.Success(Create()))).InBackground())
            .Add("lazy", b => b.OnDemand().FromFactory((_, token) => blocked.ReadAsync(token))));
        services.AddCertificates(c => c.WithHealthChecks());
        await using var container = services.BuildServiceProvider();
        var sut = container.GetRequiredService<CertificateProvider>();
        var check = container.GetRequiredService<HealthCheckService>();
        var startup = container.GetServices<IHostedService>().OfType<CertificateLoadingService>().Single();
        var worker = container.GetServices<IHostedService>().OfType<CertificateReloadWorker>().Single();

        // Act
        await startup.StartingAsync(CancellationToken.None);
        var report = await check.CheckHealthAsync();
        report.Entries.Single().Key.ShouldBe("Certificates");
        report.Status.ShouldBe(expected);
        report.Entries["Certificates"].Data["unused"].ShouldBe(1);
        report.Entries["Certificates"].Data["pending"].ShouldBe(1);
        sut.GetStatus("lazy").Value.Health.ShouldBeNull();
        blocked.Calls.ShouldBe(0);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await Eventually(() => sut.GetStatus("background").Value.IsAvailable);
            var pending = sut.LoadAsync("lazy");
            await Eventually(() => blocked.Calls == 1);
            (await check.CheckHealthAsync()).Status.ShouldBe(expected);
            ready = true;
            clock.Advance(TimeSpan.FromSeconds(5));
            await Eventually(() => sut.GetStatus("first").Value.IsAvailable);
            (await check.CheckHealthAsync()).Status.ShouldBe(HealthStatus.Degraded);
            blocked.Release(Result<X509Certificate2>.Success(Create()));
            (await pending).IsSuccess.ShouldBeTrue();

            // Assert
            (await check.CheckHealthAsync()).Status.ShouldBe(HealthStatus.Healthy);
            sut.GetStatus("lazy").Value.Acquisitions.ShouldBe(0);
            sut.GetStatus("first").Value.NextCheckAt.ShouldBeNull();
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>Checks exact boundaries on cache hits, with no polling or source fetch for dates.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Dates_</code></example>
    [Fact]
    public async Task Dates_TransitionsApplyAtTheExactUtcBoundary()
    {
        // Arrange
        using var certificate = Create(to: Now.AddDays(31));
        var clock = Clock();
        var services = new ServiceCollection().AddSingleton<TimeProvider>(clock);
        services.AddCertificates(c => c.Add("partner", b => b.FromCertificate(certificate).DisableAutoReload()));
        await using var container = services.BuildServiceProvider();
        var sut = container.GetRequiredService<CertificateProvider>();
        using var original = await sut.GetRequiredAsync("partner");

        // Act & Assert
        foreach (var (elapsed, validity, health) in new[]
        {
            (1, CertificateValidity.ExpiringSoon, HealthStatus.Healthy),
            (24, CertificateValidity.Critical, HealthStatus.Degraded),
            (31, CertificateValidity.Expired, HealthStatus.Unhealthy)
        })
        {
            clock.SetUtcNow(Now.AddDays(elapsed).AddTicks(-1));
            using var before = await sut.GetRequiredAsync("partner");
            sut.GetStatus("partner").Value.Validity.ShouldNotBe(validity);
            clock.Advance(TimeSpan.FromTicks(1));
            var current = await sut.GetAsync("partner");
            current.IsSuccess.ShouldBe(validity != CertificateValidity.Expired);
            current.Value?.Dispose();
            var state = sut.GetStatus("partner").Value;
            state.Validity.ShouldBe(validity);
            state.Health.ShouldBe(health);
            state.History.ShouldBeEmpty();
        }

        original.Certificate.HasPrivateKey.ShouldBeTrue();
    }

    /// <summary>Checks independent constraints, rejection of general access and explicit old-key decryption.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Historical_</code></example>
    [Fact]
    public async Task Historical_ExpiredMaterialOnlyDecrypts()
    {
        // Arrange
        using var expired = Create(to: Now);
        using var future = Create(from: Now.AddMinutes(1));
        var services = new ServiceCollection().AddSingleton<TimeProvider>(Clock());
        services.AddCertificates(c => c.Add("archive", b => b.FromCertificate(expired).ForHistoricalDecryption())
            .Add("conflict", b => b.FromCertificate(expired).ForHistoricalDecryption().ForSigning())
            .Add("other", b => b.FromCertificate(future).RequireThumbprint("unexpected").RequireSubject("CN=other")
                .RequireIssuer("CN=other").Validate(_ => Result.Failure(new Error("synthetic-value")))));
        await using var container = services.BuildServiceProvider();
        var sut = container.GetRequiredService<CertificateProvider>();

        // Act
        var ordinary = await sut.GetAsync("archive");
        using var archived = (await sut.GetForDecryptionAsync("archive")).ThrowIfFailed().Value;
        var conflict = await sut.GetForDecryptionAsync("conflict");
        var other = await sut.GetAsync("other");

        // Assert
        Code(ordinary).ShouldBe("CertificateUsageDenied");
        archived.Thumbprint.ShouldBe(expired.Thumbprint);
        Code(conflict).ShouldBe("ConflictingHistoricalUse");
        Code(other).ShouldBe("CertificateValidationFailed");
        sut.GetStatus("other").Value.ValidationFailures.ShouldBe(["NotYetValid", "SubjectMismatch", "IssuerMismatch", "ThumbprintMismatch", "CustomRule1"]);
        JsonSerializer.Serialize(sut.GetAll().Value).ShouldNotContain("synthetic-value");
    }

    /// <summary>Verifies replacement failures, backoff caps, strict policy, recovery and bounded per-name history.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ReloadFailures_</code></example>
    [Theory]
    [InlineData(false, HealthStatus.Degraded)]
    [InlineData(true, HealthStatus.Unhealthy)]
    public async Task ReloadFailures_PreserveHistoryWithoutRotatingOnRecovery(bool strict, HealthStatus expected)
    {
        // Arrange
        var clock = Clock();
        using var certificate = Create();
        var failure = false;
        var services = new ServiceCollection().AddSingleton<TimeProvider>(clock);
        services.AddCertificates(c => c.Add("partner", b => b.FromFactory((_, _) => failure
            ? throw new IOException("synthetic-source-failure")
            : Task.FromResult(Result<X509Certificate2>.Success(certificate)))
                .WithOwnership(CertificateOwnership.Borrowed).FailOnReloadError(strict))
            .Add("unused", b => b.FromCertificate(certificate).OnDemand()));
        await using var container = services.BuildServiceProvider();
        var sut = container.GetRequiredService<CertificateProvider>();
        using var original = await sut.GetRequiredAsync("partner");
        failure = true;

        // Act
        for (var index = 1; index <= 65; index++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            var report = await sut.ReloadAsync("partner");
            if (index <= 12)
            {
                report.IsFailure.ShouldBeTrue();
                report.Value.Health.ShouldBe(expected);
                (report.Value.NextCheckAt.Value - clock.GetUtcNow()).ShouldBeLessThanOrEqualTo(TimeSpan.FromMinutes(5));
                var fallback = await sut.GetAsync("partner");
                fallback.IsSuccess.ShouldBe(!strict);
                fallback.Value?.Dispose();
                if (index == 12) { failure = false; }
            }
            else
            {
                report.IsSuccess.ShouldBeTrue();
                report.Value.Health.ShouldBe(HealthStatus.Healthy);
                report.Value.NextCheckAt.ShouldBeNull();
            }
        }

        // Assert
        var final = sut.GetStatus("partner").Value;
        final.History.Count.ShouldBe(64);
        final.History.First().CompletedAt.ShouldBe(Now.AddSeconds(2));
        final.History.Last().CompletedAt.ShouldBe(Now.AddSeconds(65));
        final.LastRecoveredAt.ShouldBe(Now.AddSeconds(13));
        final.LastFailureAt.ShouldBe(Now.AddSeconds(12));
        final.LastReplacedAt.ShouldBeNull();
        final.Generation.ShouldBe(1);
        var all = await sut.ReloadAllAsync();
        all.Value.Single(x => x.Name == "unused").LastOutcome.ShouldBe("Skipped");
        sut.GetStatus("unused").Value.History.ShouldBeEmpty();
        JsonSerializer.Serialize(final).ShouldNotContain("synthetic-source-failure");
    }

    /// <summary>Confirms a reentrant custom source cannot deadlock the shared task or schedule retries.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~FactoryCycle_</code></example>
    [Fact]
    public async Task FactoryCycle_BlocksBeforeJoiningItsOwnAttempt()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddCertificates(c => c.Add("partner", b => b.FromFactory(async (sp, token) =>
        {
            var nested = await sp.GetRequiredService<ICertificateProvider>().GetAsync("Partner", token);
            return Result<X509Certificate2>.Failure().WithErrors(nested.Errors);
        }).ReloadEvery(TimeSpan.FromSeconds(5))));
        await using var container = services.BuildServiceProvider();
        var sut = container.GetRequiredService<CertificateProvider>();

        // Act
        var outcome = await Signal(sut.GetAsync("partner"));

        // Assert
        Code(outcome).ShouldBe("CircularDependency");
        sut.GetStatus("partner").Value.NextCheckAt.ShouldBeNull();
    }
}
