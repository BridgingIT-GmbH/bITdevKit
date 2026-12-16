// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities;

using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using static CertificateFixture;

/// <summary>Exercises the hosted reload schedule and real change signals.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~CertificateReloadTests</code></example>
[Trait("IntegrationPhase", "03")]
public sealed class CertificateReloadTests
{
    /// <summary>Checks changed values without rebinding a registration or touching unrelated names.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Configuration_UsesFrozen</code></example>
    [Fact]
    public async Task Configuration_UsesFrozenReferenceAndOnlyRechecksChangedInputs()
    {
        // Arrange
        using var first = Create();
        using var next = Create();
        var config = new ConfigurationManager
        {
            ["Certificates:Registrations:client:Source"] = "Configuration",
            ["Certificates:Registrations:client:ConfigurationKey"] = "Shipping:Material",
            ["Certificates:Registrations:client:PasswordKey"] = "Shipping:Passphrase",
            ["Shipping:Material"] = Convert.ToBase64String(first.Export(X509ContentType.Pfx, "first")),
            ["Shipping:Passphrase"] = "first",
            ["Unrelated"] = first.ExportCertificatePem()
        };
        var services = new ServiceCollection().AddSingleton<TimeProvider>(Clock());
        services.AddCertificates(config, c => c.Add("other", b => b.FromConfiguration("Unrelated")));
        await using var container = services.BuildServiceProvider();
        var sut = container.GetRequiredService<CertificateProvider>();
        await sut.LoadStartupAsync(CancellationToken.None);
        var worker = container.GetServices<IHostedService>().OfType<CertificateReloadWorker>().Single();
        await worker.StartAsync(CancellationToken.None);
        try
        {
            // Act
            config["Certificates:Registrations:client:ConfigurationKey"] = "Unrelated";
            config["Shipping:Material"] = Convert.ToBase64String(next.Export(X509ContentType.Pfx, "second"));
            ((IConfigurationRoot)config).Reload();
            await Eventually(() => sut.GetStatus("client").Value.LastOutcome == "Failed");
            config["Shipping:Passphrase"] = "second";
            ((IConfigurationRoot)config).Reload();
            await Eventually(() => sut.GetStatus("client").Value.Generation == 2);

            // Assert
            sut.GetStatus("client").Value.Thumbprint.ShouldBe(next.Thumbprint);
            sut.GetStatus("other").Value.History.ShouldBeEmpty();
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>Checks delayed retry when no watcher could be created and the periodic fallback thereafter.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MissingDirectory_</code></example>
    [Fact]
    public async Task MissingDirectory_RecoversAndContinuesCheckingAfterAWatchFailure()
    {
        // Arrange
        using var first = Create();
        using var next = Create();
        var directory = Directory.CreateTempSubdirectory("bdk-reload-");
        var folder = Path.Combine(directory.FullName, "delayed");
        var path = Path.Combine(folder, "client.der");
        var clock = Clock();
        var services = new ServiceCollection().AddSingleton<TimeProvider>(clock);
        services.AddCertificates(c => c.Add("client", b => b.FromFile(path)));
        await using var container = services.BuildServiceProvider();
        var sut = container.GetRequiredService<CertificateProvider>();
        var worker = container.GetServices<IHostedService>().OfType<CertificateReloadWorker>().Single();
        await sut.LoadStartupAsync(CancellationToken.None);
        sut.GetStatus("client").Value.ErrorCode.ShouldBe("CertificateMissing");
        await worker.StartAsync(CancellationToken.None);
        try
        {
            // Act
            Directory.CreateDirectory(folder);
            await File.WriteAllBytesAsync(path, first.RawData);
            clock.Advance(TimeSpan.FromSeconds(5));
            await Eventually(() => sut.GetStatus("client").Value.IsAvailable);
            using var initial = await sut.GetRequiredAsync("client");
            await File.WriteAllBytesAsync(path, next.RawData);
            clock.Advance(TimeSpan.FromMinutes(15));
            await Eventually(() => sut.GetStatus("client").Value.Generation == 2);

            // Assert
            initial.Thumbprint.ShouldBe(first.Thumbprint);
            sut.GetStatus("client").Value.Thumbprint.ShouldBe(next.Thumbprint);
            sut.GetStatus("client").Value.NextCheckAt.ShouldBe(clock.GetUtcNow().AddMinutes(15));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            directory.Delete(true);
        }
    }

    /// <summary>Checks that a burst of file updates produces a single effective replacement.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~FileBurst_</code></example>
    [Fact]
    public async Task FileBurst_PublishesOnlyTheLastCandidate()
    {
        // Arrange
        using var first = Create();
        using var next = Create();
        var directory = Directory.CreateTempSubdirectory("bdk-watch-");
        var path = Path.Combine(directory.FullName, "client.crt");
        await File.WriteAllBytesAsync(path, first.RawData);
        var services = new ServiceCollection().AddSingleton<TimeProvider>(Clock());
        services.AddCertificates(c => c.WithFileDebounce(TimeSpan.FromMilliseconds(300)).Add("client", b => b.FromFile(path)));
        await using var container = services.BuildServiceProvider();
        var sut = container.GetRequiredService<CertificateProvider>();
        var worker = container.GetServices<IHostedService>().OfType<CertificateReloadWorker>().Single();
        await sut.LoadStartupAsync(CancellationToken.None);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            // Act
            for (var index = 0; index < 3; index++)
            {
                await File.WriteAllBytesAsync(path, first.RawData);
            }

            await File.WriteAllBytesAsync(path, next.RawData);
            await Eventually(() => sut.GetStatus("client").Value.Generation == 2);

            // Assert
            sut.GetStatus("client").Value.History.Single().Outcome.ShouldBe("Rotated");
            sut.GetStatus("client").Value.Thumbprint.ShouldBe(next.Thumbprint);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            sut.Dispose();
            directory.Delete(true);
        }
    }
}
