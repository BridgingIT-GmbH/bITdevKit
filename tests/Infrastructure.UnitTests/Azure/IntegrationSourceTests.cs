// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.UnitTests.Azure;

using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using BridgingIT.DevKit.Infrastructure.Azure;
using global::Azure;
using global::Azure.Core;
using global::Azure.Identity;
using global::Azure.Security.KeyVault.Certificates;
using global::Azure.Security.KeyVault.Secrets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute.ExceptionExtensions;
using SdkToken = global::Azure.Core.AccessToken;

/// <summary>Exercises the optional Azure integrations with controlled credentials and SDK clients.</summary>
/// <example><code>dotnet test --filter IntegrationPhase=07</code></example>
[Trait("IntegrationPhase", "07")]
public sealed class IntegrationSourceTests
{
    private static readonly Uri Vault = new("https://shipping.vault.azure.net/");
    private const string Scope = "api://shipping/.default";
    private const string Marker = "synthetic-credential-for-redaction";

    /// <summary>Each identity resolves once and each source call uses the requested scopes and cancellation token.</summary>
    /// <example><code>await AcquireAsync_SelectedIdentity_ReusesOnlyThatCredential("ManagedIdentity", null);</code></example>
    [Theory]
    [InlineData("ManagedIdentity", null)]
    [InlineData("ManagedIdentity", "shipping-client")]
    [InlineData("WorkloadIdentity", null)]
    [InlineData("AzureCredential", null)]
    public async Task AcquireAsync_SelectedIdentity_ReusesOnlyThatCredential(string identity, string clientId)
    {
        // Arrange
        var configuration = Settings(("Identity", identity), ("ClientId", clientId), ("CredentialName", "shipping"));
        var expires = DateTimeOffset.UtcNow.AddHours(1);
        using var cancellation = new CancellationTokenSource();
        var credential = Substitute.For<TokenCredential>();
        credential.GetTokenAsync(Arg.Is<TokenRequestContext>(c => c.Scopes.SequenceEqual(new[] { Scope })), cancellation.Token)
            .Returns(new SdkToken(Marker, expires));
        var selections = new List<string>();
        var options = new ControlledIdentity(configuration, credential, selections);
        using var services = new ServiceCollection().AddKeyedSingleton("shipping", (_, _) =>
        {
            selections.Add("AzureCredential");
            return credential;
        }).BuildServiceProvider();
        options.Resolve(services).Value.ShouldBeSameAs(credential);
        var sut = new AzureAccessTokenSource(options);

        // Act
        var first = await sut.AcquireAsync([Scope], cancellation.Token);
        var second = await sut.AcquireAsync([Scope], cancellation.Token);

        // Assert
        first.Value.Reveal().ShouldBe(Marker);
        second.Value.ExpiresAt.ShouldBe(expires);
        selections.ShouldBe([identity + clientId]);
        await credential.Received(2).GetTokenAsync(Arg.Any<TokenRequestContext>(), cancellation.Token);
        JsonSerializer.Serialize(first).ShouldNotContain(Marker);
    }

    /// <summary>Explicit selection wins over configuration and a denied call never switches identities.</summary>
    /// <example><code>await AcquireAsync_DeniedCredential_RedactsFailureWithoutFallback();</code></example>
    [Fact]
    public async Task AcquireAsync_DeniedCredential_RedactsFailureWithoutFallback()
    {
        // Arrange
        var credential = Substitute.For<TokenCredential>();
        credential.GetTokenAsync(Arg.Any<TokenRequestContext>(), Arg.Any<CancellationToken>())
            .Throws(new AuthenticationFailedException(Marker));
        var selections = new List<string>();
        var identity = new ControlledIdentity(Settings(("Identity", "ManagedIdentity")), credential, selections);
        var sut = new AzureAccessTokenSource(identity.WithAzureCredential(credential));

        // Act
        var result = await sut.AcquireAsync([Scope]);

        // Assert
        result.IsFailure.ShouldBeTrue();
        JsonSerializer.Serialize(result).ShouldNotContain(Marker);
        selections.ShouldBeEmpty();
        await credential.Received(1).GetTokenAsync(Arg.Any<TokenRequestContext>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Caller cancellation reaches the SDK and escapes the result boundary.</summary>
    /// <example><code>await AcquireAsync_CancelledByCaller_PropagatesCancellation();</code></example>
    [Fact]
    public async Task AcquireAsync_CancelledByCaller_PropagatesCancellation()
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        var credential = Substitute.For<TokenCredential>();
        credential.GetTokenAsync(Arg.Any<TokenRequestContext>(), cancellation.Token)
            .Returns(_ =>
            {
                cancellation.Cancel();
                return ValueTask.FromCanceled<SdkToken>(cancellation.Token);
            });
        var sut = new AzureAccessTokenSource(credential);

        // Act and assert
        await Should.ThrowAsync<OperationCanceledException>(() => sut.AcquireAsync([Scope], cancellation.Token));
        await Should.ThrowAsync<OperationCanceledException>(() => sut.AcquireAsync([Scope], cancellation.Token));
        await credential.Received(1).GetTokenAsync(Arg.Any<TokenRequestContext>(), cancellation.Token);
    }

    /// <summary>Interactive, fallback, conflicting and invalid selections fail without contacting any credential.</summary>
    /// <example><code>Resolve_InvalidSelections_RefusesInteractiveAndFallbackCredentials();</code></example>
    [Fact]
    public void Resolve_InvalidSelections_RefusesInteractiveAndFallbackCredentials()
    {
        // Arrange
        var credential = Substitute.For<TokenCredential>();
        var sut = new[]
        {
            new AzureCredentialOptions().WithManagedIdentity(" "),
            new AzureCredentialOptions().WithWorkloadIdentity().WithManagedIdentity(),
            new AzureCredentialOptions().WithAzureCredential(new ChainedTokenCredential(credential)),
            new AzureCredentialOptions().WithAzureCredential(new InteractiveBrowserCredential()),
            new AzureCredentialOptions(Settings(("Identity", "DefaultAzureCredential"))),
            new AzureCredentialOptions(Settings(("Identity", "AzureCredential"), ("CredentialName", "missing")))
        };

        // Act and assert
        foreach (var choice in sut)
        {
            choice.Resolve().IsFailure.ShouldBeTrue();
        }

        credential.ReceivedCalls().ShouldBeEmpty();
    }

    /// <summary>A repeated SDK token still counts as a fresh source attempt on explicit renewal.</summary>
    /// <example><code>await RenewAsync_SdkCacheHit_RecordsOneAttemptPerCallWithoutVaults();</code></example>
    [Fact]
    public async Task RenewAsync_SdkCacheHit_RecordsOneAttemptPerCallWithoutVaults()
    {
        // Arrange
        var credential = Substitute.For<TokenCredential>();
        credential.GetTokenAsync(Arg.Any<TokenRequestContext>(), Arg.Any<CancellationToken>())
            .Returns(new SdkToken(Marker, DateTimeOffset.UtcNow.AddHours(1)));
        var configuration = Settings(("AccessTokens:shipping:Source", "AzureCredential"), ("AccessTokens:shipping:CredentialName", "selected"),
            ("AccessTokens:shipping:Scopes:0", Scope));
        var collection = new ServiceCollection().AddKeyedSingleton("selected", credential);
        collection.AddAccessTokens(configuration, tokens => tokens
            .WithAzureCredentials(configuration)
            .Add("disabled", t => t.Enabled(false).WithWorkloadIdentity()));
        using var services = collection.BuildServiceProvider();
        var sut = services.GetRequiredService<IAccessTokenProvider>();

        // Act
        (await sut.GetAsync("disabled")).IsFailure.ShouldBeTrue();
        (await sut.GetAsync("shipping")).IsSuccess.ShouldBeTrue();
        (await sut.GetAsync("shipping")).IsSuccess.ShouldBeTrue();
        (await sut.RenewAsync("shipping")).IsSuccess.ShouldBeTrue();

        // Assert
        await credential.Received(2).GetTokenAsync(Arg.Is<TokenRequestContext>(c => c.Scopes.Single() == Scope), Arg.Any<CancellationToken>());
        var status = services.GetRequiredService<IAccessTokenStatusProvider>().GetStatus("shipping").Value;
        status.History.Count.ShouldBe(2);
        JsonSerializer.Serialize(status).ShouldNotContain(Marker);
        services.GetService<ICertificateProvider>().ShouldBeNull();
        services.GetService<ISecretProvider>().ShouldBeNull();
    }

    /// <summary>A read-only vault can read permitted keys even when listing is denied.</summary>
    /// <example><code>await GetAsync_DeniedListingAndDisabledWrites_ReadsDirectlyAndCaches();</code></example>
    [Fact]
    public async Task GetAsync_DeniedListingAndDisabledWrites_ReadsDirectlyAndCaches()
    {
        // Arrange
        var client = Substitute.For<SecretClient>();
        client.GetSecretAsync("shipping", null, Arg.Any<CancellationToken>()).Returns(Reply(Secret("shipping", "v1", "  opaque  ")));
        client.GetPropertiesOfSecretsAsync(Arg.Any<CancellationToken>()).Throws(new RequestFailedException(403, Marker));
        var collection = new ServiceCollection().AddSecrets(secrets => secrets.WithAzureKeyVault(client));
        using var services = collection.BuildServiceProvider();
        var sut = services.GetRequiredService<ISecretProvider>();
        var management = services.GetRequiredService<ISecretService>();

        // Act
        var first = await sut.GetAsync("shipping");
        client.DidNotReceive().GetPropertiesOfSecretsAsync(Arg.Any<CancellationToken>());
        var partial = await management.ListAsync();
        var again = await sut.GetAsync("SHIPPING");

        // Assert
        first.Value.Reveal().ShouldBe("  opaque  ");
        again.Value.Info.Version.ShouldBe("v1");
        partial.Value.IsPartial.ShouldBeTrue();
        (await management.SetAsync("shipping", Marker)).IsFailure.ShouldBeTrue();
        (await management.DeleteAsync("shipping")).IsFailure.ShouldBeTrue();
        (await management.RecoverAsync("shipping")).IsFailure.ShouldBeTrue();
        (await management.RestoreVersionAsync("shipping", "v1")).IsFailure.ShouldBeTrue();
        await client.Received(1).GetSecretAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await client.DidNotReceive().SetSecretAsync(Arg.Any<KeyVaultSecret>(), Arg.Any<CancellationToken>());
        await client.DidNotReceive().StartDeleteSecretAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await client.DidNotReceive().StartRecoverDeletedSecretAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        services.GetService<ICertificateProvider>().ShouldBeNull();
        services.GetService<IAccessTokenProvider>().ShouldBeNull();
        services.GetServices<IHostedService>().ShouldNotContain(service => service is SecretsRetentionWorker);
        management.Capabilities.ReEncrypt.ShouldBeFalse();
        management.Capabilities.ConditionalCreate.ShouldBeFalse();
    }

    /// <summary>Configured vaults select independent host credentials and preserve the original selection across reloads.</summary>
    /// <example><code>await WithAzureKeyVault_SeparateCredentialNames_ResolvesOnlyEachConfiguredIdentity();</code></example>
    [Fact]
    public async Task WithAzureKeyVault_SeparateCredentialNames_ResolvesOnlyEachConfiguredIdentity()
    {
        // Arrange
        var configuration = Settings(("Secrets:AzureKeyVault:VaultUri", Vault.AbsoluteUri),
            ("Secrets:AzureKeyVault:Identity", "AzureCredential"), ("Secrets:AzureKeyVault:CredentialName", "secrets"),
            ("Certificates:Registrations:client:Source", "AzureKeyVault"), ("Certificates:Registrations:client:VaultUri", Vault.AbsoluteUri),
            ("Certificates:Registrations:client:Identity", "AzureCredential"), ("Certificates:Registrations:client:CredentialName", "certificates"));
        var selections = new List<string>();
        var credential = Substitute.For<TokenCredential>();
        var collection = new ServiceCollection()
            .AddKeyedSingleton<TokenCredential>("secrets", (_, _) =>
            {
                selections.Add("secrets");
                return credential;
            })
            .AddKeyedSingleton<TokenCredential>("certificates", (_, _) =>
            {
                selections.Add("certificates");
                throw new InvalidOperationException(Marker);
            });
        collection.AddSecrets(configuration, s => s.WithAzureKeyVault());
        collection.AddCertificates(configuration).WithAzureKeyVault(configuration);
        using var sut = collection.BuildServiceProvider();

        // Act
        var status = sut.GetRequiredService<SecretStatusProvider>().GetStatus();
        configuration["Certificates:Registrations:client:CredentialName"] = "changed";
        var result = await sut.GetRequiredService<ICertificateProvider>().GetAsync("client");
        await sut.GetRequiredService<ICertificateOperations>().ReloadAsync("client");

        // Assert
        status.Provider.ShouldBe("AzureKeyVault");
        status.ConfigurationError.ShouldBeFalse();
        status.CacheEnabled.ShouldBeTrue();
        status.AllowSecretOperations.ShouldBeFalse();
        selections.ShouldBe(["secrets", "certificates"]);
        result.IsFailure.ShouldBeTrue();
        JsonSerializer.Serialize(result).ShouldNotContain(Marker);
        credential.ReceivedCalls().ShouldBeEmpty();
        sut.GetService<IAccessTokenProvider>().ShouldBeNull();
    }

    /// <summary>Invalid configuration disables only the affected integration and performs no credential I/O.</summary>
    /// <example><code>await WithAzureKeyVault_InvalidConfiguration_KeepsHostAvailable();</code></example>
    [Fact]
    public async Task WithAzureKeyVault_InvalidConfiguration_KeepsHostAvailable()
    {
        // Arrange
        var configuration = Settings(("Secrets:AzureKeyVault:VaultUri", "http://shipping.example.org"),
            ("Secrets:AzureKeyVault:Identity", "AzureCredential"), ("Secrets:AzureKeyVault:CredentialName", "shipping"),
            ("Certificates:Registrations:invalid:Source", "AzureKeyVault"), ("Certificates:Registrations:invalid:VaultUri", Vault.AbsoluteUri),
            ("Certificates:Registrations:invalid:Identity", "InteractiveBrowser"));
        var credential = Substitute.For<TokenCredential>();
        var collection = new ServiceCollection().AddKeyedSingleton("shipping", credential);
        collection.AddSecrets(configuration, s => s.WithAzureKeyVault());
        collection.AddCertificates(configuration).WithAzureKeyVault(configuration);
        using var sut = collection.BuildServiceProvider();

        // Act
        var vault = await sut.GetRequiredService<ISecretProvider>().GetAsync("shipping");
        var certificate = await sut.GetRequiredService<ICertificateProvider>().GetAsync("invalid");

        // Assert
        SecretFailure.Code(vault).ShouldBe("ConfigurationError");
        certificate.IsFailure.ShouldBeTrue();
        credential.ReceivedCalls().ShouldBeEmpty();
        sut.GetService<IAccessTokenProvider>().ShouldBeNull();
    }

    /// <summary>Pages current entries through native continuation and rejects cursor reuse across filters.</summary>
    /// <example><code>await ListAsync_NativeContinuation_ReadsOnlyRequestedMetadataPage();</code></example>
    [Fact]
    public async Task ListAsync_NativeContinuation_ReadsOnlyRequestedMetadataPage()
    {
        // Arrange
        var client = Substitute.For<SecretClient>();
        var pages = Substitute.For<AsyncPageable<SecretProperties>>();
        var first = Page<SecretProperties>.FromValues([Properties("shipping-a", "v1")], "native", Substitute.For<Response>());
        var second = Page<SecretProperties>.FromValues([Properties("shipping-b", "v3")], null, Substitute.For<Response>());
        pages.AsPages(null, 1).Returns(new[] { first }.ToAsyncEnumerable());
        pages.AsPages("native", 1).Returns(new[] { second }.ToAsyncEnumerable());
        client.GetPropertiesOfSecretsAsync(Arg.Any<CancellationToken>()).Returns(pages);
        var sut = new AzureKeyVaultSecretsProvider(client);

        // Act
        var start = await sut.ListAsync(new("Shipping", 1));
        var end = await sut.ListAsync(new("Shipping", 1, start.Value.ContinuationToken));
        var invalid = await sut.ListAsync(new("Other", 1, start.Value.ContinuationToken));

        // Assert
        start.Value.Items.Single().Name.ShouldBe("shipping-a");
        end.Value.Items.Single().Version.ShouldBe("v3");
        end.Value.ContinuationToken.ShouldBeNull();
        SecretFailure.Code(invalid).ShouldBe("SecretInvalidCursor");
        await client.DidNotReceive().GetSecretAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    /// <summary>History and deleted pages preserve native identifiers, state and deadlines without reading payloads.</summary>
    /// <example><code>await ListVersionsAsync_RetainedAndDeletedVersions_ReturnsMetadataOnly();</code></example>
    [Fact]
    public async Task ListVersionsAsync_RetainedAndDeletedVersions_ReturnsMetadataOnly()
    {
        // Arrange
        var client = Substitute.For<SecretClient>();
        var latest = Properties("shipping", "v2");
        latest.Enabled = false;
        var deletedAt = DateTimeOffset.UtcNow;
        var deleted = SecretModelFactory.DeletedSecret(latest, Marker, deletedOn: deletedAt, scheduledPurgeDate: deletedAt.AddDays(10));
        client.GetPropertiesOfSecretVersionsAsync("shipping", Arg.Any<CancellationToken>()).Returns(Pages(latest, Properties("shipping", "v1")));
        client.GetDeletedSecretsAsync(Arg.Any<CancellationToken>()).Returns(Pages(deleted));
        var sut = new AzureKeyVaultSecretsProvider(client);

        // Act
        var versions = await sut.ListVersionsAsync("shipping", new());
        var removed = await sut.ListAsync(new(Deleted: true));
        var metadata = await sut.GetInfoAsync("shipping");

        // Assert
        versions.Value.Items.Select(item => item.IsCurrent).ShouldBe([true, false]);
        metadata.Value.Version.ShouldBe("v2");
        metadata.Value.Enabled.ShouldBeFalse();
        removed.Value.Items.Single().DeletedAt.ShouldBe(deletedAt);
        removed.Value.Items.Single().RecoverUntil.ShouldBe(deletedAt.AddDays(10));
        JsonSerializer.Serialize(removed).ShouldNotContain(Marker);
        await client.DidNotReceive().GetSecretAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    /// <summary>An insert-only request must never become an unconditional vault write.</summary>
    /// <example><code>await SetAsync_InsertOnly_DoesNotRiskReplacingAnExistingValue();</code></example>
    [Fact]
    public async Task SetAsync_InsertOnly_DoesNotRiskReplacingAnExistingValue()
    {
        // Arrange
        var client = Substitute.For<SecretClient>();
        var collection = new ServiceCollection().AddSecrets(s => s.WithAzureKeyVault(client).AllowSecretOperations());
        using var services = collection.BuildServiceProvider();
        var sut = services.GetRequiredService<ISecretService>();

        // Act
        var result = await sut.SetAsync("shipping", Marker, expectedRevision: "");

        // Assert
        SecretFailure.Code(result).ShouldBe("SecretUnsupported");
        client.ReceivedCalls().ShouldBeEmpty();
    }

    /// <summary>Authorized binary writes and restores keep content type, disclosure policy, bytes and expiry intact.</summary>
    /// <example><code>await RestoreVersionAsync_BinarySecret_CopiesExactBytesAndClassification();</code></example>
    [Fact]
    public async Task RestoreVersionAsync_BinarySecret_CopiesExactBytesAndClassification()
    {
        // Arrange
        var bytes = new byte[] { 0, 0xff, 0x55 };
        var client = Substitute.For<SecretClient>();
        var expiry = DateTimeOffset.UtcNow.AddDays(10);
        var writes = new List<KeyVaultSecret>();
        client.SetSecretAsync(Arg.Any<KeyVaultSecret>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var sent = call.Arg<KeyVaultSecret>();
            var saved = Secret(sent.Name, $"v{writes.Count + 1}", sent.Value);
            saved.Properties.ContentType = sent.Properties.ContentType;
            saved.Properties.ExpiresOn = sent.Properties.ExpiresOn;
            saved.Properties.NotBefore = sent.Properties.NotBefore;
            foreach (var tag in sent.Properties.Tags)
            {
                saved.Properties.Tags.Add(tag);
            }

            writes.Add(saved);
            return Reply(saved);
        });
        client.GetSecretAsync("shipping", "v1", Arg.Any<CancellationToken>()).Returns(_ => Reply(writes.First()));
        client.GetSecretAsync("shipping", null, Arg.Any<CancellationToken>()).Returns(_ => Reply(writes.Last()));
        using var services = new ServiceCollection().AddSecrets(s => s.WithAzureKeyVault(client, true).AllowSecretOperations()).BuildServiceProvider();
        var sut = services.GetRequiredService<ISecretService>();

        // Act
        var first = await sut.SetAsync("shipping", bytes, "application/x-pkcs12", isSecret: false, expiresAt: expiry);
        writes.First().Properties.Tags["owner"] = "shipping";
        writes.First().Properties.NotBefore = expiry.AddDays(-12);
        var restored = await sut.RestoreVersionAsync("shipping", "v1");
        var read = await services.GetRequiredService<ISecretProvider>().GetBinaryAsync("shipping");

        // Assert
        first.Value.Version.ShouldBe("v1");
        restored.Value.Version.ShouldBe("v2");
        restored.Value.IsSecret.ShouldBeFalse();
        restored.Value.ExpiresAt.ShouldBe(expiry);
        restored.Value.ContentType.ShouldBe("application/x-pkcs12");
        writes.Last().Properties.Tags["file-encoding"].ShouldBe("base64");
        writes.Last().Properties.Tags["owner"].ShouldBe("shipping");
        writes.Last().Properties.NotBefore.ShouldBe(expiry.AddDays(-12));
        writes.Last().Value.ShouldBe(Convert.ToBase64String(bytes));
        read.Value.Reveal().ShouldBe(bytes);
        JsonSerializer.Serialize(restored).ShouldNotContain(writes.Last().Value);
    }

    /// <summary>Text stays literal while PFX and marked binary data decode exactly once.</summary>
    /// <example><code>await ReadAsync_EncodingMarkers_PreservesTextAndBinary("application/x-pkcs12", null, true);</code></example>
    [Theory]
    [InlineData(null, null, false)]
    [InlineData("application/x-pem-file", null, false)]
    [InlineData("application/x-pkcs12", null, true)]
    [InlineData("application/octet-stream", null, true)]
    [InlineData("application/custom", "base64", true)]
    public async Task ReadAsync_EncodingMarkers_PreservesTextAndBinary(string type, string encoding, bool binary)
    {
        // Arrange
        var client = Substitute.For<SecretClient>();
        var value = Secret("shipping", "v1", "WVE9PQ==");
        value.Properties.ContentType = type;
        if (encoding != null)
        {
            value.Properties.Tags["file-encoding"] = encoding;
        }

        client.GetSecretAsync("shipping", null, Arg.Any<CancellationToken>()).Returns(Reply(value));
        var sut = new AzureKeyVaultSecretsProvider(client);

        // Act
        var result = await sut.ReadAsync("shipping");

        // Assert
        result.Value.Info.IsBinary.ShouldBe(binary);
        result.Value.Info.IsSecret.ShouldBeTrue();
        Encoding.UTF8.GetString(result.Value.Reveal()).ShouldBe(binary ? "YQ==" : "WVE9PQ==");
    }

    /// <summary>Absent, untrusted or malformed classifications always redact.</summary>
    /// <example><code>await ReadAsync_ClassificationTag_DisclosesOnlyTrustedFalse("false", false, true);</code></example>
    [Theory]
    [InlineData(null, true, true)]
    [InlineData("false", false, true)]
    [InlineData("true", true, true)]
    [InlineData("false ", true, true)]
    [InlineData("false", true, false)]
    public async Task ReadAsync_ClassificationTag_DisclosesOnlyTrustedFalse(string tag, bool trusted, bool sensitive)
    {
        // Arrange
        var client = Substitute.For<SecretClient>();
        var value = Secret("shipping", "v1", Marker);
        if (tag != null)
        {
            value.Properties.Tags["bdk-is-secret"] = tag;
        }

        client.GetSecretAsync("shipping", null, Arg.Any<CancellationToken>()).Returns(Reply(value));
        var sut = new AzureKeyVaultSecretsProvider(client, trusted);

        // Act
        var result = await sut.ReadAsync("shipping");

        // Assert
        result.Value.Info.IsSecret.ShouldBe(sensitive);
        JsonSerializer.Serialize(result).ShouldNotContain(Marker);
    }

    /// <summary>The limit includes Base64 expansion and UTF-8 bytes before any write is issued.</summary>
    /// <example><code>await SetAsync_EncodedSizeLimit_RejectsOversizeWithoutMutation();</code></example>
    [Fact]
    public async Task SetAsync_EncodedSizeLimit_RejectsOversizeWithoutMutation()
    {
        // Arrange
        var client = Substitute.For<SecretClient>();
        client.SetSecretAsync(Arg.Any<KeyVaultSecret>(), Arg.Any<CancellationToken>()).Returns(call => Reply(call.Arg<KeyVaultSecret>()));
        var sut = new AzureKeyVaultSecretsProvider(client);
        var info = new SecretInfo("shipping", IsBinary: true);

        // Act
        var fits = await sut.SetAsync(new SecretRecord(info, new byte[19200]), null);
        var tooLarge = await sut.SetAsync(new SecretRecord(info, new byte[19201]), null);
        var text = await sut.SetAsync(SecretRecord.FromText("shipping", new string('é', 12801)), null);

        // Assert
        fits.IsSuccess.ShouldBeTrue();
        SecretFailure.Code(tooLarge).ShouldBe("SecretTooLarge");
        SecretFailure.Code(text).ShouldBe("SecretTooLarge");
        await client.Received(1).SetSecretAsync(Arg.Is<KeyVaultSecret>(s => s.Value.Length == 25 * 1024), Arg.Any<CancellationToken>());
    }

    /// <summary>Invalid input or an unusable current version never triggers an alternate lookup.</summary>
    /// <example><code>await ReadAsync_InvalidKeyOrCurrentValue_ReturnsBoundedFailures();</code></example>
    [Fact]
    public async Task ReadAsync_InvalidKeyOrCurrentValue_ReturnsBoundedFailures()
    {
        // Arrange
        var client = Substitute.For<SecretClient>();
        var malformed = Secret("invalid", "v2", "not-base64");
        malformed.Properties.ContentType = "application/x-pkcs12";
        var disabled = Secret("disabled", "v1", Marker);
        disabled.Properties.Enabled = false;
        var expired = Secret("expired", "v3", Marker);
        expired.Properties.ExpiresOn = DateTimeOffset.UtcNow.AddMinutes(-1);
        client.GetSecretAsync("invalid", null, Arg.Any<CancellationToken>()).Returns(Reply(malformed));
        client.GetSecretAsync("disabled", null, Arg.Any<CancellationToken>()).Returns(Reply(disabled));
        client.GetSecretAsync("expired", null, Arg.Any<CancellationToken>()).Returns(Reply(expired));
        var sut = new AzureKeyVaultSecretsProvider(client);

        // Act and assert
        SecretFailure.Code(await sut.ReadAsync("../escape")).ShouldBe("SecretInvalidName");
        SecretFailure.Code(await sut.ReadAsync("invalid")).ShouldBe("SecretInvalidEncoding");
        SecretFailure.Code(await sut.ReadAsync("disabled")).ShouldBe("SecretDisabled");
        SecretFailure.Code(await sut.ReadAsync("expired")).ShouldBe("SecretExpired");
        await client.Received(3).GetSecretAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Azure errors are classified without retaining remote messages.</summary>
    /// <example><code>await ReadAsync_RemoteFailure_ReturnsSanitizedCode(403, "SecretDenied");</code></example>
    [Theory]
    [InlineData(403, "SecretDenied")]
    [InlineData(404, "SecretMissing")]
    [InlineData(429, "SecretThrottled")]
    [InlineData(503, "SecretUnavailable")]
    public async Task ReadAsync_RemoteFailure_ReturnsSanitizedCode(int status, string code)
    {
        // Arrange
        var client = Substitute.For<SecretClient>();
        client.GetSecretAsync("shipping", null, Arg.Any<CancellationToken>()).ThrowsAsync(new RequestFailedException(status, Marker));
        var sut = new AzureKeyVaultSecretsProvider(client);

        // Act
        var result = await sut.ReadAsync("shipping");

        // Assert
        SecretFailure.Code(result).ShouldBe(code);
        JsonSerializer.Serialize(result).ShouldNotContain(Marker);
    }

    /// <summary>Recovery accepts a versionless list row only while it identifies the same deletion.</summary>
    /// <example><code>await RecoverAsync_DeletedListRevision_RecoversOnlySameDeletion(false);</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoverAsync_DeletedListRevision_RecoversOnlySameDeletion(bool deletedAgain)
    {
        // The list returns a base ID. Looking up the same deleted secret returns a versioned ID.
        var client = Substitute.For<SecretClient>();
        var when = DateTimeOffset.UtcNow.AddDays(-1);
        var properties = SecretModelFactory.SecretProperties(new Uri(Vault, "secrets/shipping"), Vault, "shipping", null);
        var listed = SecretModelFactory.DeletedSecret(properties, null, deletedOn: when, scheduledPurgeDate: when.AddDays(30));
        var current = deletedAgain ? when.AddMinutes(1) : when;
        var detail = SecretModelFactory.DeletedSecret(Properties("shipping", "v2"), Marker,
            deletedOn: current, scheduledPurgeDate: current.AddDays(30));
        client.GetDeletedSecretsAsync(Arg.Any<CancellationToken>()).Returns(Pages(listed));
        client.GetDeletedSecretAsync("shipping", Arg.Any<CancellationToken>()).Returns(Reply(detail));
        var recovery = Substitute.For<RecoverDeletedSecretOperation>();
        recovery.WaitForCompletionAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(Reply(Properties("shipping", "v2"))));
        client.StartRecoverDeletedSecretAsync("shipping", Arg.Any<CancellationToken>()).Returns(recovery);
        using var services = new ServiceCollection().AddSecrets(s => s.WithAzureKeyVault(client).AllowSecretOperations()).BuildServiceProvider();
        var sut = services.GetRequiredService<ISecretService>();

        var page = await sut.ListDeletedAsync();
        var revision = page.Value.Items.Single().Revision;
        revision.ShouldNotBeNullOrWhiteSpace();
        await client.DidNotReceive().GetDeletedSecretAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        var result = await sut.RecoverAsync("shipping", revision);

        if (deletedAgain)
        {
            SecretFailure.Code(result).ShouldBe("SecretConflict");
        }
        else
        {
            result.Value.Version.ShouldBe("v2");
        }

        await client.Received(deletedAgain ? 0 : 1).StartRecoverDeletedSecretAsync("shipping", Arg.Any<CancellationToken>());
    }

    /// <summary>Recovery stays pending until the native operation completes and never writes a replacement.</summary>
    /// <example><code>await RecoverAsync_PendingOperation_WaitsForNativeSuccess();</code></example>
    [Fact]
    public async Task RecoverAsync_PendingOperation_WaitsForNativeSuccess()
    {
        // Arrange
        var client = Substitute.For<SecretClient>();
        var recovery = Substitute.For<RecoverDeletedSecretOperation>();
        var completion = new TaskCompletionSource<Response<SecretProperties>>(TaskCreationOptions.RunContinuationsAsynchronously);
        recovery.WaitForCompletionAsync(Arg.Any<CancellationToken>()).Returns(new ValueTask<Response<SecretProperties>>(completion.Task));
        client.StartRecoverDeletedSecretAsync("shipping", Arg.Any<CancellationToken>()).Returns(recovery);
        client.StartRecoverDeletedSecretAsync("denied", Arg.Any<CancellationToken>()).ThrowsAsync(new RequestFailedException(403, Marker));
        using var services = new ServiceCollection().AddSecrets(s => s.WithAzureKeyVault(client).AllowSecretOperations()).BuildServiceProvider();
        var sut = services.GetRequiredService<ISecretService>();

        // Act
        var pending = sut.RecoverAsync("shipping");
        pending.IsCompleted.ShouldBeFalse();
        completion.SetResult(Reply(Properties("shipping", "v3")));
        var recovered = await pending;
        var denied = await sut.RecoverAsync("denied");

        // Assert
        recovered.Value.Version.ShouldBe("v3");
        SecretFailure.Code(denied).ShouldBe("SecretDenied");
        JsonSerializer.Serialize(recovered).ShouldNotContain(Marker);
        await client.DidNotReceive().SetSecretAsync(Arg.Any<KeyVaultSecret>(), Arg.Any<CancellationToken>());
        await client.DidNotReceive().PurgeDeletedSecretAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Soft delete awaits the vault's recovery deadline and never purges the name.</summary>
    /// <example><code>await DeleteAsync_PendingOperation_WaitsForVaultRetentionMetadata();</code></example>
    [Fact]
    public async Task DeleteAsync_PendingOperation_WaitsForVaultRetentionMetadata()
    {
        // Arrange
        var client = Substitute.For<SecretClient>();
        var deletion = Substitute.For<DeleteSecretOperation>();
        var completion = new TaskCompletionSource<Response<DeletedSecret>>(TaskCreationOptions.RunContinuationsAsynchronously);
        deletion.WaitForCompletionAsync(Arg.Any<CancellationToken>()).Returns(new ValueTask<Response<DeletedSecret>>(completion.Task));
        client.StartDeleteSecretAsync("shipping", Arg.Any<CancellationToken>()).Returns(deletion);
        var deadline = DateTimeOffset.UtcNow.AddDays(15);
        var sut = new AzureKeyVaultSecretsProvider(client);

        // Act
        var pending = sut.ChangeAsync("shipping", SecretOperation.Delete, null, null);
        pending.IsCompleted.ShouldBeFalse();
        completion.SetResult(Reply(SecretModelFactory.DeletedSecret(Properties("shipping", "v2"), Marker, scheduledPurgeDate: deadline)));
        var result = await pending;

        // Assert
        result.Value.RecoverUntil.ShouldBe(deadline);
        JsonSerializer.Serialize(result).ShouldNotContain(Marker);
        await client.DidNotReceive().PurgeDeletedSecretAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Enabling a disabled secret uses current metadata and honors stale revision checks.</summary>
    /// <example><code>await ChangeAsync_DisabledVersion_ReenablesWithoutFetchingTheValue();</code></example>
    [Fact]
    public async Task ChangeAsync_DisabledVersion_ReenablesWithoutFetchingTheValue()
    {
        // Arrange
        var client = Substitute.For<SecretClient>();
        var current = Properties("shipping", "v2");
        current.Enabled = false;
        client.GetPropertiesOfSecretVersionsAsync("shipping", Arg.Any<CancellationToken>()).Returns(Pages(current));
        client.UpdateSecretPropertiesAsync(Arg.Any<SecretProperties>(), Arg.Any<CancellationToken>()).Returns(call => Reply(call.Arg<SecretProperties>()));
        var sut = new AzureKeyVaultSecretsProvider(client);

        // Act
        var stale = await sut.ChangeAsync("shipping", SecretOperation.Disable, null, "stale");
        var enabled = await sut.ChangeAsync("shipping", SecretOperation.Enable, null, null);

        // Assert
        SecretFailure.Code(stale).ShouldBe("SecretConflict");
        enabled.Value.Enabled.ShouldBeTrue();
        await client.Received(1).UpdateSecretPropertiesAsync(Arg.Is<SecretProperties>(p => p.Version == "v2" && p.Enabled == true), Arg.Any<CancellationToken>());
        await client.DidNotReceive().GetSecretAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Reachability probes never list the vault, fetch a key or call the credential.</summary>
    /// <example><code>await CheckHealthAsync_ReachableVault_UsesAnonymousHealthEndpoint();</code></example>
    [Fact]
    public async Task CheckHealthAsync_ReachableVault_UsesAnonymousHealthEndpoint()
    {
        // Arrange
        var credential = Substitute.For<TokenCredential>();
        using var http = new HttpClient(new HealthHandler());
        var sut = new AzureKeyVaultSecretsProvider(new SecretClient(Vault, credential), healthClient: http);

        // Act
        var result = await sut.CheckHealthAsync();

        // Assert
        result.IsSuccess.ShouldBeTrue();
        credential.ReceivedCalls().ShouldBeEmpty();
    }

    /// <summary>Direct vault storage has no application encryption key and never sends arbitrary strings to Azure.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~EncryptAsync_DirectVault</code></example>
    [Fact]
    [Trait("Feature", "SecretsEncryption")]
    public async Task EncryptAsync_DirectVault_LeavesClientIdle()
    {
        var client = Substitute.For<SecretClient>();
        using var services = new ServiceCollection().AddSecrets(s => s.WithAzureKeyVault(client)).BuildServiceProvider();
        var sut = services.GetRequiredService<ISecretEncryptionService>();

        SecretFailure.Code(await sut.EncryptAsync(Marker, "reference")).ShouldBe("SecretUnsupported");
        SecretFailure.Code(await sut.DecryptAsync(Marker, "reference")).ShouldBe("SecretUnsupported");
        services.GetService<IEncryptionKeyProvider>().ShouldBeNull();
        typeof(AzureKeyVaultSecretsProvider).Assembly.GetExportedTypes()
            .Any(type => typeof(IEncryptionKeyProvider).IsAssignableFrom(type)).ShouldBeFalse();
        client.ReceivedCalls().ShouldBeEmpty();
    }

    /// <summary>A pinned version stays fixed while the certificate worker polls the current version.</summary>
    /// <example><code>await GetAsync_VaultCertificate_UsesRequestedVersionAndSchedulesOnlyUnpinnedSources("pinned");</code></example>
    [Theory]
    [InlineData("pinned")]
    [InlineData(null)]
    public async Task GetAsync_VaultCertificate_UsesRequestedVersionAndSchedulesOnlyUnpinnedSources(string version)
    {
        // Arrange
        var client = Substitute.For<CertificateClient>();
        client.DownloadCertificateAsync(Arg.Any<DownloadCertificateOptions>(), Arg.Any<CancellationToken>()).Returns(_ => Reply(Generate()));
        var collection = new ServiceCollection();
        collection.AddCertificates(c => c.Add("client", b => b.FromAzureKeyVault(client, "shipping", version).RequirePrivateKey().OnDemand()));
        using var services = collection.BuildServiceProvider();
        var sut = services.GetRequiredService<ICertificateProvider>();

        // Act
        using var lease = await sut.GetRequiredAsync("client");
        var status = services.GetRequiredService<ICertificateStatusProvider>().GetStatus("client").Value;

        // Assert
        lease.HasPrivateKey.ShouldBeTrue();
        status.Source.ShouldBe("AzureKeyVault");
        status.NextCheckAt.HasValue.ShouldBe(version == null);
        await client.Received(1).DownloadCertificateAsync(Arg.Is<DownloadCertificateOptions>(o =>
            o.CertificateName == "shipping" && o.Version == version && o.KeyStorageFlags == X509KeyStorageFlags.EphemeralKeySet),
            Arg.Any<CancellationToken>());
        services.GetService<ISecretProvider>().ShouldBeNull();
        services.GetService<IAccessTokenProvider>().ShouldBeNull();
    }

    /// <summary>A non-exportable private key cannot satisfy private operations even when the certificate is valid.</summary>
    /// <example><code>await LoadAsync_PublicMaterialOnly_RejectsPrivateOperation();</code></example>
    [Fact]
    public async Task LoadAsync_PublicMaterialOnly_RejectsPrivateOperation()
    {
        // Arrange
        using var generated = Generate();
        var client = Substitute.For<CertificateClient>();
        using var publicOnly = X509CertificateLoader.LoadCertificate(generated.RawData);
        client.DownloadCertificateAsync(Arg.Any<DownloadCertificateOptions>(), Arg.Any<CancellationToken>()).Returns(Reply(publicOnly));
        var sut = new KeyVaultCertificateSource(client, requirePrivateKey: true);

        // Act
        var result = await sut.LoadAsync("shipping");

        // Assert
        result.IsFailure.ShouldBeTrue();
        result.Value.ShouldBeNull();
        result.Errors.OfType<IntegrationError>().Single().Code.ShouldBe("CertificatePrivateKeyMissing");
    }

    /// <summary>A public-only lookup requires no access to the private backing secret.</summary>
    /// <example><code>await LoadAsync_PublicOnlyPin_ReadsOnlyPublicCertificate();</code></example>
    [Fact]
    public async Task LoadAsync_PublicOnlyPin_ReadsOnlyPublicCertificate()
    {
        // Arrange
        using var generated = Generate();
        var client = Substitute.For<CertificateClient>();
        client.GetCertificateVersionAsync("shipping", "v2", Arg.Any<CancellationToken>())
            .Returns(Reply(CertificateModelFactory.KeyVaultCertificate(new CertificateProperties("shipping"), cer: generated.RawData)));
        var sut = new KeyVaultCertificateSource(client, "v2", false);

        // Act
        using var result = (await sut.LoadAsync("shipping")).Value;

        // Assert
        result.HasPrivateKey.ShouldBeFalse();
        result.Thumbprint.ShouldBe(generated.Thumbprint);
        await client.DidNotReceive().DownloadCertificateAsync(Arg.Any<DownloadCertificateOptions>(), Arg.Any<CancellationToken>());
    }

    private static X509Certificate2 Generate()
    {
        using var key = ECDsa.Create();
        var request = new CertificateRequest("CN=shipping", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(60));
    }

    private static IConfiguration Settings(params (string Name, string Value)[] entries) =>
        new ConfigurationBuilder().AddInMemoryCollection(entries.ToDictionary(p => p.Name, p => p.Value)).Build();

    private static SecretProperties Properties(string name, string version) =>
        SecretModelFactory.SecretProperties(new Uri(Vault, $"secrets/{name}/{version}"), Vault, name, version);

    private static KeyVaultSecret Secret(string name, string version, string value) =>
        SecretModelFactory.KeyVaultSecret(Properties(name, version), value);

    private static Response<T> Reply<T>(T model) => Response.FromValue(model, null);

    private static AsyncPageable<T> Pages<T>(params T[] items) where T : notnull =>
        AsyncPageable<T>.FromPages([Page<T>.FromValues(items, null, Substitute.For<Response>())]);

    private sealed class ControlledIdentity(IConfiguration settings, TokenCredential credential, List<string> selections)
        : AzureCredentialOptions(settings)
    {
        protected override TokenCredential CreateManagedIdentity(string clientId)
        {
            selections.Add("ManagedIdentity" + clientId);
            return credential;
        }

        protected override TokenCredential CreateWorkloadIdentity()
        {
            selections.Add("WorkloadIdentity");
            return credential;
        }
    }

    private sealed class HealthHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Method.ShouldBe(HttpMethod.Get);
            request.RequestUri.ShouldBe(new Uri(Vault, "/healthstatus"));
            request.Headers.Authorization.ShouldBeNull();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
