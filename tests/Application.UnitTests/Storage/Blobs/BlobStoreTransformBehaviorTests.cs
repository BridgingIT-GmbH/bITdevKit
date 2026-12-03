// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.UnitTests.Storage;

using System.Text;
using Application.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Verifies Blob Storage transforms and their configuration.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~BlobStoreTransformBehaviorTests</code></example>
[UnitTest("Application")]
public sealed class BlobStoreTransformBehaviorTests
{
    [Theory]
    [InlineData("0")]
    [InlineData(2)]
    public async Task CompressionBehavior_WhenDecompressedContentExceedsStoredLength_ReturnsIntegrityError(object storedLength)
    {
        var key = new BlobKey("reports", "compressed");
        using var compressed = new MemoryStream();
        using (var gzip = new System.IO.Compression.GZipStream(compressed, System.IO.Compression.CompressionMode.Compress, leaveOpen: true))
        {
            gzip.Write([1, 2, 3]);
        }

        compressed.Position = 0;
        var provider = new InMemoryBlobStoreProvider();
        var uploaded = await provider.UploadAsync(new()
        {
            Key = key,
            Content = compressed,
            TransformMetadata = new()
            {
                [BlobBehaviorTransform.CompressionAlgorithmKey] = "gzip",
                [BlobBehaviorTransform.CompressionLengthKey] = storedLength
            }
        });
        uploaded.IsSuccess.ShouldBeTrue();
        var sut = new CompressionBlobStoreClientBehavior(new BlobStoreClient("InMemory", provider));

        var result = await sut.DownloadAsync(key);

        result.HasError<BlobStoreIntegrityError>().ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransformBehavior_WithUnsupportedProperties_FailsBeforeReadingProvider(bool encrypt)
    {
        var inner = Substitute.For<IBlobStoreClient>();
        IBlobStoreClient sut = encrypt
            ? new EncryptionBlobStoreClientBehavior(inner, new DictionaryEncryptionKeyProvider("key", new Dictionary<string, byte[]> { ["key"] = CreateKey() }))
            : new CompressionBlobStoreClientBehavior(inner);
        var result = await sut.UpdatePropertiesAsync(new() { Key = new("reports", "invalid"), Properties = new() { ["bad"] = new object() } });
        result.HasError<BlobStoreValidationError>().ShouldBeTrue();
        await inner.DidNotReceiveWithAnyArgs().GetPropertiesAsync(null, CancellationToken.None);
    }

    [Theory]
    [InlineData("compression", false)]
    [InlineData("compression", true)]
    [InlineData("encryption", false)]
    [InlineData("encryption", true)]
    [InlineData("content-type", false)]
    [InlineData("content-type", true)]
    [InlineData("combined", false)]
    [InlineData("combined", true)]
    public async Task UploadAsync_ThroughTransforms_PreservesWholeItemVersionCondition(string transform, bool stale)
    {
        // Arrange
        var key = new BlobKey("reports", "conditional.txt");
        var provider = new InMemoryBlobStoreProvider();
        var inner = new BlobStoreClient(InMemoryBlobStoreProvider.ProviderName, provider);
        var keys = new DictionaryEncryptionKeyProvider("unit-key", new Dictionary<string, byte[]> { ["unit-key"] = CreateKey() });
        IBlobStoreClient sut = transform switch
        {
            "compression" => new CompressionBlobStoreClientBehavior(inner),
            "encryption" => new EncryptionBlobStoreClientBehavior(inner, keys),
            "content-type" => new ContentTypeDetectionBlobStoreClientBehavior(inner),
            _ => new ContentTypeDetectionBlobStoreClientBehavior(new CompressionBlobStoreClientBehavior(new EncryptionBlobStoreClientBehavior(inner, keys)))
        };
        var original = await sut.UploadAsync(new()
        {
            Key = key,
            Content = new MemoryStream(Encoding.UTF8.GetBytes("original"))
        });
        original.IsSuccess.ShouldBeTrue();
        var current = await sut.UpdatePropertiesAsync(new()
        {
            Key = key,
            IfMatchETag = original.Value.ETag,
            ContentType = ContentType.TXT,
            Properties = new() { ["reviewed"] = true }
        });
        current.IsSuccess.ShouldBeTrue();
        var before = await provider.GetPropertiesAsync(key);

        // Act
        var result = await sut.UploadAsync(new()
        {
            Key = key,
            Content = new MemoryStream(Encoding.UTF8.GetBytes("replacement")),
            IfMatchETag = stale ? original.Value.ETag : current.Value.ETag
        });
        var downloaded = await sut.DownloadAsync(key);
        var after = await provider.GetPropertiesAsync(key);

        // Assert
        result.IsSuccess.ShouldBe(!stale);
        downloaded.IsSuccess.ShouldBeTrue();
        await using var download = downloaded.Value;
        using var reader = new StreamReader(download.Content, Encoding.UTF8);
        (await reader.ReadToEndAsync()).ShouldBe(stale ? "original" : "replacement");
        if (stale)
        {
            result.HasError<BlobStoreConflictError>().ShouldBeTrue();
            after.Value.ETag.ShouldBe(before.Value.ETag);
            after.Value.ContentHash.ShouldBe(before.Value.ContentHash);
            after.Value.Length.ShouldBe(before.Value.Length);
            download.Info.Properties.Get<bool>("reviewed").ShouldBeTrue();
        }
        else
        {
            result.Value.ETag.ShouldNotBe(current.Value.ETag);
            download.Info.ETag.ShouldBe(result.Value.ETag);
        }
    }

    [Fact]
    public async Task CompressionBehavior_WithUploadAndDownload_RoundtripsLogicalContentAndScrubsMetadata()
    {
        // Arrange
        var key = new BlobKey("reports", "compressed.txt");
        var source = Encoding.UTF8.GetBytes(new string('a', 4096));
        var expectedHash = $"{BlobContentHash.Prefix}{HashHelper.ComputeSha256(source)}";
        var provider = new InMemoryBlobStoreProvider();
        var inner = new BlobStoreClient(InMemoryBlobStoreProvider.ProviderName, provider);
        var sut = new CompressionBlobStoreClientBehavior(inner);

        // Act
        var upload = await sut.UploadAsync(new BlobUpload
        {
            Key = key,
            Content = new MemoryStream(source),
            ContentType = ContentType.TXT,
            ExpectedContentHash = expectedHash,
            Properties = new PropertyBag { ["source"] = "unit-test" }
        });
        var rawProperties = await provider.GetPropertiesAsync(key);
        var rawDownload = await provider.DownloadAsync(key);
        var download = await sut.DownloadAsync(key);

        // Assert
        upload.IsSuccess.ShouldBeTrue();
        upload.Value.Length.ShouldBe(source.Length);
        upload.Value.ContentType.ShouldBe(ContentType.TXT);
        upload.Value.ContentHash.ShouldBe(expectedHash);
        upload.Value.Properties.Contains("bdk_compression_algorithm").ShouldBeFalse();

        rawProperties.Value.ContentType.ShouldBe(ContentType.BIN);
        rawProperties.Value.TransformMetadata.Contains("bdk_compression_algorithm").ShouldBeTrue();
        rawProperties.Value.TransformMetadata.Get<string>("bdk_compression_content_hash").ShouldBe(expectedHash);

        await using (rawDownload.Value)
        {
            using var rawBuffer = new MemoryStream();
            await rawDownload.Value.Content.CopyToAsync(rawBuffer);
            rawBuffer.ToArray().SequenceEqual(source).ShouldBeFalse();
        }

        await using (download.Value)
        {
            using var buffer = new MemoryStream();
            await download.Value.Content.CopyToAsync(buffer);
            buffer.ToArray().ShouldBe(source);
            download.Value.Info.Length.ShouldBe(source.Length);
            download.Value.Info.ContentType.ShouldBe(ContentType.TXT);
            download.Value.Info.ContentHash.ShouldBe(expectedHash);
            download.Value.Info.Properties.Get<string>("source").ShouldBe("unit-test");
            download.Value.Info.Properties.Keys.Any(key => key.StartsWith("bdk_compression", StringComparison.OrdinalIgnoreCase)).ShouldBeFalse();
        }
    }

    [Fact]
    public async Task EncryptionBehavior_WithUploadAndDownload_RoundtripsLogicalContentAndScrubsMetadata()
    {
        // Arrange
        var key = new BlobKey("reports", "encrypted.txt");
        var source = Encoding.UTF8.GetBytes("sensitive content");
        var expectedHash = $"{BlobContentHash.Prefix}{HashHelper.ComputeSha256(source)}";
        var provider = new InMemoryBlobStoreProvider();
        var inner = new BlobStoreClient(InMemoryBlobStoreProvider.ProviderName, provider);
        var keyProvider = new DictionaryEncryptionKeyProvider(
            "unit-key",
            new Dictionary<string, byte[]> { ["unit-key"] = CreateKey() });
        var sut = new EncryptionBlobStoreClientBehavior(inner, keyProvider);

        // Act
        var upload = await sut.UploadAsync(new BlobUpload
        {
            Key = key,
            Content = new MemoryStream(source),
            ContentType = ContentType.TXT,
            ExpectedContentHash = expectedHash,
            Properties = new PropertyBag { ["source"] = "unit-test" }
        });
        var rawProperties = await provider.GetPropertiesAsync(key);
        var rawDownload = await provider.DownloadAsync(key);
        var download = await sut.DownloadAsync(key);

        // Assert
        upload.IsSuccess.ShouldBeTrue();
        upload.Value.Length.ShouldBe(source.Length);
        upload.Value.ContentType.ShouldBe(ContentType.TXT);
        upload.Value.ContentHash.ShouldBe(expectedHash);
        upload.Value.Properties.Contains("bdk_encryption_algorithm").ShouldBeFalse();

        rawProperties.Value.ContentType.ShouldBe(ContentType.BIN);
        rawProperties.Value.TransformMetadata.Contains("bdk_encryption_algorithm").ShouldBeTrue();
        rawProperties.Value.TransformMetadata.Get<string>("bdk_encryption_content_hash").ShouldBe(expectedHash);
        rawProperties.Value.TransformMetadata.Get<string>("bdk_encryption_key_id").ShouldBe("unit-key");

        await using (rawDownload.Value)
        {
            using var rawBuffer = new MemoryStream();
            await rawDownload.Value.Content.CopyToAsync(rawBuffer);
            rawBuffer.ToArray().SequenceEqual(source).ShouldBeFalse();
        }

        await using (download.Value)
        {
            using var buffer = new MemoryStream();
            await download.Value.Content.CopyToAsync(buffer);
            buffer.ToArray().ShouldBe(source);
            download.Value.Info.Length.ShouldBe(source.Length);
            download.Value.Info.ContentType.ShouldBe(ContentType.TXT);
            download.Value.Info.ContentHash.ShouldBe(expectedHash);
            download.Value.Info.Properties.Get<string>("source").ShouldBe("unit-test");
            download.Value.Info.Properties.Keys.Any(key => key.StartsWith("bdk_encryption", StringComparison.OrdinalIgnoreCase)).ShouldBeFalse();
        }
    }

    [Fact]
    public async Task CompressionAndEncryptionBehaviors_WithRegistration_RoundtripInConfiguredOrder()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddSingleton<IEncryptionKeyProvider>(new DictionaryEncryptionKeyProvider(
            "unit-key",
            new Dictionary<string, byte[]> { ["unit-key"] = CreateKey() }));
        services.AddBlobStorage()
            .WithCompressionBehavior()
            .WithEncryptionBehavior()
            .WithInMemoryClient("reports");
        using var serviceProvider = services.BuildServiceProvider();
        var client = serviceProvider.GetRequiredService<IBlobStoreClientFactory>().CreateClient("reports");
        var key = new BlobKey("reports", "secure-compressed.txt");
        var source = Encoding.UTF8.GetBytes(new string('z', 2048));

        // Act
        var upload = await client.UploadAsync(new BlobUpload
        {
            Key = key,
            Content = new MemoryStream(source),
            ContentType = ContentType.TXT
        });
        var download = await client.DownloadAsync(key);

        // Assert
        upload.IsSuccess.ShouldBeTrue();
        upload.Value.ContentType.ShouldBe(ContentType.TXT);
        upload.Value.Properties.Keys.Any(key => key.StartsWith("bdk", StringComparison.OrdinalIgnoreCase)).ShouldBeFalse();

        await using (download.Value)
        {
            using var buffer = new MemoryStream();
            await download.Value.Content.CopyToAsync(buffer);
            buffer.ToArray().ShouldBe(source);
            download.Value.Info.ContentType.ShouldBe(ContentType.TXT);
            download.Value.Info.Properties.Keys.Any(key => key.StartsWith("bdk", StringComparison.OrdinalIgnoreCase)).ShouldBeFalse();
        }
    }

    [Fact]
    public async Task EncryptionBehavior_AfterActiveKeyRotation_UsesStoredKeyForExistingBlob()
    {
        // Arrange
        var key = new BlobKey("reports", "rotated.txt");
        var oldKey = CreateKey();
        var newKey = EncryptionHelper.GenerateAesKey();
        var provider = new InMemoryBlobStoreProvider();
        var inner = new BlobStoreClient(InMemoryBlobStoreProvider.ProviderName, provider);
        var writer = new EncryptionBlobStoreClientBehavior(
            inner,
            new DictionaryEncryptionKeyProvider(
                "old",
                new Dictionary<string, byte[]> { ["old"] = oldKey }));
        await writer.UploadAsync(new BlobUpload
        {
            Key = key,
            Content = new MemoryStream(Encoding.UTF8.GetBytes("encrypted before rotation"))
        });
        var reader = new EncryptionBlobStoreClientBehavior(
            inner,
            new DictionaryEncryptionKeyProvider(
                "new",
                new Dictionary<string, byte[]> { ["old"] = oldKey, ["new"] = newKey }));

        // Act
        var result = await reader.DownloadAsync(key);

        // Assert
        result.IsSuccess.ShouldBeTrue(string.Join(Environment.NewLine, result.Errors.Select(e => e.Message)));
        await using (result.Value)
        using (var text = new StreamReader(result.Value.Content, Encoding.UTF8, leaveOpen: true))
        {
            (await text.ReadToEndAsync()).ShouldBe("encrypted before rotation");
        }
    }

    [Fact]
    public async Task CompressionBehavior_WithExpectedHashMismatch_ReturnsIntegrityFailureWithoutCommit()
    {
        // Arrange
        var key = new BlobKey("reports", "mismatch.txt");
        var provider = new InMemoryBlobStoreProvider();
        var inner = new BlobStoreClient(InMemoryBlobStoreProvider.ProviderName, provider);
        var sut = new CompressionBlobStoreClientBehavior(inner);

        // Act
        var result = await sut.UploadAsync(new BlobUpload
        {
            Key = key,
            Content = new MemoryStream(Encoding.UTF8.GetBytes("actual")),
            ExpectedContentHash = $"{BlobContentHash.Prefix}{new string('0', 64)}"
        });
        var exists = await provider.ExistsAsync(key);

        // Assert
        result.IsFailure.ShouldBeTrue();
        result.HasError<BlobStoreIntegrityError>().ShouldBeTrue();
        exists.Value.ShouldBeFalse();
    }

    [Fact]
    public async Task CompressionBehavior_WithPropertyUpdate_PreservesInternalMetadataAndReadability()
    {
        // Arrange
        var key = new BlobKey("reports", "updated.txt");
        var source = Encoding.UTF8.GetBytes("content");
        var provider = new InMemoryBlobStoreProvider();
        var inner = new BlobStoreClient(InMemoryBlobStoreProvider.ProviderName, provider);
        var sut = new CompressionBlobStoreClientBehavior(inner);
        await sut.UploadAsync(new BlobUpload
        {
            Key = key,
            Content = new MemoryStream(source),
            ContentType = ContentType.TXT
        });

        // Act
        var update = await sut.UpdatePropertiesAsync(new BlobPropertiesUpdate
        {
            Key = key,
            ContentType = ContentType.JSON,
            Properties = new PropertyBag { ["reviewed"] = true }
        });
        var rawProperties = await provider.GetPropertiesAsync(key);
        var download = await sut.DownloadAsync(key);

        // Assert
        update.IsSuccess.ShouldBeTrue();
        update.Value.ContentType.ShouldBe(ContentType.JSON);
        update.Value.Properties.Get<bool>("reviewed").ShouldBeTrue();
        update.Value.Properties.Contains("bdk_compression_algorithm").ShouldBeFalse();
        rawProperties.Value.TransformMetadata.Contains("bdk_compression_algorithm").ShouldBeTrue();

        await using (download.Value)
        {
            using var buffer = new MemoryStream();
            await download.Value.Content.CopyToAsync(buffer);
            buffer.ToArray().ShouldBe(source);
            download.Value.Info.ContentType.ShouldBe(ContentType.JSON);
            download.Value.Info.Properties.Get<bool>("reviewed").ShouldBeTrue();
        }
    }

    [Fact]
    public async Task TransformedProperties_WithClearPreserveAndFormerReservedNames_RemainIndependent()
    {
        var provider = new InMemoryBlobStoreProvider();
        var inner = new BlobStoreClient(InMemoryBlobStoreProvider.ProviderName, provider);
        var keys = new DictionaryEncryptionKeyProvider("key", new Dictionary<string, byte[]> { ["key"] = CreateKey() });
        IBlobStoreClient sut = new CompressionBlobStoreClientBehavior(new EncryptionBlobStoreClientBehavior(inner, keys));
        var key = new BlobKey("reports", "independent");
        var source = Encoding.UTF8.GetBytes(new string('a', 1024));
        var upload = await sut.UploadAsync(new() { Key = key, Content = new MemoryStream(source), Properties = new() { ["bdk_encryption_algorithm"] = "user-value" } });
        upload.IsSuccess.ShouldBeTrue();
        upload.Value.Properties.Get<string>("bdk_encryption_algorithm").ShouldBe("user-value");
        (await sut.UpdatePropertiesAsync(new() { Key = key })).Value.Properties.Get<string>("bdk_encryption_algorithm").ShouldBe("user-value");
        (await sut.UpdatePropertiesAsync(new() { Key = key, Properties = new() })).Value.Properties.Count.ShouldBe(0);
        (await provider.GetPropertiesAsync(key)).Value.TransformMetadata.Count.ShouldBeGreaterThan(0);
        var page = await sut.ListPageAsync(new() { Container = key.Container, Prefix = key.Name });
        page.Value.Items.Single().Properties.Count.ShouldBe(0);
        var batch = await sut.DownloadBytesManyAsync([key, key]);
        batch.IsSuccess.ShouldBeTrue();
        batch.Value.ShouldAllBe(item => item.Result.Value.Bytes.SequenceEqual(source));
        var read = await sut.DownloadAsync(key);
        read.IsSuccess.ShouldBeTrue();
        await using var download = read.Value;
        using var buffer = new MemoryStream();
        await download.Content.CopyToAsync(buffer);
        buffer.ToArray().ShouldBe(source);
        download.Info.Properties.Count.ShouldBe(0);
        System.Text.Json.JsonSerializer.Serialize(download.Info).ShouldNotContain("TransformMetadata");
        (await inner.UploadAsync(new() { Key = key, Content = new MemoryStream([7]) })).IsSuccess.ShouldBeTrue();
        (await provider.GetPropertiesAsync(key)).Value.TransformMetadata.Count.ShouldBe(0);
    }

    /// <summary>Verifies rotation and the write switch with appsettings keys and a shared blob provider.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~EncryptionBehavior_ConfiguredRotation</code></example>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task EncryptionBehavior_ConfiguredRotation_PreservesHistoricalReads(bool enabled, bool fluent)
    {
        var provider = new InMemoryBlobStoreProvider();
        var key = new BlobKey("reports", "old.txt");
        var oldSecret = Convert.ToBase64String(EncryptionHelper.GenerateAesKey());
        var newSecret = Convert.ToBase64String(EncryptionHelper.GenerateAesKey());
        using var before = CreateServices("old", true);
        var writer = before.GetRequiredService<IBlobStoreClientFactory>().CreateClient("reports");
        using var original = new MemoryStream("before rotation"u8.ToArray());
        (await writer.UploadAsync(new() { Key = key, Content = original })).IsSuccess.ShouldBeTrue();

        using var after = CreateServices("new", enabled);
        var sut = after.GetRequiredService<IBlobStoreClientFactory>().CreateClient("reports");
        var downloaded = await sut.DownloadAsync(key);
        downloaded.IsSuccess.ShouldBeTrue();
        await using var blob = downloaded.Value;
        using var reader = new StreamReader(blob.Content, leaveOpen: true);
        (await reader.ReadToEndAsync()).ShouldBe("before rotation");

        var newBlob = new BlobKey("reports", "new.txt");
        using var next = new MemoryStream("after rotation"u8.ToArray());
        (await sut.UploadAsync(new() { Key = newBlob, Content = next })).IsSuccess.ShouldBeTrue();
        var raw = await provider.GetPropertiesAsync(newBlob);
        (raw.Value.TransformMetadata?.Get<string>("bdk_encryption_key_id")).ShouldBe(enabled ? "new" : null);

        ServiceProvider CreateServices(string activeKeyId, bool encryptWrites)
        {
            var settings = new Dictionary<string, string>
            {
                ["BlobStorage:Encryption:Enabled"] = (fluent ? !encryptWrites : encryptWrites).ToString(),
                ["BlobStorage:Encryption:ActiveKeyId"] = activeKeyId,
                ["BlobStorage:Encryption:Keys:old"] = oldSecret
            };
            if (activeKeyId == "new") settings["BlobStorage:Encryption:Keys:new"] = newSecret;
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            var services = new ServiceCollection();
            var storage = services.AddBlobStorage(configuration: configuration);
            if (fluent)
            {
                services.AddSingleton<IEncryptionKeyProvider>(new DictionaryEncryptionKeyProvider(
                    "other-feature", new Dictionary<string, byte[]> { ["other-feature"] = EncryptionHelper.GenerateAesKey() }));
                var keys = new Dictionary<string, byte[]> { ["old"] = Convert.FromBase64String(oldSecret) };
                if (activeKeyId == "new") keys["new"] = Convert.FromBase64String(newSecret);
                storage.WithEncryptionBehavior(encryptWrites, activeKeyId, keys);
            }
            else
            {
                storage.WithEncryptionBehavior();
            }

            storage.WithClient("reports", _ => provider);
            return services.BuildServiceProvider();
        }
    }

    private static byte[] CreateKey() =>
        Enumerable.Range(1, 32).Select(value => (byte)value).ToArray();
}
