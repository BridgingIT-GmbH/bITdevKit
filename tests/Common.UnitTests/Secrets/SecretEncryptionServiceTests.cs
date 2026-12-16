namespace BridgingIT.DevKit.Common.UnitTests.Secrets;

using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Exercises the string service independently of database persistence.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~SecretEncryptionServiceTests</code></example>
[Trait("Feature", "SecretsEncryption")]
public sealed class SecretEncryptionServiceTests
{
    private static readonly byte[] OldKey = Enumerable.Repeat((byte)42, 32).ToArray();

    /// <summary>Preserves exact text, including the empty string, while randomizing each envelope.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~EncryptAsync_ExactText</code></example>
    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("a\0🐋β\r\n")]
    public async Task EncryptAsync_ExactText_RoundTripsAcrossKeyRotation(string text)
    {
        using var first = Host();
        using var second = Host(active: "new");
        var sut = first.GetRequiredService<ISecretEncryptionService>();
        var next = second.GetRequiredService<ISecretEncryptionService>();
        var value = (await sut.EncryptAsync(text, "reference")).Value;
        value.ShouldStartWith("bdk1.");
        value.ShouldNotBe((await sut.EncryptAsync(text, "reference")).Value);
        (await next.DecryptAsync(value, "reference")).Value.ShouldBe(text);
        SecretFailure.Code(await next.DecryptAsync(value, "REFERENCE")).ShouldBe("SecretEncryption");
        SecretFailure.Code(await sut.DecryptAsync((await next.EncryptAsync(text, "reference")).Value, "reference")).ShouldBe("SecretEncryption");
        first.GetRequiredService<ISecretService>().AllowSecretOperations.ShouldBeFalse();
        first.GetRequiredService<ManagedSecretStore>().Repository.ReceivedCalls().All(c => c.GetMethodInfo().Name == "CheckReady").ShouldBeTrue();
    }

    /// <summary>Reads an independently generated v1 fixture and rejects interchange with application strings.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~DecryptAsync_Legacy</code></example>
    [Fact]
    public async Task DecryptAsync_LegacyPayload_SeparatesDomainsAndStores()
    {
        using var first = Host();
        using var other = Host("two");
        var sut = first.GetRequiredService<ISecretEncryptionService>();
        var records = first.GetRequiredService<ManagedSecretStore>().Encryption;
        var info = new SecretInfo("name", "1");
        const string Legacy = "QkRLAQMAb2xkuNmTNo1XEbO2E72IWskyg80RS0HQNVEGSf9OtmIcox5G5A==";
        (await records.UnprotectAsync(new(info, Convert.FromBase64String(Legacy), true, "old"))).Value.RevealText().ShouldBe("legacy");
        SecretFailure.Code(await sut.DecryptAsync("bdk1." + Legacy, "name")).ShouldBe("SecretEncryption");
        var encrypted = (await sut.EncryptAsync("value", "name")).Value;
        (await records.UnprotectAsync(new(info, Convert.FromBase64String(encrypted[5..]), true, "old"))).IsFailure.ShouldBeTrue();
        (await other.GetRequiredService<ISecretEncryptionService>().DecryptAsync(encrypted, "name")).IsFailure.ShouldBeTrue();
        var bytes = Convert.FromBase64String(encrypted[5..]);
        bytes[^1] ^= 1;
        foreach (var invalid in new[] { "", "bdk1.!", "bdk1." + Convert.ToBase64String(bytes), encrypted[..^4], encrypted + " ", "bdk2." + encrypted[5..] })
        {
            SecretFailure.Code(await sut.DecryptAsync(invalid, "name")).ShouldBe("SecretEncryption");
        }
    }

    /// <summary>Bounds allocations and rejects malformed Unicode and missing purposes.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~EncryptAsync_Utf8</code></example>
    [Fact]
    public async Task EncryptAsync_Utf8_EnforcesByteLimitsAndCancellation()
    {
        using var services = Host();
        var sut = services.GetRequiredService<ISecretEncryptionService>();
        var purpose = new string('é', 128);
        var text = new string('é', 524288);
        var encrypted = await sut.EncryptAsync(text, purpose);
        (await sut.DecryptAsync(encrypted.Value, purpose)).Value.ShouldBe(text);
        SecretFailure.Code(await sut.EncryptAsync(text + "!", purpose)).ShouldBe("SecretTooLarge");
        SecretFailure.Code(await sut.EncryptAsync(text, purpose + "!")).ShouldBe("SecretTooLarge");
        SecretFailure.Code(await sut.DecryptAsync(new string('a', 1500000), purpose)).ShouldBe("SecretTooLarge");
        foreach (var invalid in new[] { null, " ", "\ud800" })
        {
            SecretFailure.Code(await sut.EncryptAsync(text, invalid)).ShouldBe("SecretInvalidValue");
            SecretFailure.Code(await sut.DecryptAsync(encrypted.Value, invalid)).ShouldBe("SecretInvalidValue");
        }

        SecretFailure.Code(await sut.EncryptAsync(null, purpose)).ShouldBe("SecretInvalidValue");
        SecretFailure.Code(await sut.DecryptAsync(null, purpose)).ShouldBe("SecretInvalidValue");
        SecretFailure.Code(await sut.EncryptAsync("\ud800", purpose)).ShouldBe("SecretInvalidValue");
        await Should.ThrowAsync<OperationCanceledException>(() => sut.EncryptAsync("text", purpose, new CancellationToken(true)));
    }

    /// <summary>Never returns plaintext as a successful encryption.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~EncryptAsync_Unavailable</code></example>
    [Fact]
    public async Task EncryptAsync_UnavailableProtection_ReturnsTypedFailures()
    {
        using var empty = Host(active: null);
        using var memory = new ServiceCollection().AddSecrets(s => s.WithInMemory()).BuildServiceProvider();
        using var source = new ServiceCollection().AddSecrets(s => s.WithEnvironment("EXAMPLE_")).BuildServiceProvider();
        foreach (var (services, reason) in new[] { (empty, "SecretEncryptionDisabled"), (memory, "SecretEncryptionDisabled"), (source, "SecretUnsupported") })
        {
            var sut = services.GetRequiredService<ISecretEncryptionService>();
            SecretFailure.Code(await sut.EncryptAsync("value", "field")).ShouldBe(reason);
            SecretFailure.Code(await sut.DecryptAsync("value", "field")).ShouldBe(reason);
        }
    }

    private static ServiceProvider Host(string id = "one", string active = "old")
    {
        var repository = Substitute.For<IManagedSecretRepository>();
        repository.CheckReady().Returns(Result.Success());
        repository.ClearReceivedCalls();
        var settings = new Builder();
        if (active != null)
        {
            var keys = new Dictionary<string, byte[]> { ["old"] = OldKey };
            if (active != "old")
            {
                keys.Add(active, RandomNumberGenerator.GetBytes(32));
            }

            settings.WithEncryption(true, active, keys);
        }

        return new ServiceCollection().AddSecrets(s => s.WithManagedStore("test", _ => repository, settings.Options, id)).BuildServiceProvider();
    }

    private sealed class Builder : ManagedSecretsBuilder<Builder>;
}
