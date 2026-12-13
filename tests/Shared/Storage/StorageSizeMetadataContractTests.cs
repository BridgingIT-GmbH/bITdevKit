// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Shared.Storage;

using System.Text;
using Application.Storage;
using Common;
using Shouldly;

/// <summary>Exercises persisted size metadata through existing provider contract fixtures.</summary>
/// <example><code>await StorageSizeMetadataContractTests.VerifyDocumentAsync(provider, "combined");</code></example>
public static class StorageSizeMetadataContractTests
{
    /// <summary>Checks transformed writes, metadata updates, replacement, conditional failure, and deletion.</summary>
    /// <example><code>await StorageSizeMetadataContractTests.VerifyDocumentAsync(provider, "compression");</code></example>
    public static async Task VerifyDocumentAsync(IDocumentStoreProvider provider, string mode)
    {
        var transforms = mode switch
        {
            "compression" => new IDocumentPayloadTransform[] { new CompressionDocumentPayloadTransform() },
            "encryption" => [new EncryptionDocumentPayloadTransform(Keys())],
            "combined" => [new CompressionDocumentPayloadTransform(), new EncryptionDocumentPayloadTransform(Keys())],
            _ => []
        };
        var sut = new DocumentStoreClient<SizeDocument>(provider, transforms: transforms);
        var key = new DocumentKey("sizes", Guid.NewGuid().ToString("N"));
        var value = new SizeDocument { Text = new string('a', 8192) };
        using var serialized = new MemoryStream();
        new SystemTextJsonSerializer().Serialize(value, serialized);
        var write = await sut.UpsertAsync(key, value);
        Success(write);
        var original = write.Value;
        original.ContentLength.ShouldBe(serialized.Length);
        original.StoredContentLength.ShouldBeGreaterThan(0);
        var raw = await provider.GetAsync(DocumentTypeIdentity.For<SizeDocument>(), key, DateTimeOffset.UtcNow);
        Success(raw);
        raw.Value.StoredContentLength.ShouldBe(raw.Value.Content.LongLength);
        raw.Value.ContentLength.ShouldBe(original.ContentLength);
        var metadata = await sut.UpdatePropertiesAsync(new(key) { Properties = new() { ["label"] = "changed" }, Expiration = ExpirationChange.At(DateTimeOffset.UtcNow.AddDays(1)), IfMatchETag = original.ETag });
        Success(metadata);
        metadata.Value.ContentLength.ShouldBe(original.ContentLength);
        metadata.Value.StoredContentLength.ShouldBe(original.StoredContentLength);
        metadata.Value.ExpiresAt.ShouldNotBeNull();
        if (provider.Capabilities.Dimensions.SupportsDimensions)
        {
            var dimensionUpdate = await sut.UpdateDimensionsAsync(new() { Key = key, Dimensions = DocumentDimensions.Create(new Dictionary<string, object> { ["Section"] = 1 }).Value });
            Success(dimensionUpdate);
            dimensionUpdate.Value.ContentLength.ShouldBe(original.ContentLength);
            dimensionUpdate.Value.StoredContentLength.ShouldBe(original.StoredContentLength);
        }

        var stale = await sut.UpsertAsync(key, new(), new() { IfMatchETag = original.ETag });
        stale.IsFailure.ShouldBeTrue();
        var entry = await sut.GetAsync(key);
        Success(entry);
        entry.Value.StoredContentLength.ShouldBe(original.StoredContentLength);
        var replacement = await sut.UpsertAsync(key, new() { Text = "short" });
        Success(replacement);
        replacement.Value.ContentLength.ShouldBeLessThan(original.ContentLength);
        Success(await sut.DeleteAsync(key));
        var recreated = await sut.UpsertAsync(key, new());
        Success(recreated);
        recreated.Value.ContentLength.ShouldBeGreaterThan(0);
        var batch = await sut.UpsertManyAsync([new(new("sizes", Guid.NewGuid().ToString("N")), new SizeDocument()), new(new("sizes", Guid.NewGuid().ToString("N")), new SizeDocument { Text = "batch" })]);
        Success(batch);
        foreach (var item in batch.Value.Items)
        {
            var stored = await provider.GetAsync(DocumentTypeIdentity.For<SizeDocument>(), item.Key, DateTimeOffset.UtcNow);
            Success(stored);
            item.ContentLength.ShouldBe(stored.Value.ContentLength);
            item.StoredContentLength.ShouldBe(stored.Value.Content.LongLength);
        }

    }

    /// <summary>Checks both decorator orders and a single-pass non-seekable input stream.</summary>
    /// <example><code>await StorageSizeMetadataContractTests.VerifyBlobAsync(provider, "combined");</code></example>
    public static async Task VerifyBlobAsync(IBlobStoreProvider provider, string mode)
    {
        IBlobStoreClient sut = new BlobStoreClient("sizes", provider);
        sut = mode switch
        {
            "compression" => new CompressionBlobStoreClientBehavior(sut),
            "encryption" => new EncryptionBlobStoreClientBehavior(sut, Keys()),
            "combined" => new CompressionBlobStoreClientBehavior(new EncryptionBlobStoreClientBehavior(sut, Keys())),
            "reverse" => new EncryptionBlobStoreClientBehavior(new CompressionBlobStoreClientBehavior(sut), Keys()),
            _ => sut
        };
        var key = new BlobKey("sizes", Guid.NewGuid().ToString("N"));
        var bytes = Encoding.UTF8.GetBytes(new string('a', 8192));
        using var stream = new SinglePassStream(bytes);
        var write = await sut.UploadAsync(new() { Key = key, Content = stream });
        Success(write);
        write.Value.OriginalLength.ShouldBe(bytes.LongLength);
        write.Value.StoredLength.ShouldBeGreaterThan(0);
        var raw = await provider.DownloadAsync(key);
        Success(raw);
        await using (raw.Value.Content)
        {
            using var stored = new MemoryStream();
            await raw.Value.Content.CopyToAsync(stored);
            stored.Length.ShouldBe(write.Value.StoredLength);
        }

        var properties = await sut.GetPropertiesAsync(key);
        Success(properties);
        properties.Value.OriginalLength.ShouldBe(bytes.LongLength);
        properties.Value.StoredLength.ShouldBe(write.Value.StoredLength);
        var update = await sut.UpdatePropertiesAsync(new() { Key = key, Properties = new() { ["label"] = "changed" }, ExpiresAt = DateTimeOffset.UtcNow.AddDays(1), IfMatchETag = properties.Value.ETag });
        Success(update);
        update.Value.OriginalLength.ShouldBe(bytes.LongLength);
        update.Value.StoredLength.ShouldBe(write.Value.StoredLength);
        update.Value.ExpiresAt.ShouldNotBeNull();
        if (provider.Capabilities.Dimensions.SupportsMetadataUpdates)
        {
            var dimensionUpdate = await sut.UpdateDimensionsAsync(new() { Key = key, Dimensions = BlobDimensions.Create(new Dictionary<string, object> { ["Section"] = 1 }).Value });
            Success(dimensionUpdate);
            dimensionUpdate.Value.OriginalLength.ShouldBe(bytes.LongLength);
            dimensionUpdate.Value.StoredLength.ShouldBe(write.Value.StoredLength);
        }

        var conflict = await sut.UploadAsync(new() { Key = key, Content = new MemoryStream([1]), IfMatchETag = write.Value.ETag });
        conflict.IsFailure.ShouldBeTrue();
        var downloaded = await sut.DownloadBytesAsync(key);
        Success(downloaded);
        downloaded.Value.Bytes.ShouldBe(bytes);
        downloaded.Value.Info.OriginalLength.ShouldBe(bytes.LongLength);
        downloaded.Value.Info.StoredLength.ShouldBe(write.Value.StoredLength);
        var empty = await sut.UploadAsync(new() { Key = key, Content = new SinglePassStream([]) });
        Success(empty);
        empty.Value.OriginalLength.ShouldBe(0);
        Success(await sut.DeleteAsync(key));
        using var first = new SinglePassStream([1, 2, 3]);
        using var second = new SinglePassStream([]);
        var batch = await sut.UploadManyAsync([new() { Key = new("sizes", Guid.NewGuid().ToString("N")), Content = first }, new() { Key = new("sizes", Guid.NewGuid().ToString("N")), Content = second }], new() { MaxConcurrency = 1 });
        Success(batch);
        batch.Value.AllSucceeded.ShouldBeTrue(string.Join("; ", batch.Value.Items.SelectMany(item => item.Result.Errors).Select(error => error.Message)));
        batch.Value.Items[0].Result.Value.OriginalLength.ShouldBe(3);
        batch.Value.Items[1].Result.Value.OriginalLength.ShouldBe(0);
    }

    private static DictionaryEncryptionKeyProvider Keys() => new("sizes", new Dictionary<string, byte[]> { ["sizes"] = new byte[32] });

    private static void Success(IResult result) => result.IsSuccess.ShouldBeTrue(string.Join("; ", result.Errors.Select(error => error.Message)));

    /// <summary>Supplies fictional serialized content for provider size checks.</summary>
    /// <example><code>var value = new SizeDocument { Text = "invoice" };</code></example>
    public sealed class SizeDocument
    {
        /// <summary>Gets or sets the sample content.</summary>
        /// <example><code>value.Text = "invoice";</code></example>
        public string Text { get; set; }
    }

    private sealed class SinglePassStream(byte[] content) : MemoryStream(content)
    {
        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        /// <inheritdoc />
        public override long Seek(long offset, SeekOrigin loc) => throw new NotSupportedException();
    }
}
