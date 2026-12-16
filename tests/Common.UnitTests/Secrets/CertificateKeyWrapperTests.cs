namespace BridgingIT.DevKit.Common.UnitTests.Secrets;

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Checks key wrapping and certificate dependency rules before any database adapter is involved.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~CertificateKeyWrapperTests</code></example>
[Trait("Feature", "SecretsEncryption")]
public sealed class CertificateKeyWrapperTests
{
    /// <summary>Verifies the context, fingerprint, format, key usage and access to a private key.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Unwrap_BoundKey</code></example>
    [Fact]
    public void Unwrap_BoundKey_RejectsSubstitutionsAndIneligibleCertificates()
    {
        using var rsa = RSA.Create(2048);
        using var ec = ECDsa.Create();
        using var weak = RSA.Create(1024);
        using var certificate = Issue(rsa);
        using var signing = Issue(rsa, X509KeyUsageFlags.DigitalSignature);
        using var small = Issue(weak);
        using var elliptic = new CertificateRequest("CN=ec", ec, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var publicOnly = X509CertificateLoader.LoadCertificate(certificate.RawData);
        var key = RandomNumberGenerator.GetBytes(32);
        var id = "cert-v1-" + Guid.NewGuid().ToString("N");
        var envelope = CertificateKeyWrapper.Wrap(certificate, "shop", id, key);

        CertificateKeyWrapper.Unwrap(certificate, "shop", envelope).ShouldBe(key);
        Should.Throw<CryptographicException>(() => CertificateKeyWrapper.Unwrap(certificate, "other", envelope));
        foreach (var invalid in new[] { signing, small, elliptic, publicOnly })
        {
            Should.Throw<CryptographicException>(() => CertificateKeyWrapper.Wrap(invalid, "shop", id, key));
        }

        foreach (var invalid in new[] { envelope with { Format = 2 }, envelope with { KeyId = "cert-v1-" + Guid.NewGuid().ToString("N") },
            envelope with { Fingerprint = "other" }, envelope with { WrappedKey = [1] } })
        {
            Should.Throw<CryptographicException>(() => CertificateKeyWrapper.Unwrap(certificate, "shop", invalid));
        }
    }

    /// <summary>Proves that a rejected source is never invoked and a recursive factory cannot wait on itself.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~EncryptAsync_Wrapping</code></example>
    [Theory]
    [InlineData("secret", "CircularDependency")]
    [InlineData("password", "CircularDependency")]
    [InlineData("factory", "CircularDependency")]
    [InlineData("vault", "SecretEncryption")]
    public async Task EncryptAsync_WrappingDependency_RejectsCyclesAndVault(string source, string reason)
    {
        var repository = Substitute.For<IManagedSecretRepository, ISecretKeyRepository>();
        repository.CheckReady().Returns(Result.Success());
        ((ISecretKeyRepository)repository).ReadKeyAsync(Arg.Any<CancellationToken>()).Returns(SecretFailure.Of<SecretKeyEnvelope>("SecretMissing"));
        var services = new ServiceCollection();
        var options = new ManagedSecretsOptions();
        options.SelectCertificate("key", []);
        services.AddSecrets(s => s.WithManagedStore("Test", _ => repository, options, "one"));
        var calls = 0;
        services.AddCertificates(c => c.Add("key", b =>
        {
            if (source == "secret")
            {
                b.FromSecret("pfx");
            }
            else if (source == "password")
            {
                b.FromFile("unused").WithPasswordFromSecret("password");
            }
            else
            {
                b.FromFactory(async (sp, token) =>
                {
                    calls++;
                    var nested = await sp.GetRequiredService<ISecretEncryptionService>().EncryptAsync("value", "nested", token);
                    return Result<X509Certificate2>.Failure(nested);
                }, source == "vault" ? "AzureKeyVault" : "Factory");
            }
        }));
        using var host = services.BuildServiceProvider();
        var sut = host.GetRequiredService<ISecretEncryptionService>();

        SecretFailure.Code(await sut.EncryptAsync("value", "test").WaitAsync(TimeSpan.FromSeconds(15))).ShouldBe(reason);
        calls.ShouldBe(source == "factory" ? 1 : 0);
        await ((ISecretKeyRepository)repository).DidNotReceiveWithAnyArgs().TryCreateKeyAsync(default, default, default);
    }

    /// <summary>Rejects two simultaneous sources and gives an explicit fluent source priority over configured material.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Register_Conflicting</code></example>
    [Fact]
    public async Task Register_ConflictingSettings_ValidatesWinningSourceOnly()
    {
        using var config = new ConfigurationManager();
        config["Secrets:Encryption:CertificateName"] = "configured";
        config["Secrets:Encryption:Keys:bad"] = "invalid";
        var settings = new Builder(config).WithEncryption();
        using var invalid = Create(settings.Options);
        SecretFailure.Code(await invalid.GetRequiredService<ISecretEncryptionService>().EncryptAsync("text", "field")).ShouldBe("ConfigurationError");
        var keys = new Dictionary<string, byte[]> { ["valid"] = RandomNumberGenerator.GetBytes(32) };
        using var raw = Create(new Builder(config).WithEncryption(true, "valid", keys).WithEncryption().Options);
        (await raw.GetRequiredService<ISecretEncryptionService>().EncryptAsync("text", "field")).IsSuccess.ShouldBeTrue();
        var fromCode = new Builder(config).WithEncryption();
        fromCode.Options.SelectCertificate("current", ["old"]);
        using var cert = Create(fromCode.Options);
        cert.GetRequiredService<SecretStatusProvider>().GetStatus().EncryptionCertificate.ShouldBe("current");
        cert.GetServices<CertificateRequirement>().Count().ShouldBe(3);
        var simultaneous = new Builder(config).WithEncryption(true, "valid", keys);
        simultaneous.Options.SelectCertificate("current", []);
        using var rejected = Create(simultaneous.Options);
        rejected.GetRequiredService<SecretStatusProvider>().GetStatus().ConfigurationError.ShouldBeTrue();

        static ServiceProvider Create(ManagedSecretsOptions options)
        {
            var repository = Substitute.For<IManagedSecretRepository, ISecretKeyRepository>();
            repository.CheckReady().Returns(Result.Success());
            return new ServiceCollection().AddSecrets(s => s.WithManagedStore("test", _ => repository, options, "one")).BuildServiceProvider();
        }
    }

    /// <summary>Confirms a second registration cannot downgrade or silently switch the selected key.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Register_RepeatedStore</code></example>
    [Theory]
    [InlineData("current", false)]
    [InlineData("different", true)]
    [InlineData(null, true)]
    public void Register_RepeatedStore_ChecksProtection(string name, bool invalid)
    {
        var first = new ManagedSecretsOptions();
        first.SelectCertificate("current", []);
        var second = new ManagedSecretsOptions();
        if (name != null)
        {
            second.SelectCertificate(name, []);
        }

        var repository = Substitute.For<IManagedSecretRepository, ISecretKeyRepository>();
        var services = new ServiceCollection();
        services.AddSecrets(s => s.WithManagedStore("test", _ => repository, first, "one"));
        services.AddSecrets(s => s.WithManagedStore("test", _ => repository, second, "one"));
        using var host = services.BuildServiceProvider();
        var sut = host.GetRequiredService<SecretStatusProvider>();
        sut.GetStatus().ConfigurationError.ShouldBe(invalid);
    }

    /// <summary>Protects both kinds of value with the same per-host wrapper and rewraps it after a real certificate change.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~WithInMemory_CertificateRenewal</code></example>
    [Theory]
    [InlineData("fluent")]
    [InlineData("configuration")]
    [InlineData("host")]
    public async Task WithInMemory_CertificateRenewal_PreservesNamedValuesAndStrings(string source)
    {
        using var first = RSA.Create(2048);
        using var next = RSA.Create(2048);
        using var old = Issue(first);
        using var renewed = Issue(next);
        var current = old;
        using var settings = new ConfigurationManager
        {
            ["Secrets:Provider"] = "InMemory",
            ["Secrets:Encryption:CertificateName"] = "wrapping",
            ["Secrets:Encryption:HistoricalCertificates:0"] = "previous",
            ["Secrets:AllowSecretOperations"] = "true"
        };
        var services = new ServiceCollection();
        services.AddCertificates(c => c
            .Add("wrapping", b => b.FromFactory((_, _) => Task.FromResult(Result<X509Certificate2>.Success(current)))
                .WithOwnership(CertificateOwnership.Borrowed))
            .Add("previous", b => b.FromCertificate(old)));
        if (source == "host")
        {
            services.AddSingleton<IConfiguration>(settings).AddSecrets();
        }
        else if (source == "configuration")
        {
            services.AddSecrets(settings);
        }
        else
        {
            services.AddSecrets(s => s.WithInMemory(m => m.WithEncryptionCertificate("wrapping", "previous")).AllowSecretOperations());
        }

        using var host = services.BuildServiceProvider();
        var sut = host.GetRequiredService<ISecretService>();
        var reader = host.GetRequiredService<ISecretProvider>();
        var strings = host.GetRequiredService<ISecretEncryptionService>();
        var status = host.GetRequiredService<SecretStatusProvider>();
        status.GetStatus().EncryptionMode.ShouldBe("Certificate");
        status.GetStatus().EncryptionCertificate.ShouldBe("wrapping");
        (await sut.SetAsync("shipping", "original")).IsSuccess.ShouldBeTrue();
        var encrypted = (await strings.EncryptAsync("reference", "order")).Value;
        using var separate = services.BuildServiceProvider();
        SecretFailure.Code(await separate.GetRequiredService<ISecretEncryptionService>().DecryptAsync(encrypted, "order")).ShouldBe("SecretEncryption");

        current = renewed;
        (await host.GetRequiredService<ICertificateOperations>().ReloadAsync("wrapping")).IsSuccess.ShouldBeTrue();

        SecretFailure.Code(await sut.SetAsync("shipping", "refused")).ShouldBe("SecretEncryption");
        SecretFailure.Code(await strings.EncryptAsync("new", "order")).ShouldBe("SecretEncryption");
        (await reader.GetAsync("shipping")).Value.Reveal().ShouldBe("original");
        (await strings.DecryptAsync(encrypted, "order")).Value.ShouldBe("reference");
        (await sut.RewrapEncryptionKeyAsync()).IsSuccess.ShouldBeTrue();
        status.GetStatus().RewrapStatus.ShouldBe("Current");
        (await reader.GetAsync("shipping")).Value.Reveal().ShouldBe("original");
        (await strings.DecryptAsync(encrypted, "order")).Value.ShouldBe("reference");
        (await sut.SetAsync("shipping", "updated")).IsSuccess.ShouldBeTrue();
        (await strings.EncryptAsync("new", "order")).IsSuccess.ShouldBeTrue();
    }

    /// <summary>Verifies that startup and provider health do not load a certificate and failed seeding can retry.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~WithInMemory_CertificateUnavailable</code></example>
    [Fact]
    public async Task WithInMemory_CertificateUnavailable_BlocksReadsAndCanRetrySeeding()
    {
        using var rsa = RSA.Create(2048);
        using var certificate = Issue(rsa);
        var ready = false;
        var calls = 0;
        var services = new ServiceCollection();
        services.AddSecrets(s => s.WithInMemory(new Dictionary<string, string> { ["key"] = "seed" },
            m => m.WithEncryptionCertificate("wrapping")).AllowSecretOperations());
        services.AddCertificates(c => c.Add("wrapping", b => b.FromFactory((_, _) =>
        {
            calls++;
            return Task.FromResult(ready ? Result<X509Certificate2>.Success(certificate) : SecretFailure.Of<X509Certificate2>("SecretUnavailable"));
        }).WithOwnership(CertificateOwnership.Borrowed)));
        using var host = services.BuildServiceProvider();
        var sut = host.GetRequiredService<ISecretProvider>();

        (await sut.CheckHealthAsync()).IsSuccess.ShouldBeTrue();
        calls.ShouldBe(0);
        (await sut.GetAsync("key")).IsFailure.ShouldBeTrue();
        (await host.GetRequiredService<ISecretService>().SetAsync("key", "changed")).IsFailure.ShouldBeTrue();
        ready = true;
        (await host.GetRequiredService<ICertificateOperations>().RetryAsync("wrapping")).IsSuccess.ShouldBeTrue();
        (await sut.GetAsync("key")).Value.Reveal().ShouldBe("seed");
    }

    private static X509Certificate2 Issue(RSA rsa, X509KeyUsageFlags usage = X509KeyUsageFlags.KeyEncipherment)
    {
        var request = new CertificateRequest("CN=test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private sealed class Builder(IConfiguration configuration) : ManagedSecretsBuilder<Builder>(configuration);
}
