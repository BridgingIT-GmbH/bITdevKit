namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.Secrets;

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ContractContext = SecretDatabaseFixture.ContractContext;

public sealed partial class CertificateEncryptionTests
{
    /// <summary>Proves a stale rotation or a different key ID cannot replace the winning key on any relational engine.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~TryReplaceKeyAsync_Stale</code></example>
    [Theory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task TryReplaceKeyAsync_StaleRevision_LeavesWinnerIntact(string engine)
    {
        var register = await fixture.CreateAsync(engine);
        using var certificate = Issue();
        using var host = Open(register, certificate, writes: true);
        var sut = host.GetRequiredService<EntityFrameworkSecretsProvider<ContractContext>>();
        var external = (await host.GetRequiredService<ISecretEncryptionService>().EncryptAsync(Value, Purpose)).Value;
        var original = await ReadKeyAsync(host);
        var stale = original with { Revision = Guid.NewGuid().ToString("N") };
        var replacement = original with { Revision = Guid.NewGuid().ToString("N") };
        var wrong = original with { KeyId = "cert-v1-" + Guid.NewGuid().ToString("N") };

        SecretFailure.Code(await sut.TryCreateKeyAsync(wrong, false, default)).ShouldBe("SecretConflict");
        SecretFailure.Code(await sut.TryReplaceKeyAsync(wrong, original.Revision, default)).ShouldBe("SecretConflict");
        (await sut.TryReplaceKeyAsync(replacement, original.Revision, default)).IsSuccess.ShouldBeTrue();
        SecretFailure.Code(await sut.TryReplaceKeyAsync(stale, original.Revision, default)).ShouldBe("SecretConflict");

        (await ReadKeyAsync(host)).Revision.ShouldBe(replacement.Revision);
        using var cold = Open(register, certificate);
        (await cold.GetRequiredService<ISecretEncryptionService>().DecryptAsync(external, Purpose)).Value.ShouldBe(Value);
        (await cold.GetRequiredService<ISecretService>().ListAsync()).Value.Items.ShouldBeEmpty();

        var service = host.GetRequiredService<ISecretService>();
        (await service.SetAsync("temporary", Value)).IsSuccess.ShouldBeTrue();
        (await service.DeleteAsync("temporary")).IsSuccess.ShouldBeTrue();
        (await sut.SweepAsync(DateTimeOffset.UtcNow.AddYears(1), 10, default)).IsSuccess.ShouldBeTrue();
        SecretFailure.Code(await service.GetInfoAsync("temporary")).ShouldBe("SecretMissing");
        using var restored = Open(register, certificate);
        (await ReadKeyAsync(restored)).Revision.ShouldBe(replacement.Revision);
        (await restored.GetRequiredService<ISecretEncryptionService>().DecryptAsync(external, Purpose)).Value.ShouldBe(Value);
    }

    /// <summary>Checks that disabling new encryption keeps configured key access for old versions only.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~WithEncryption_Disabled</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithEncryption_Disabled_StillRequiresRecordedKey(bool certificateMode)
    {
        var register = await fixture.CreateAsync("sqlite");
        using var certificate = Issue();
        using var config = new ConfigurationManager();
        config["Secrets:Encryption:Enabled"] = "true";
        if (certificateMode)
        {
            config["Secrets:Encryption:CertificateName"] = "current";
        }
        else
        {
            config["Secrets:Encryption:ActiveKeyId"] = "primary";
            config["Secrets:Encryption:Keys:primary"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        }

        ServiceProvider Start(bool enabled)
        {
            var services = new ServiceCollection();
            register(services);
            services.AddCertificates(c => c.Add("current", b => b.FromCertificate(certificate)));
            services.AddSecrets(config, s => s.WithEntityFramework<ContractContext>(ef => ef.WithEncryption(enabled)).AllowSecretOperations());
            return services.BuildServiceProvider();
        }

        using var original = Start(true);
        (await original.GetRequiredService<ISecretService>().SetAsync("api", Value)).IsSuccess.ShouldBeTrue();
        using var missing = Open(register, ef => ef.WithEncryption(false));
        SecretFailure.Code(await missing.GetRequiredService<ISecretProvider>().GetAsync("api")).ShouldBe("SecretEncryption");

        using var disabled = Start(false);
        var sut = disabled.GetRequiredService<ISecretProvider>();
        disabled.GetRequiredService<SecretStatusProvider>().GetStatus().EncryptionMode.ShouldBe("Plaintext");
        (await sut.GetAsync("api")).Value.Reveal().ShouldBe(Value);
        SecretFailure.Code(await disabled.GetRequiredService<ISecretEncryptionService>().EncryptAsync(Value, Purpose)).ShouldBe("SecretEncryptionDisabled");
        (await disabled.GetRequiredService<ISecretService>().SetAsync("development", "plain")).IsSuccess.ShouldBeTrue();
        var rows = (await disabled.GetRequiredService<EntityFrameworkSecretsProvider<ContractContext>>().ReadBatchAsync(null, 10, default)).Value.Items;
        rows.Single(x => x.Info.Name == "api").Encrypted.ShouldBeTrue();
        rows.Single(x => x.Info.Name == "development").Encrypted.ShouldBeFalse();
    }
}
