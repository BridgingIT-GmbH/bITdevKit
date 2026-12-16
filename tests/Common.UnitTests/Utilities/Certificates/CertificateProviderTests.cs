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

/// <summary>Verifies local source admission, isolation and generation lifetime.</summary>
/// <example><code>dotnet test --filter IntegrationPhase=03</code></example>
[Trait("IntegrationPhase", "03")]
public sealed class CertificateProviderTests
{
    /// <summary>Checks host composition, precedence, lookup normalization and deterministic source conflicts.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Modules_Merge</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Modules_MergeWithoutDroppingConsumerRequirements(bool reverse)
    {
        // Arrange
        var calls = 0;
        using var certificate = Create(serverOnly: true);
        var settings = new ConfigurationManager
        {
            ["Certificates:Registrations:Partner:Source"] = "Configuration",
            ["Certificates:Registrations:Partner:ConfigurationKey"] = "Partner:Material",
            ["Partner:Material"] = Convert.ToBase64String(certificate.RawData),
            ["Certificates:Registrations:Code:Source"] = "File",
            ["Certificates:Registrations:Code:Path"] = "unused.pfx"
        };
        var services = new ServiceCollection().AddSingleton<TimeProvider>(Clock());
        Action[] contributions =
        [
            () => services.AddCertificates(c => c.Add("partner", x => x.RequirePrivateKey())
                .Add("conflict", x => x.FromFactory((_, _) =>
                {
                    calls++;
                    throw new InvalidOperationException();
                })).Add("code", b => b.FromCertificate(certificate))),
            () => services.AddCertificates(settings, c => c.Add("PARTNER", x => x.ForClientAuthentication())
                .Add("CONFLICT", x => x.FromFile("unused.pfx")))
        ];
        foreach (var contribute in reverse ? contributions.Reverse() : contributions) { contribute(); }

        await using var container = services.BuildServiceProvider();
        var sut = container.GetRequiredService<CertificateProvider>();

        // Act
        var rejected = await sut.GetAsync("PaRtNeR");
        var conflict = await sut.GetAsync("Conflict");
        using var code = await sut.GetRequiredAsync("CODE");
        var unknown = await sut.GetAsync("unknown");

        // Assert
        Code(rejected).ShouldBe("CertificateValidationFailed");
        var checks = sut.GetStatus("Partner").Value.ValidationFailures;
        checks.ShouldContain("PrivateKeyRequired");
        checks.ShouldContain("KeyUsage");
        checks.ShouldContain("ExtendedKeyUsage");
        code.Thumbprint.ShouldBe(certificate.Thumbprint);
        Code(conflict).ShouldBe("CertificateSourceConflict");
        Code(unknown).ShouldBe("UnknownCertificate");
        sut.GetStatus("unknown").IsFailure.ShouldBeTrue();
        sut.GetAll().Value.Count.ShouldBe(3);
        calls.ShouldBe(0);
        container.GetServices<ICertificateProvider>().Single().ShouldBeSameAs(sut);
    }

    /// <summary>Checks all local formats, distinct credential failures and configuration snapshots.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~LocalSources_</code></example>
    [Fact]
    public async Task LocalSources_ImportCredentialsAndKeepTheSelectedPath()
    {
        // Arrange
        var directory = Directory.CreateTempSubdirectory("bdk-cert-");
        try
        {
            using var certificate = Create();
            using var next = Create(name: "renewal");
            using var key = certificate.GetECDsaPrivateKey();
            using var unrelated = next.GetECDsaPrivateKey();
            const string password = "test-passphrase";
            const string updated = "test-next-passphrase";
            var pfx = Path.Combine(directory.FullName, "data.pfx");
            var der = Path.Combine(directory.FullName, "public.der");
            var pem = Path.Combine(directory.FullName, "public.crt");
            var privateKey = Path.Combine(directory.FullName, "private.key");
            var otherKey = Path.Combine(directory.FullName, "other.key");
            await File.WriteAllBytesAsync(pfx, certificate.Export(X509ContentType.Pkcs12, password));
            await File.WriteAllBytesAsync(der, certificate.RawData);
            await File.WriteAllTextAsync(pem, certificate.ExportCertificatePem());
            await File.WriteAllTextAsync(privateKey, key.ExportEncryptedPkcs8PrivateKeyPem(password, new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 1000)));
            await File.WriteAllTextAsync(otherKey, unrelated.ExportPkcs8PrivateKeyPem());
            var configuration = new ConfigurationManager
            {
                ["Certificates:file:Source"] = "File",
                ["Certificates:file:Path"] = pfx,
                ["Certificates:file:PasswordKey"] = "Shipping:Password",
                ["Certificates:file:AutoReload"] = "false",
                ["Certificates:inline:Source"] = "File",
                ["Certificates:inline:Path"] = pfx,
                ["Certificates:inline:Password"] = password,
                ["Shipping:Password"] = password,
                ["Shipping:Public"] = certificate.ExportCertificatePem()
            };
            var custom = Substitute.For<ICertificateSource>();
            custom.LoadAsync("custom", Arg.Any<CancellationToken>()).Returns(Result<X509Certificate2>.Success(certificate));
            var services = new ServiceCollection().AddSingleton<TimeProvider>(Clock()).AddSingleton(custom);
            services.AddCertificates(configuration, c => c
                .Add("der", b => b.FromFile(der))
                .Add("public", b => b.FromConfiguration("Shipping:Public"))
                .Add("protected", b => b.FromPemFile(pem, privateKey).WithPassword(password))
                .Add("separate", b => b.FromPemFile(pem, otherKey))
                .Add("resolver", b => b.FromFile(pfx).WithPassword((_, _) => Task.FromResult(Result<string>.Success(password))))
                .Add("missing", b => b.FromFile(der).WithPasswordFromConfiguration("Missing"))
                .Add("custom", b => b.FromProvider<ICertificateSource>().WithOwnership(CertificateOwnership.Borrowed)));
            await using var container = services.BuildServiceProvider();
            var sut = container.GetRequiredService<CertificateProvider>();

            // Act
            foreach (var name in new[] { "file", "protected", "resolver", "custom", "public", "der" })
            {
                using var lease = await sut.GetRequiredAsync(name);
                lease.Thumbprint.ShouldBe(certificate.Thumbprint);
                lease.HasPrivateKey.ShouldBe(name is not ("public" or "der"));
            }

            var mismatch = await sut.GetAsync("separate");
            var absent = await sut.GetAsync("missing");
            var inline = await sut.GetAsync("inline");
            configuration["Certificates:file:Path"] = "never-read.pfx";
            configuration["Shipping:Password"] = updated;
            await File.WriteAllBytesAsync(pfx, next.Export(X509ContentType.Pkcs12, updated));
            var rotated = await sut.ReloadAsync("file");

            // Assert
            Code(mismatch).ShouldBe("CertificateLoadFailed");
            Code(absent).ShouldBe("PasswordMissing");
            Code(inline).ShouldBe("InlinePasswordRejected");
            rotated.Value.Thumbprint.ShouldBe(next.Thumbprint);
            var serialized = JsonSerializer.Serialize(sut.GetAll().Value);
            serialized.ShouldNotContain(password);
            serialized.ShouldNotContain(directory.FullName);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    /// <summary>Checks subject and fingerprint selection against an isolated collection in both orders.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~StoreSelection_</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StoreSelection_RejectsTiesAndWaitsForEligibility(bool reverse)
    {
        // Arrange
        using var old = Create(Now.AddDays(-20));
        using var current = Create(Now.AddDays(-10));
        using var tie = Create(Now.AddDays(-10));
        using var future = Create(Now.AddDays(1));
        using var expired = Create(Now.AddDays(-30), Now.AddDays(-1));
        var settings = new CertificateBuilder("partner", null).FromStore("partner");
        var ordered = reverse ? new[] { current, old, future } : [future, old, current];
        CertificateCandidate Select(IEnumerable<X509Certificate2> candidates, DateTimeOffset? at = null) =>
            CertificateValidator.SelectStoreCertificate(settings, candidates, at ?? Now);

        // Act & Assert
        Select(ordered).Certificate.ShouldBeSameAs(current);
        settings.PreferNewestValid();
        Select(ordered).Certificate.ShouldBeSameAs(current);
        Select(ordered, Now.AddDays(1)).Certificate.ShouldBeSameAs(future);
        Select([.. ordered, tie]).Error.ShouldBe("CertificateAmbiguous");
        Select([expired]).Failures.ShouldContain("Expired");
        Select([]).Error.ShouldBe("CertificateMissing");
        settings.RequireUnique();
        Select(ordered).Error.ShouldBe("CertificateAmbiguous");
        Select([future, current]).Certificate.ShouldBeSameAs(current);
        settings = new CertificateBuilder("pinned", null).FromStore(StoreName.My, StoreLocation.CurrentUser, X509FindType.FindByThumbprint, old.Thumbprint);
        Select(ordered).Certificate.ShouldBeSameAs(old);
        Select([current]).Error.ShouldBe("CertificateMissing");
    }

    /// <summary>Checks cancellation before and during a shared attempt without cancelling the underlying loader.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ConcurrentWaiters_</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentWaiters_CancellationLeavesTheAttemptInProgress(bool cancelBoth)
    {
        // Arrange
        using var a = new CancellationTokenSource();
        using var b = new CancellationTokenSource();
        var pending = new IntegrationTestHost.PendingSource<Result<X509Certificate2>>();
        var services = new ServiceCollection().AddSingleton<TimeProvider>(Clock());
        services.AddCertificates(c => c.Add("partner", s => s.FromFactory((_, ct) => pending.ReadAsync(ct)).OnDemand()));
        await using var container = services.BuildServiceProvider();
        var sut = container.GetRequiredService<CertificateProvider>();
        await Should.ThrowAsync<OperationCanceledException>(() => sut.GetAsync("partner", new CancellationToken(true)));
        pending.Calls.ShouldBe(0);

        // Act
        var first = sut.GetAsync("partner", a.Token);
        var second = sut.GetAsync("PARTNER", b.Token);
        await Eventually(() => pending.Calls == 1);
        sut.GetStatus("partner").Value.Health.ShouldBe(HealthStatus.Degraded);
        a.Cancel();
        if (cancelBoth) { b.Cancel(); }

        await Should.ThrowAsync<OperationCanceledException>(() => first);
        if (cancelBoth) { await Should.ThrowAsync<OperationCanceledException>(() => second); }

        pending.Release(Result<X509Certificate2>.Success(Create()));
        if (!cancelBoth) { (await second).Value.Dispose(); }

        await Eventually(() => sut.GetStatus("partner").Value.LoadState == CertificateLoadState.Loaded);

        // Assert
        sut.GetStatus("partner").Value.ActiveLeases.ShouldBe(0);
        using var cached = await sut.GetRequiredAsync("partner");
        pending.Calls.ShouldBe(1);
        sut.GetStatus("partner").Value.Health.ShouldBe(HealthStatus.Healthy);
    }

    /// <summary>Checks owner responsibility through rejection, replacement, lease release and host shutdown.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Ownership_</code></example>
    [Theory]
    [InlineData(CertificateOwnership.Owned)]
    [InlineData(CertificateOwnership.Borrowed)]
    public async Task Ownership_ReleasesOnlyAfterTheLastLease(CertificateOwnership ownership)
    {
        // Arrange
        using var first = Create();
        using var invalid = Create(to: Now.AddDays(-1));
        using var renewed = Create();
        var candidate = first;
        var services = new ServiceCollection().AddSingleton<TimeProvider>(Clock());
        services.AddCertificates(c => c.Add("partner", s => s
            .FromFactory((_, _) => Task.FromResult(Result<X509Certificate2>.Success(candidate))).WithOwnership(ownership)));
        await using var container = services.BuildServiceProvider();
        var sut = container.GetRequiredService<CertificateProvider>();
        using var a = await sut.GetRequiredAsync("partner");
        using var b = await sut.GetRequiredAsync("partner");

        // Act
        candidate = invalid;
        (await sut.ReloadAsync("partner")).IsFailure.ShouldBeTrue();
        (invalid.Handle == IntPtr.Zero).ShouldBe(ownership == CertificateOwnership.Owned);
        candidate = renewed;
        (await sut.ReloadAsync("partner")).IsSuccess.ShouldBeTrue();
        using var c = await sut.GetRequiredAsync("partner");
        c.Generation.ShouldBe(2);
        b.Generation.ShouldBe(1);
        a.Dispose();
        a.Dispose();
        b.Certificate.HasPrivateKey.ShouldBeTrue();
        b.Dispose();

        // Assert
        (first.Handle == IntPtr.Zero).ShouldBe(ownership == CertificateOwnership.Owned);
        sut.Dispose();
        c.Certificate.HasPrivateKey.ShouldBeTrue();
        c.Dispose();
        (renewed.Handle == IntPtr.Zero).ShouldBe(ownership == CertificateOwnership.Owned);
    }

    /// <summary>Checks that returning after the shared deadline cannot displace newer material.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Timeout_Late</code></example>
    [Theory]
    [InlineData(CertificateOwnership.Owned)]
    [InlineData(CertificateOwnership.Borrowed)]
    public async Task Timeout_LateCandidatesCannotReplaceAValidRetry(CertificateOwnership ownership)
    {
        // Arrange
        using var late = Create();
        using var newer = Create();
        var clock = Clock();
        var blocked = new IntegrationTestHost.PendingSource<Result<X509Certificate2>>();
        var services = new ServiceCollection().AddSingleton<TimeProvider>(clock);
        services.AddCertificates(c => c.Add("partner", b => b.FromFactory((_, _) => blocked.Calls == 0
            ? blocked.ReadAsync(CancellationToken.None)
            : Task.FromResult(Result<X509Certificate2>.Success(newer))).WithOwnership(ownership)));
        await using var container = services.BuildServiceProvider();
        var sut = container.GetRequiredService<CertificateProvider>();

        // Act
        var initial = sut.GetAsync("partner");
        await Eventually(() => blocked.Calls == 1);
        clock.Advance(TimeSpan.FromSeconds(30));
        Code(await Signal(initial)).ShouldBe("CertificateTimeout");
        (await sut.RetryAsync("partner")).IsSuccess.ShouldBeTrue();
        blocked.Release(Result<X509Certificate2>.Success(late));
        if (ownership == CertificateOwnership.Owned) { await Eventually(() => late.Handle == IntPtr.Zero); }

        // Assert
        using var lease = await sut.GetRequiredAsync("partner");
        lease.Certificate.ShouldBeSameAs(newer);
        (late.Handle == IntPtr.Zero).ShouldBe(ownership == CertificateOwnership.Owned);
    }
}
