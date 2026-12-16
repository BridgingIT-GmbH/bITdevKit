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

/// <summary>Checks joint credential and material refresh over the host's single Secrets service.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~CertificateSecretsTests</code></example>
[Trait("IntegrationPhase", "08")]
public sealed class CertificateSecretsTests
{
    /// <summary>Confirms leased material survives either order of local credential writes.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~LocalChanges_</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LocalChanges_KeepThePreviousPairUntilBothInputsAgree(bool passwordFirst)
    {
        // Arrange
        using var first = Create();
        using var next = Create();
        const string oldKey = "test-passphrase", newKey = "test-replacement";
        var services = new ServiceCollection().AddSingleton<TimeProvider>(Clock());
        services.AddLogging();
        services.AddSecrets(s => s.WithInMemory([
            new SecretRecord(new SecretInfo("client-pfx", IsBinary: true), first.Export(X509ContentType.Pkcs12, oldKey)),
            SecretRecord.FromText("client-password", oldKey)]).AllowSecretOperations().WithCache(cache => cache.Enabled()));
        services.AddCertificates(c => c.Add("client", b => b.FromSecret("client-pfx").WithPasswordFromSecret("client-password").RequirePrivateKey()));
        await using var container = services.BuildServiceProvider();
        var sut = container.GetRequiredService<CertificateProvider>();
        var secrets = container.GetRequiredService<ISecretService>();
        var worker = container.GetServices<IHostedService>().OfType<CertificateReloadWorker>().Single();
        using var original = await sut.GetRequiredAsync("client");
        await worker.StartAsync(CancellationToken.None);
        try
        {
            async Task Write(bool password)
            {
                var outcome = password
                    ? await secrets.SetAsync("client-password", newKey)
                    : await secrets.SetAsync("client-pfx", next.Export(X509ContentType.Pkcs12, newKey));
                outcome.IsSuccess.ShouldBeTrue();
            }

            // Act
            await Write(passwordFirst);
            await Eventually(() => sut.GetStatus("client").Value.LastOutcome == "Failed");
            sut.GetStatus("client").Value.Health.ShouldBe(HealthStatus.Degraded);
            using var retained = await sut.GetRequiredAsync("client");
            retained.Thumbprint.ShouldBe(first.Thumbprint);
            await Write(!passwordFirst);
            await Eventually(() => sut.GetStatus("client").Value.Generation == 2);

            // Assert
            using var replacement = await sut.GetRequiredAsync("client");
            replacement.Thumbprint.ShouldBe(next.Thumbprint);
            original.Certificate.Thumbprint.ShouldBe(first.Thumbprint);
            var status = sut.GetStatus("client").Value;
            status.Health.ShouldBe(HealthStatus.Healthy);
            status.LastOutcome.ShouldBe("Rotated");
            JsonSerializer.Serialize(status).ShouldNotContain(newKey);
            container.GetServices<ISecretConsumerSource>().SelectMany(x => x.GetConsumers())
                .Where(x => x.Feature == "Certificates").Select(x => x.Key).Order().ShouldBe(["client-password", "client-pfx"]);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>Checks material refresh through a warm value cache and neutral individual-key failures.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Refresh_</code></example>
    [Fact]
    public async Task Refresh_BypassesBothInputsAndRejectsAnUnavailableKeyWithoutDegradingHealth()
    {
        // Arrange
        using var first = Create();
        using var next = Create();
        var material = first;
        var password = "test-passphrase";
        var available = true;
        var reads = 0;
        var services = new ServiceCollection().AddSingleton<TimeProvider>(Clock());
        services.AddLogging();
        services.AddSecrets(s => s.WithFactory((_, name, _) =>
        {
            reads++;
            if (!available) { return Task.FromResult(SecretFailure.Of<SecretRecord>("SecretMissing")); }

            return Task.FromResult(Result<SecretRecord>.Success(name == "pfx"
                ? new SecretRecord(new(name, IsBinary: true), material.Export(X509ContentType.Pkcs12, password))
                : SecretRecord.FromText(name, password)));
        }).WithCache(cache => cache.Enabled().WithLifetime(TimeSpan.FromHours(2))));
        services.AddCertificates(c => c.Add("client", b => b.FromSecret("pfx").WithPasswordFromSecret("pwd").FailOnReloadError()));
        await using var container = services.BuildServiceProvider();
        var sut = container.GetRequiredService<CertificateProvider>();
        using var original = await sut.GetRequiredAsync("client");
        reads.ShouldBe(2);

        // Act
        material = next;
        password = "test-updated";
        var rotated = await sut.ReloadAsync("client");
        reads.ShouldBe(4);
        available = false;
        var blocked = await sut.ReloadAsync("client");

        // Assert
        rotated.Value.Thumbprint.ShouldBe(next.Thumbprint);
        Code(blocked).ShouldBe("SecretUnavailable");
        Code(await sut.GetAsync("client")).ShouldBe("SecretUnavailable");
        blocked.Value.Health.ShouldBe(HealthStatus.Healthy);
        blocked.Value.IsAvailable.ShouldBeFalse();
    }

    /// <summary>Confirms readiness resumes deferred loads immediately while preserving unused lazy entries.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~DatabaseReadiness_</code></example>
    [Fact]
    public async Task DatabaseReadiness_OnlyResumesWaitingNames()
    {
        // Arrange
        using var certificate = Create();
        var ready = false;
        var reads = 0;
        var secrets = Substitute.For<ISecretProvider>();
        secrets.GetValueAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult(ready
                ? Result<SecretRecord>.Success(SecretRecord.FromText("public", certificate.ExportCertificatePem()))
                : SecretFailure.Of<SecretRecord>("SecretsNotReady"));
        });
        var changes = Substitute.For<ISecretChangeSource>();
        var services = new ServiceCollection().AddSingleton<TimeProvider>(Clock()).AddSingleton(secrets).AddSingleton(changes);
        services.AddLogging();
        services.AddCertificates(c => c.Add("public", b => b.FromSecret("public").DisableAutoReload())
            .Add("unused", b => b.FromSecret("public").OnDemand()));
        await using var container = services.BuildServiceProvider();
        var sut = container.GetRequiredService<CertificateProvider>();
        var worker = container.GetServices<IHostedService>().OfType<CertificateReloadWorker>().Single();
        await sut.LoadStartupAsync(CancellationToken.None);
        sut.GetStatus("public").Value.Health.ShouldBeNull();
        sut.GetStatus("public").Value.LoadState.ShouldBe(CertificateLoadState.Deferred);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            // Act
            ready = true;
            changes.Ready += Raise.Event<Action>();
            await Eventually(() => sut.GetStatus("public").Value.IsAvailable);

            // Assert
            sut.GetStatus("unused").Value.LoadState.ShouldBe(CertificateLoadState.NotLoaded);
            sut.GetStatus("public").Value.Thumbprint.ShouldBe(certificate.Thumbprint);
            reads.ShouldBe(2);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }
}
