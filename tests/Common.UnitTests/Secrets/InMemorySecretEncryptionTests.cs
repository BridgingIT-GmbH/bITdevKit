namespace BridgingIT.DevKit.Common.UnitTests.Secrets;

using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Exercises the public encryption options on isolated in-memory Secrets hosts.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~InMemorySecretEncryptionTests</code></example>
[Trait("Feature", "SecretsEncryption")]
public sealed class InMemorySecretEncryptionTests
{
    /// <summary>Checks that each service provider creates its own key even when registrations are reused.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~WithEncryption_Ephemeral</code></example>
    [Fact]
    public async Task WithEncryption_EphemeralKey_IsolatesHostsAndAllowsReadOnlyStringEncryption()
    {
        var services = new ServiceCollection().AddSecrets(s => s.WithInMemory(memory => memory.WithEncryption()));
        using var first = services.BuildServiceProvider();
        using var second = services.BuildServiceProvider();
        var sut = first.GetRequiredService<ISecretEncryptionService>();
        var other = second.GetRequiredService<ISecretEncryptionService>();

        var encrypted = await sut.EncryptAsync("test-value", "order");

        encrypted.IsSuccess.ShouldBeTrue();
        encrypted.Value.ShouldStartWith("bdk1.");
        (await sut.DecryptAsync(encrypted.Value, "order")).Value.ShouldBe("test-value");
        SecretFailure.Code(await sut.DecryptAsync(encrypted.Value, "different")).ShouldBe("SecretEncryption");
        SecretFailure.Code(await other.DecryptAsync(encrypted.Value, "order")).ShouldBe("SecretEncryption");
        var secrets = first.GetRequiredService<ISecretService>();
        SecretFailure.Code(await secrets.SetAsync("shipping", "test")).ShouldBe("SecretDenied");
        (await secrets.ListAsync()).Value.Items.ShouldBeEmpty();
        secrets.Capabilities.Versions.ShouldBeFalse();
        secrets.Capabilities.Recovery.ShouldBeFalse();
        first.GetRequiredService<SecretStatusProvider>().GetStatus().EncryptionMode.ShouldBe("Master key");
    }

    /// <summary>Exercises encrypted seeds, conditional writes and immediate deletion through the normal services.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~WithEncryption_MixedSeeds</code></example>
    [Fact]
    public async Task WithEncryption_MixedSeeds_PreservesMetadataAndChecksRevisions()
    {
        byte[] bytes = [0, 0xff, 1, 0];
        SecretRecord[] seeds = [SecretRecord.FromText("Shipping", "first"), new(new("bundle", IsBinary: true), bytes)];
        using var host = new ServiceCollection().AddSecrets(s => s
            .WithInMemory(seeds, memory => memory.WithEncryption()).AllowSecretOperations()).BuildServiceProvider();
        var sut = host.GetRequiredService<ISecretService>();
        var reader = host.GetRequiredService<ISecretProvider>();

        var initial = (await reader.GetAsync("shipping")).Value;
        initial.Reveal().ShouldBe("first");
        (await reader.GetBinaryAsync("bundle")).Value.Reveal().ShouldBe(bytes);
        var update = await sut.SetAsync("shipping", "second", expectedRevision: initial.Info.Revision);
        update.Value.Name.ShouldBe("Shipping");
        SecretFailure.Code(await sut.SetAsync("Shipping", "stale", expectedRevision: initial.Info.Revision)).ShouldBe("SecretConflict");
        (await sut.DisableAsync("shipping", update.Value.Revision)).IsSuccess.ShouldBeTrue();
        SecretFailure.Code(await reader.GetAsync("shipping")).ShouldBe("SecretDisabled");
        (await sut.EnableAsync("shipping")).IsSuccess.ShouldBeTrue();
        (await reader.GetAsync("shipping")).Value.Reveal().ShouldBe("second");
        (await sut.DeleteAsync("shipping")).IsSuccess.ShouldBeTrue();
        SecretFailure.Code(await reader.GetAsync("shipping")).ShouldBe("SecretMissing");
        (await sut.SetAsync("bundle", new byte[] { 4, 5 })).IsSuccess.ShouldBeTrue();
        (await reader.GetBinaryAsync("bundle")).Value.Reveal().ShouldBe(new byte[] { 4, 5 });
    }

    /// <summary>Verifies that supplied test keys work across hosts and survive mutation of the caller's buffer.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~WithEncryption_ExplicitKey</code></example>
    [Fact]
    public async Task WithEncryption_ExplicitKey_OpensStringsFromConfigurationAfterRotation()
    {
        var original = RandomNumberGenerator.GetBytes(32);
        using var settings = new ConfigurationManager
        {
            ["Secrets:Provider"] = "InMemory",
            ["Secrets:Values:shipping"] = "demo",
            ["Secrets:Encryption:ActiveKeyId"] = "first",
            ["Secrets:Encryption:Keys:first"] = Convert.ToBase64String(original)
        };
        using var first = new ServiceCollection().AddSecrets(settings).BuildServiceProvider();
        var writer = first.GetRequiredService<ISecretEncryptionService>();
        var encrypted = await writer.EncryptAsync("test-value", "order");
        var keys = new Dictionary<string, byte[]> { ["first"] = original, ["next"] = RandomNumberGenerator.GetBytes(32) };
        using var second = new ServiceCollection().AddSecrets(s => s
            .WithInMemory(memory => memory.WithEncryption(true, "next", keys))).BuildServiceProvider();
        CryptographicOperations.ZeroMemory(original);
        var sut = second.GetRequiredService<ISecretEncryptionService>();

        (await sut.DecryptAsync(encrypted.Value, "order")).Value.ShouldBe("test-value");
        var next = await sut.EncryptAsync("new-value", "order");
        SecretFailure.Code(await writer.DecryptAsync(next.Value, "order")).ShouldBe("SecretEncryption");
        (await first.GetRequiredService<ISecretProvider>().GetAsync("shipping")).Value.Reveal().ShouldBe("demo");
        SecretFailure.Code(await second.GetRequiredService<ISecretProvider>().GetAsync("shipping")).ShouldBe("SecretMissing");
    }

    /// <summary>Ensures malformed supplied keys block every operation without a random replacement or plaintext fallback.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~WithEncryption_InvalidMaterial</code></example>
    [Theory]
    [InlineData("missing", null)]
    [InlineData("test", "")]
    [InlineData("test", "bad-key")]
    [InlineData(null, "AA==")]
    public async Task WithEncryption_InvalidMaterial_RejectsSeedsWritesAndStrings(string active, string key)
    {
        using var settings = new ConfigurationManager
        {
            ["Secrets:Provider"] = "InMemory",
            ["Secrets:Values:shipping"] = "seed",
            ["Secrets:Encryption:Enabled"] = "true"
        };
        if (active != null)
        {
            settings["Secrets:Encryption:ActiveKeyId"] = active;
        }

        if (key != null)
        {
            settings["Secrets:Encryption:Keys:test"] = key;
        }

        using var host = new ServiceCollection().AddSecrets(settings, s => s.AllowSecretOperations()).BuildServiceProvider();
        var sut = host.GetRequiredService<ISecretProvider>();

        SecretFailure.Code(await sut.GetAsync("shipping")).ShouldBe("ConfigurationError");
        SecretFailure.Code(await host.GetRequiredService<ISecretService>().SetAsync("shipping", "new")).ShouldBe("ConfigurationError");
        SecretFailure.Code(await host.GetRequiredService<ISecretEncryptionService>().EncryptAsync("data", "field")).ShouldBe("ConfigurationError");
        host.GetRequiredService<SecretStatusProvider>().GetStatus().ConfigurationError.ShouldBeTrue();
    }

    /// <summary>Confirms the fluent switch takes priority even when configuration requests a different mode.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~WithEncryption_FluentSwitch</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithEncryption_FluentSwitch_OverridesConfiguration(bool enabled)
    {
        using var settings = new ConfigurationManager { ["Secrets:Encryption:Enabled"] = (!enabled).ToString() };
        using var host = new ServiceCollection().AddSecrets(settings, s => s
            .WithInMemory(new Dictionary<string, string> { ["key"] = "test" }, m => m.WithEncryption(enabled))).BuildServiceProvider();
        var sut = host.GetRequiredService<ISecretEncryptionService>();

        SecretFailure.Code(await sut.EncryptAsync("test", "purpose")).ShouldBe(enabled ? "Success" : "SecretEncryptionDisabled");
        (await host.GetRequiredService<ISecretProvider>().GetAsync("key")).Value.Reveal().ShouldBe("test");
    }

    /// <summary>Ensures selecting the same provider in code keeps the configured encryption switch.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~WithInMemory_ConfiguredEncryption</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithInMemory_ConfiguredEncryption_GeneratesOneKeyPerHost(bool fluent)
    {
        using var settings = new ConfigurationManager
        {
            ["Secrets:Provider"] = "InMemory",
            ["Secrets:Encryption:Enabled"] = "true"
        };
        var services = new ServiceCollection();
        if (fluent)
        {
            services.AddSecrets(settings, s => s.WithInMemory());
        }
        else
        {
            services.AddSecrets(settings);
        }

        using var host = services.BuildServiceProvider();
        var sut = host.GetRequiredService<ISecretEncryptionService>();
        var encrypted = await sut.EncryptAsync("original", "field");

        (await sut.DecryptAsync(encrypted.Value, "field")).Value.ShouldBe("original");
        using var other = services.BuildServiceProvider();
        SecretFailure.Code(await other.GetRequiredService<ISecretEncryptionService>().DecryptAsync(encrypted.Value, "field"))
            .ShouldBe("SecretEncryption");
    }

    /// <summary>Verifies that module registration order cannot silently disable an encryption requirement.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~WithInMemory_ConflictingOptions</code></example>
    [Fact]
    public async Task WithInMemory_ConflictingOptions_ReturnsConfigurationError()
    {
        using var host = new ServiceCollection()
            .AddSecrets(s => s.WithInMemory(m => m.WithEncryption()))
            .AddSecrets(s => s.WithInMemory())
            .BuildServiceProvider();
        var sut = host.GetRequiredService<ISecretEncryptionService>();

        SecretFailure.Code(await sut.EncryptAsync("test", "purpose")).ShouldBe("ConfigurationError");
    }

    /// <summary>Checks that both kinds of payload require the original key on every uncached read.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GetAsync_OriginalKeyUnavailable</code></example>
    [Fact]
    public async Task GetAsync_OriginalKeyUnavailable_RejectsMissingAndIncorrectKeys()
    {
        var keys = Substitute.For<IEncryptionKeyProvider>();
        var original = new EncryptionKeyMaterial("first", RandomNumberGenerator.GetBytes(32));
        var current = original;
        keys.GetActiveKeyAsync(Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromResult(current));
        keys.GetKeyAsync("first", Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromResult(current));
        using var host = new ServiceCollection().AddSingleton(keys).AddSecrets(s => s
            .WithInMemory([SecretRecord.FromText("seed", "initial")], m => m.WithEncryptionKeyProvider<IEncryptionKeyProvider>())
            .AllowSecretOperations()).BuildServiceProvider();
        var writer = host.GetRequiredService<ISecretService>();
        var sut = host.GetRequiredService<ISecretProvider>();
        var strings = host.GetRequiredService<ISecretEncryptionService>();
        (await writer.SetAsync("shipping", "original")).IsSuccess.ShouldBeTrue();
        var encrypted = (await strings.EncryptAsync("reference", "order")).Value;

        current = null;
        SecretFailure.Code(await writer.SetAsync("shipping", "replacement")).ShouldBe("SecretEncryption");
        SecretFailure.Code(await sut.GetAsync("shipping")).ShouldBe("SecretEncryption");
        current = new EncryptionKeyMaterial("first", RandomNumberGenerator.GetBytes(32));
        SecretFailure.Code(await sut.GetAsync("seed")).ShouldBe("SecretEncryption");
        SecretFailure.Code(await strings.DecryptAsync(encrypted, "order")).ShouldBe("SecretEncryption");

        current = original;
        (await sut.GetAsync("shipping")).Value.Reveal().ShouldBe("original");
        (await sut.GetAsync("seed")).Value.Reveal().ShouldBe("initial");
        (await strings.DecryptAsync(encrypted, "order")).Value.ShouldBe("reference");
    }

    /// <summary>Validates an optimistic edit after an asynchronous key lookup finishes.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~SetAsync_DelayedEncryption</code></example>
    [Fact]
    public async Task SetAsync_DelayedEncryption_RejectsStaleWriteAtCommit()
    {
        var keys = Substitute.For<IEncryptionKeyProvider>();
        var material = new EncryptionKeyMaterial("key", RandomNumberGenerator.GetBytes(32));
        var delayed = new TaskCompletionSource<EncryptionKeyMaterial>(TaskCreationOptions.RunContinuationsAsynchronously);
        keys.GetActiveKeyAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(material),
            new ValueTask<EncryptionKeyMaterial>(delayed.Task), ValueTask.FromResult(material));
        keys.GetKeyAsync("key", Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(material));
        using var host = new ServiceCollection().AddSingleton(keys).AddSecrets(s => s
            .WithInMemory(m => m.WithEncryptionKeyProvider<IEncryptionKeyProvider>()).AllowSecretOperations()).BuildServiceProvider();
        var sut = host.GetRequiredService<ISecretService>();
        var revision = (await sut.SetAsync("key", "initial")).Value.Revision;

        var pending = sut.SetAsync("key", "late", expectedRevision: revision);
        var winner = await sut.SetAsync("key", "current", expectedRevision: revision).WaitAsync(TimeSpan.FromSeconds(10));
        delayed.SetResult(material);

        winner.IsSuccess.ShouldBeTrue();
        SecretFailure.Code(await pending).ShouldBe("SecretConflict");
        (await host.GetRequiredService<ISecretProvider>().GetAsync("key")).Value.Reveal().ShouldBe("current");
    }
}
