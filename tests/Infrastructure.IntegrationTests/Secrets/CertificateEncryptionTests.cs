namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.Secrets;

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BridgingIT.DevKit.Domain.Repositories;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ContractContext = SecretDatabaseFixture.ContractContext;

/// <summary>Exercises the public encryption contract across isolated SQL hosts and identities.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~CertificateEncryptionTests</code></example>
[Trait("Feature", "SecretsEncryption")]
public sealed partial class CertificateEncryptionTests(SecretDatabaseFixture fixture) : IClassFixture<SecretDatabaseFixture>
{
    private const string Purpose = "shipping.orders.reference.v1";
    private const string Value = "unpublished-test-reference";

    /// <summary>Checks competing initializers, same-key renewal, rollover, and cold recovery without an archive.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~RewrapEncryptionKeyAsync_TwoHosts</code></example>
    [Fact]
    public async Task RewrapEncryptionKeyAsync_TwoHosts_PreservesEveryPayload()
    {
        var register = await fixture.CreateAsync("sqlserver");
        using var rsa = RSA.Create(2048);
        using var original = Issue(rsa);
        using var renewed = Issue(rsa);
        using var expired = Issue(rsa, expired: true);
        using var next = Issue();
        using var first = Open(register, original);
        using var second = Open(register, original, writes: true);
        var sut = first.GetRequiredService<ISecretEncryptionService>();
        var other = second.GetRequiredService<ISecretEncryptionService>();
        var results = await Task.WhenAll(sut.EncryptAsync(Value, Purpose), other.EncryptAsync(Value, Purpose));
        results.Select(x => SecretFailure.Code(x)).ShouldAllBe(code => code == "Success");
        var ciphertext = results[0].Value;
        (await sut.DecryptAsync(results[1].Value, Purpose)).Value.ShouldBe(Value);
        var service = second.GetRequiredService<ISecretService>();
        (await service.ListAsync()).Value.Items.ShouldBeEmpty();
        var before = await ReadKeyAsync(first);
        (await service.SetAsync("api", "v1")).IsSuccess.ShouldBeTrue();
        (await service.SetAsync("api", Value)).IsSuccess.ShouldBeTrue();
        var repository = second.GetRequiredService<ManagedSecretStore>().Repository;
        var versions = (await repository.ReadBatchAsync(null, 10, default)).Value.Items;
        versions.Count.ShouldBe(2);
        versions.All(item => item.Encrypted && item.KeyId == before.KeyId).ShouldBeTrue();
        using var privateKey = original.GetRSAPrivateKey();
        var unwrapped = privateKey.Decrypt(before.WrappedKey, RSAEncryptionPadding.OaepSHA256);
        try
        {
            foreach (var bytes in versions.Select(x => x.GetPayload()).Append(before.WrappedKey))
            {
                bytes.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(Value)).ShouldBe(-1);
                bytes.AsSpan().IndexOf(unwrapped.AsSpan(0, 32)).ShouldBe(-1);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(unwrapped);
        }

        using var renewal = Open(register, renewed, writes: true);
        (await renewal.GetRequiredService<ISecretService>().RewrapEncryptionKeyAsync()).IsSuccess.ShouldBeTrue();
        (await ReadKeyAsync(renewal)).Revision.ShouldBe(before.Revision);
        using var oldOnly = Open(register, original);
        using var change = Open(register, next, expired, true);
        using var competitor = Open(register, next, original, true);
        var rotation = change.GetRequiredService<ISecretService>();
        SecretFailure.Code(await change.GetRequiredService<ICertificateProvider>().GetAsync("archive")).ShouldNotBe("Success");
        using var missing = Open(register, next, writes: true);
        SecretFailure.Code(await missing.GetRequiredService<ISecretService>().RewrapEncryptionKeyAsync()).ShouldBe("SecretEncryption");
        SecretFailure.Code(await missing.GetRequiredService<ISecretEncryptionService>().DecryptAsync(ciphertext, Purpose)).ShouldBe("SecretEncryption");
        (await change.GetRequiredService<ISecretProvider>().GetAsync("api")).Value.Reveal().ShouldBe(Value);
        SecretFailure.Code(await rotation.SetAsync("api", "pending")).ShouldBe("SecretEncryption");
        change.GetRequiredService<SecretStatusProvider>().GetStatus().RewrapStatus.ShouldBe("Rewrap required");
        SecretFailure.Code(await first.GetRequiredService<ISecretService>().RewrapEncryptionKeyAsync()).ShouldBe("SecretDenied");
        await Should.ThrowAsync<OperationCanceledException>(() => rotation.RewrapEncryptionKeyAsync(new CancellationToken(true)));
        (await ReadKeyAsync(first)).Revision.ShouldBe(before.Revision);

        var changes = await Task.WhenAll(rotation.RewrapEncryptionKeyAsync(), competitor.GetRequiredService<ISecretService>().RewrapEncryptionKeyAsync());
        changes.All(x => x.IsSuccess).ShouldBeTrue();
        var after = await ReadKeyAsync(change);
        after.KeyId.ShouldBe(before.KeyId);
        after.Revision.ShouldNotBe(before.Revision);
        after.WrappedKey.ShouldNotBe(before.WrappedKey);
        var retained = (await repository.ReadBatchAsync(null, 10, default)).Value.Items;
        retained.Count.ShouldBe(versions.Count);
        foreach (var pair in retained.Zip(versions))
        {
            pair.First.GetPayload().ShouldBe(pair.Second.GetPayload());
            pair.First.Info.ShouldBe(pair.Second.Info);
        }

        using var cold = Open(register, next, writes: true);
        (await cold.GetRequiredService<ISecretProvider>().GetAsync("api")).Value.Reveal().ShouldBe(Value);
        (await cold.GetRequiredService<ISecretEncryptionService>().DecryptAsync(ciphertext, Purpose)).Value.ShouldBe(Value);
        (await cold.GetRequiredService<ISecretService>().SetAsync("api", "rotated")).IsSuccess.ShouldBeTrue();
        SecretFailure.Code(await oldOnly.GetRequiredService<ISecretEncryptionService>().DecryptAsync(ciphertext, Purpose)).ShouldBe("SecretEncryption");
        SecretFailure.Code(await sut.DecryptAsync(ciphertext, Purpose)).ShouldBe("SecretEncryption");
    }

    /// <summary>Checks seed and configuration import before ordinary reads are admitted.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~StartAsync_CertificateSeed</code></example>
    [Fact]
    public async Task StartAsync_CertificateSeed_RespectsReadinessAndPublishesText()
    {
        var register = await fixture.CreateAsync("sqlserver");
        using var certificate = Issue();
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        register(builder.Services);
        var signal = new DatabaseReadyService();
        builder.Services.AddSingleton<IDatabaseReadyService>(signal);
        builder.Configuration["Secrets:Encryption:CertificateName"] = "current";
        builder.Configuration["Secrets:Seeds:0:Key"] = "Shipping--Key";
        builder.Configuration["Secrets:Seeds:0:Value"] = Value;
        builder.Configuration["Bootstrap:Password"] = "bootstrap";
        builder.Configuration["Bootstrap:Certificate"] = Convert.ToBase64String(certificate.Export(X509ContentType.Pfx, "bootstrap"));
        builder.Configuration["Secrets:Seeds:1:Key"] = "Bootstrap--Password";
        builder.Configuration["Secrets:Seeds:1:Value"] = "shadow-password";
        builder.Configuration["Secrets:Seeds:2:Key"] = "Bootstrap--Certificate";
        builder.Configuration["Secrets:Seeds:2:Value"] = "shadow-certificate";
        builder.Services.AddSecrets(builder.Configuration, s => s.WithEntityFramework<ContractContext>(ef =>
            ef.WithEncryption().WithSeeds().WithConfigurationProvider()));
        builder.Services.AddCertificates(builder.Configuration, c => c.Add("current", b => b.FromConfiguration("Bootstrap:Certificate")
            .WithPasswordFromConfiguration("Bootstrap:Password")));
        using var host = builder.Build();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Services.GetRequiredService<SecretChanges>().Ready += () => ready.TrySetResult();
        await host.StartAsync();
        var sut = host.Services.GetRequiredService<ISecretEncryptionService>();
        SecretFailure.Code(await sut.EncryptAsync(Value, Purpose)).ShouldBe("SecretsNotReady");
        builder.Configuration["Shipping:Key"].ShouldBeNull();

        signal.SetReady(nameof(ContractContext));
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(60));
        builder.Configuration["Shipping:Key"].ShouldBe(Value);
        builder.Configuration["Bootstrap:Password"].ShouldBe("shadow-password");
        builder.Configuration["Bootstrap:Certificate"].ShouldBe("shadow-certificate");
        (await host.Services.GetRequiredService<ICertificateOperations>().ReloadAsync("current")).IsSuccess.ShouldBeTrue();
        (await host.Services.GetRequiredService<ISecretProvider>().GetAsync("Shipping--Key")).Value.Reveal().ShouldBe(Value);
        (await sut.EncryptAsync(Value, Purpose)).IsSuccess.ShouldBeTrue();
        await host.StopAsync();
    }

    /// <summary>Verifies safe failures for missing schema, damaged wrapping data and lost keys.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~EncryptAsync_Damaged</code></example>
    [Fact]
    public async Task EncryptAsync_DamagedOrLostWrapper_NeverReplacesIt()
    {
        var register = await fixture.CreateAsync("sqlserver");
        using var certificate = Issue();
        using var host = Open(register, certificate, writes: true);
        var service = host.GetRequiredService<ISecretService>();
        var sut = host.GetRequiredService<ISecretEncryptionService>();
        (await service.SetAsync("api", Value)).IsSuccess.ShouldBeTrue();
        await using var scope = host.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ContractContext>();
        var row = await db.SecretEncryptionKeys.SingleAsync();
        row.WrappedKey = RandomNumberGenerator.GetBytes(row.WrappedKey.Length);
        await db.SaveChangesAsync();
        SecretFailure.Code(await sut.EncryptAsync(Value, Purpose)).ShouldBe("SecretEncryption");
        SecretFailure.Code(await service.RewrapEncryptionKeyAsync()).ShouldBe("SecretEncryption");
        (await ReadKeyAsync(host)).WrappedKey.ShouldBe(row.WrappedKey);
        await db.SecretEncryptionKeys.ExecuteDeleteAsync();
        SecretFailure.Code(await sut.EncryptAsync(Value, Purpose)).ShouldBe("SecretEncryption");
        SecretFailure.Code(await service.ReEncryptAllAsync()).ShouldBe("SecretEncryption");
        (await db.SecretEncryptionKeys.AnyAsync()).ShouldBeFalse();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE [__Secrets_EncryptionKeys]");
        SecretFailure.Code(await sut.EncryptAsync(Value, Purpose)).ShouldBe("ConfigurationError");
        using var legacy = Open(register, ef => ef.WithEncryption(false));
        (await legacy.GetRequiredService<ISecretService>().SetAsync("legacy", "dev")).IsSuccess.ShouldBeTrue();
    }

    internal static ServiceProvider Open(Action<IServiceCollection> register, X509Certificate2 certificate,
        X509Certificate2 previous = null, bool writes = false)
    {
        var services = new ServiceCollection();
        register(services);
        services.AddCertificates(c =>
        {
            c.Add("current", b => b.FromCertificate(certificate));
            if (previous != null)
            {
                c.Add("archive", b => b.FromCertificate(previous));
            }
        });
        services.AddSecrets(s => s.WithEntityFramework<ContractContext>(ef =>
            ef.WithEncryptionCertificate("current", previous == null ? [] : ["archive"])).AllowSecretOperations(writes));
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static ServiceProvider Open(Action<IServiceCollection> register, Action<EntityFrameworkSecretsBuilder> configure)
    {
        var services = new ServiceCollection();
        register(services);
        services.AddSecrets(s => s.WithEntityFramework<ContractContext>(configure).AllowSecretOperations());
        return services.BuildServiceProvider(validateScopes: true);
    }

    internal static X509Certificate2 Issue(RSA rsa = null, bool expired = false)
    {
        using var generated = rsa == null ? RSA.Create(2048) : null;
        var request = new CertificateRequest("CN=integration.example.org", rsa ?? generated, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyEncipherment, true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-30), DateTimeOffset.UtcNow.AddDays(expired ? -1 : 90));
    }

    private static async Task<SecretKeyEnvelope> ReadKeyAsync(IServiceProvider host) =>
        (await host.GetRequiredService<EntityFrameworkSecretsProvider<ContractContext>>().ReadKeyAsync(default)).Value;
}
