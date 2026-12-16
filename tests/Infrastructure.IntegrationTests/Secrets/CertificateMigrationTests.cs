namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.Secrets;

using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using ContractContext = SecretDatabaseFixture.ContractContext;

public sealed partial class CertificateEncryptionTests
{
    /// <summary>Simulates a metadata change between the migration read and conditional write, then resumes the same operation.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MigrateToCertificateAsync_Concurrent</code></example>
    [Fact]
    public async Task MigrateToCertificateAsync_ConcurrentEdit_RetriesOnlyUnmigratedRecords()
    {
        var register = await fixture.CreateAsync("sqlite");
        var keys = new Dictionary<string, byte[]> { ["old"] = RandomNumberGenerator.GetBytes(32) };
        using var source = Open(register, ef => ef.WithEncryption(true, "old", keys));
        var writer = source.GetRequiredService<ISecretService>();
        (await writer.SetAsync("target", "original")).IsSuccess.ShouldBeTrue();
        (await writer.SetAsync("other", Value)).IsSuccess.ShouldBeTrue();
        using var certificate = Issue();
        using var destination = Open(register, certificate, writes: true);
        var sut = destination.GetRequiredService<ISecretService>();
        var keysBefore = new DictionaryEncryptionKeyProvider("old", keys);
        var previous = Substitute.For<IEncryptionKeyProvider>();
        var reads = 0;
        previous.GetKeyAsync("old", Arg.Any<CancellationToken>()).Returns(_ => ReadAsync());
        async ValueTask<EncryptionKeyMaterial> ReadAsync()
        {
            // The first resolution authenticates the ID. The next one runs after the migration batch is read.
            if (++reads == 2)
            {
                (await writer.DisableAsync("target")).IsSuccess.ShouldBeTrue();
            }

            return await keysBefore.GetKeyAsync("old", default);
        }

        var partial = await sut.MigrateToCertificateAsync(previous);
        partial.Value.Failed.ShouldBe(1);
        partial.Value.Migrated.ShouldBe(1);
        partial.Value.FailureReasons["target"].ShouldBe("SecretConflict");
        var wrapper = await ReadKeyAsync(destination);
        var retry = await sut.MigrateToCertificateAsync(keysBefore);
        retry.Value.Failed.ShouldBe(0);
        retry.Value.Skipped.ShouldBe(1);
        retry.Value.Migrated.ShouldBe(1);
        (await ReadKeyAsync(destination)).Revision.ShouldBe(wrapper.Revision);
        (await sut.EnableAsync("target")).IsSuccess.ShouldBeTrue();
        (await destination.GetRequiredService<ISecretProvider>().GetAsync("target")).Value.Reveal().ShouldBe("original");
    }

    /// <summary>Preflights all old keys and migrates retained and recoverable values without touching caller-owned strings.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~MigrateToCertificateAsync_Mixed</code></example>
    [Fact]
    public async Task MigrateToCertificateAsync_MixedVersions_RequiresAllPreviousKeysAndPreservesMetadata()
    {
        var register = await fixture.CreateAsync("sqlserver");
        var keys = new Dictionary<string, byte[]> { ["a"] = RandomNumberGenerator.GetBytes(32), ["b"] = RandomNumberGenerator.GetBytes(32) };
        using var plain = Open(register, ef => ef.WithEncryption(false));
        (await plain.GetRequiredService<ISecretService>().SetAsync("api", "plain")).IsSuccess.ShouldBeTrue();
        using var a = Open(register, ef => ef.WithEncryption(true, "a", keys));
        (await a.GetRequiredService<ISecretService>().SetAsync("api", Value)).IsSuccess.ShouldBeTrue();
        var external = (await a.GetRequiredService<ISecretEncryptionService>().EncryptAsync(Value, Purpose)).Value;
        using var b = Open(register, ef => ef.WithEncryption(true, "b", keys));
        var old = b.GetRequiredService<ISecretService>();
        (await old.SetAsync("binary", new byte[] { 1, 2, 3 })).IsSuccess.ShouldBeTrue();
        (await old.DeleteAsync("binary")).IsSuccess.ShouldBeTrue();
        (await old.SetAsync("expired", Value, expiresAt: DateTimeOffset.UtcNow.AddDays(-1))).IsSuccess.ShouldBeTrue();
        (await old.SetAsync("disabled", Value)).IsSuccess.ShouldBeTrue();
        (await old.DisableAsync("disabled")).IsSuccess.ShouldBeTrue();
        using var certificate = Issue();
        using var host = Open(register, certificate, writes: true);
        var sut = host.GetRequiredService<ISecretService>();
        var repository = host.GetRequiredService<EntityFrameworkSecretsProvider<ContractContext>>();
        var before = (await repository.ReadBatchAsync(null, 10, default)).Value.Items;
        var incomplete = new DictionaryEncryptionKeyProvider("a", new Dictionary<string, byte[]> { ["a"] = keys["a"] });
        SecretFailure.Code(await sut.MigrateToCertificateAsync(incomplete)).ShouldBe("SecretEncryption");
        SecretFailure.Code(await sut.ReEncryptAllAsync()).ShouldBe("SecretEncryption");
        SecretFailure.Code(await repository.ReadKeyAsync(default)).ShouldBe("SecretMissing");
        var previous = new DictionaryEncryptionKeyProvider("b", keys);

        var migrated = await sut.MigrateToCertificateAsync(previous);

        migrated.IsSuccess.ShouldBeTrue();
        migrated.Value.Migrated.ShouldBe(5);
        migrated.Value.Failed.ShouldBe(0);
        (await sut.MigrateToCertificateAsync(previous)).Value.Skipped.ShouldBe(5);
        var after = (await repository.ReadBatchAsync(null, 10, default)).Value.Items;
        after.Select(item => item.Info).ShouldBe(before.Select(item => item.Info));
        var key = await ReadKeyAsync(host);
        after.All(x => x.Encrypted && x.KeyId == key.KeyId).ShouldBeTrue();
        (await sut.RecoverAsync("binary")).IsSuccess.ShouldBeTrue();
        (await host.GetRequiredService<ISecretProvider>().GetBinaryAsync("binary")).Value.Reveal().ShouldBe(new byte[] { 1, 2, 3 });
        (await sut.RestoreVersionAsync("api", "1")).IsSuccess.ShouldBeTrue();
        (await host.GetRequiredService<ISecretProvider>().GetAsync("api")).Value.Reveal().ShouldBe("plain");
        SecretFailure.Code(await b.GetRequiredService<ISecretProvider>().GetAsync("api")).ShouldBe("SecretEncryption");
        var strings = host.GetRequiredService<ISecretEncryptionService>();
        SecretFailure.Code(await strings.DecryptAsync(external, Purpose)).ShouldBe("SecretEncryption");
        var recovered = await b.GetRequiredService<ISecretEncryptionService>().DecryptAsync(external, Purpose);
        (await strings.DecryptAsync((await strings.EncryptAsync(recovered.Value, Purpose)).Value, Purpose)).Value.ShouldBe(Value);
    }

    /// <summary>Requires an explicit maintenance operation before admitting a nonempty plaintext store.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ReEncryptAllAsync_Plaintext</code></example>
    [Fact]
    public async Task ReEncryptAllAsync_Plaintext_ProvisionsOnceDuringMigration()
    {
        var register = await fixture.CreateAsync("sqlite");
        using var source = Open(register, ef => ef.WithEncryption(false));
        (await source.GetRequiredService<ISecretService>().SetAsync("api", Value)).IsSuccess.ShouldBeTrue();
        using var certificate = Issue();
        using var destination = Open(register, certificate, writes: true);
        var sut = destination.GetRequiredService<ISecretService>();
        SecretFailure.Code(await sut.SetAsync("another", Value)).ShouldBe("SecretEncryption");
        (await sut.ReEncryptAllAsync()).Value.Migrated.ShouldBe(1);
        (await destination.GetRequiredService<ISecretProvider>().GetAsync("api")).Value.Reveal().ShouldBe(Value);
    }
}
