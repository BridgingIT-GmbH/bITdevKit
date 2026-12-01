// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.UnitTests.Storage;

using BridgingIT.DevKit.Application.Storage;
using BridgingIT.DevKit.Common;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Verifies payload codec registration, in-process reads and writes, and download ownership.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~BlobPayloadServiceTests</code></example>
[UnitTest("Application")]
public sealed class BlobPayloadServiceTests
{
    private static readonly BlobKey RecordKey = new("data", "record.txt");

    [Fact]
    public void RegisterClient_WithTypedUploadAndNoLimit_RejectsConfiguration()
    {
        var sut = new ServiceCollection().AddBlobStorage(options => options.WithPayloadType<string, TextRepresentation>("records"));

        Should.Throw<InvalidOperationException>(() => sut.WithInMemoryClient("invalid", options => options.MaxBlobSize = null));
    }

    [Fact]
    public void RegisterPayloadType_WithPreviouslyRegisteredUnlimitedClient_RejectsConfiguration()
    {
        var sut = new ServiceCollection();
        sut.AddBlobStorage().WithInMemoryClient("unlimited", options => options.MaxBlobSize = null);

        Should.Throw<InvalidOperationException>(() =>
            sut.AddBlobStorage(options => options.WithPayloadType<string, TextRepresentation>("records")));
    }

    [Fact]
    public void RegisterPayloadType_WithDuplicateOrInvalidAlias_RejectsConfiguration()
    {
        var sut = new ServiceCollection();
        sut.AddBlobStorage(options => options.WithPayloadType<string, TextRepresentation>("records"));

        Should.Throw<InvalidOperationException>(() => sut.AddBlobStorage(options => options.WithPayloadType<string, TextRepresentation>("Records")));
        Should.Throw<InvalidOperationException>(() => new BlobStorageOptions()
            .WithPayloadType<string, TextRepresentation>("records")
            .WithPayloadType<string, TextRepresentation>("Records"));
        Should.Throw<ArgumentException>(() => sut.AddBlobStorage(options => options.WithPayloadType<string, TextRepresentation>("invalid/type")));
    }

    /// <summary>Rejects aliases that cannot select a registration for the supplied value type.</summary>
    /// <example><code>await tests.UploadValueAsync_WithInvalidPayloadType_RejectsWrite("unknown", false);</code></example>
    [Theory]
    [InlineData("unknown", false)]
    [InlineData("invalid/type", false)]
    [InlineData(null, false)]
    [InlineData("records", true)]
    public async Task UploadValueAsync_WithInvalidPayloadType_RejectsWrite(string alias, bool wrongType)
    {
        await using var provider = CreateProvider();
        await using var scope = provider.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<IBlobStoreClientFactory>().CreateClient("reports");
        var sut = scope.ServiceProvider.GetRequiredService<BlobPayloadService>();

        var result = wrongType
            ? await sut.UploadValueAsync(client, RecordKey, 42, alias)
            : await sut.UploadValueAsync(client, RecordKey, "value", alias);

        result.HasError<BlobStoreValidationError>().ShouldBeTrue();
        (await client.ExistsAsync(RecordKey)).Value.ShouldBeFalse();
    }

    /// <summary>Preserves the committed value and marker after rejected writes.</summary>
    /// <example><code>await tests.UploadValueAsync_WithSizeOrOverwriteConflict_PreservesCommittedValue();</code></example>
    [Fact]
    public async Task UploadValueAsync_WithSizeOrOverwriteConflict_PreservesCommittedValue()
    {
        await using var provider = CreateProvider();
        await using var scope = provider.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<IBlobStoreClientFactory>().CreateClient("reports");
        var sut = scope.ServiceProvider.GetRequiredService<BlobPayloadService>();
        var original = await sut.UploadValueAsync(client, RecordKey, "first", "records");
        original.IsSuccess.ShouldBeTrue();
        var expiresAt = DateTimeOffset.UtcNow.AddDays(1);
        var current = await sut.UploadValueAsync(client, RecordKey, new string('a', 30), "records",
            properties: new PropertyBag { ["owner"] = "north" }, expiresAt: expiresAt, ifMatchETag: original.Value.ETag);
        current.IsSuccess.ShouldBeTrue();

        var oversized = await sut.UploadValueAsync(client, RecordKey, new string('a', 31), "records");
        var stale = await sut.UploadValueAsync(client, RecordKey, "stale", "records", ifMatchETag: original.Value.ETag);
        var duplicate = await sut.UploadValueAsync(client, RecordKey, "duplicate", "records", overwriteMode: BlobOverwriteMode.FailIfExists);

        oversized.HasError<BlobStoreSizeLimitExceededError>().ShouldBeTrue();
        stale.HasError<BlobStoreConflictError>().ShouldBeTrue();
        duplicate.HasError<BlobStoreConflictError>().ShouldBeTrue();
        var stored = await client.GetPropertiesAsync(RecordKey);
        stored.Value.ETag.ShouldBe(current.Value.ETag);
        stored.Value.Properties.Get<string>("owner").ShouldBe("north");
        stored.Value.ExpiresAt.ShouldBe(expiresAt);
        stored.Value.ContentType.ShouldBe(ContentType.BIN);
        BlobPayloadService.HasPayloadMarker(stored.Value).ShouldBeTrue();
        (await sut.DownloadValueAsync<string>(client, RecordKey)).Value.ShouldBe(new string('a', 30));
    }

    /// <summary>Shares the named store's admission limit and reads copied or moved compressed values.</summary>
    /// <example><code>await tests.UploadValueAsync_WithCompressionAndAdmission_PreservesMarkerThroughTransfers();</code></example>
    [Fact]
    public async Task UploadValueAsync_WithCompressionAndAdmission_PreservesMarkerThroughTransfers()
    {
        await using var provider = CreateProvider();
        await using var scope = provider.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IBlobStoreClientFactory>();
        var client = factory.CreateClient("REPORTS");
        var archive = factory.CreateClient("archive");
        var sut = scope.ServiceProvider.GetRequiredService<BlobPayloadService>();
        var coordinator = provider.GetRequiredService<IBlobUploadAdmissionCoordinator>();
        var admissionOptions = new UploadConcurrencyBlobStoreClientBehaviorOptions { MaxConcurrentUploads = 1, MaxQueuedUploads = 0 };
        var copiedKey = new BlobKey("data", "copied.txt");
        var movedKey = new BlobKey("data", "moved.txt");

        await using (var held = await coordinator.AcquireAsync("reports", admissionOptions, CancellationToken.None))
        {
            held.IsAcquired.ShouldBeTrue();
            var rejected = await sut.UploadValueAsync(client, RecordKey, "record", "records");
            rejected.HasError<BlobStoreUploadOverloadedError>().ShouldBeTrue();
        }

        var uploaded = await sut.UploadValueAsync(client, RecordKey, "record", "RECORDS");
        uploaded.IsSuccess.ShouldBeTrue();
        var stored = scope.ServiceProvider.GetRequiredKeyedService<IBlobStoreProvider>("reports");
        var raw = await stored.GetPropertiesAsync(RecordKey);
        raw.Value.TransformMetadata.Get<string>("bdk_compression_algorithm").ShouldBe("gzip");
        uploaded.Value.Properties.Contains("codec_id").ShouldBeFalse();
        (await client.CopyToAsync(RecordKey, archive, copiedKey)).IsSuccess.ShouldBeTrue();
        (await archive.MoveToAsync(copiedKey, client, movedKey)).IsSuccess.ShouldBeTrue();
        (await archive.ExistsAsync(copiedKey)).Value.ShouldBeFalse();
        (await sut.DownloadValueAsync<string>(client, movedKey)).Value.ShouldBe("record");
        (await client.DownloadObjectAsync<string>(movedKey)).Value.Value.ShouldBe("record");

        var overwritten = await client.UploadTextAsync(movedKey, "ordinary");
        overwritten.IsSuccess.ShouldBeTrue();
        BlobPayloadService.HasPayloadMarker(overwritten.Value).ShouldBeFalse();
        (await sut.DownloadValueAsync<string>(client, movedKey)).HasError<BlobStoreSerializationError>().ShouldBeTrue();
    }

    /// <summary>Applies the store limit to encoded bytes even when a provider contains a larger blob.</summary>
    /// <example><code>await tests.DownloadValueAsync_WithOversizedStoredContent_ReturnsSizeFailure();</code></example>
    [Fact]
    public async Task DownloadValueAsync_WithOversizedStoredContent_ReturnsSizeFailure()
    {
        var context = new InMemoryBlobStoreContext();
        await using var provider = CreateProvider(context);
        await using var scope = provider.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<IBlobStoreClientFactory>().CreateClient("reports");
        var store = new InMemoryBlobStoreProvider(context);
        var sut = scope.ServiceProvider.GetRequiredService<BlobPayloadService>();
        await using var content = new MemoryStream(System.Text.Encoding.UTF8.GetBytes($"\"{new string('a', 31)}\""));
        var uploaded = await store.UploadAsync(new StoredBlobUpload
        {
            Key = RecordKey,
            Content = content,
            Properties = new PropertyBag { ["codec_id"] = "json", ["codec_version"] = 1 }
        });
        uploaded.IsSuccess.ShouldBeTrue();

        var result = await sut.DownloadValueAsync<string>(client, RecordKey);

        result.HasError<BlobStoreSizeLimitExceededError>().ShouldBeTrue();
    }

    /// <summary>Rejects an incomplete private marker even when public properties identify a readable format.</summary>
    /// <example><code>await tests.DownloadValueAsync_WithIncompletePrivateMarker_ReturnsSerializationFailure();</code></example>
    [Fact]
    public async Task DownloadValueAsync_WithIncompletePrivateMarker_ReturnsSerializationFailure()
    {
        await using var provider = CreateProvider();
        await using var scope = provider.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<IBlobStoreClientFactory>().CreateClient("reports");
        var store = scope.ServiceProvider.GetRequiredKeyedService<IBlobStoreProvider>("reports");
        var sut = scope.ServiceProvider.GetRequiredService<BlobPayloadService>();
        using var content = new MemoryStream("\"value\""u8.ToArray());
        var uploaded = await store.UploadAsync(new StoredBlobUpload
        {
            Key = RecordKey,
            Content = content,
            Properties = new PropertyBag { ["codec_id"] = "json", ["codec_version"] = 1 },
            TransformMetadata = new PropertyBag { ["bdk_payload_type"] = "records" }
        });
        uploaded.IsSuccess.ShouldBeTrue();

        var decoded = await sut.DownloadValueAsync<string>(client, RecordKey);

        decoded.HasError<BlobStoreSerializationError>().ShouldBeTrue();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task PrepareDownloadAsync_WithFailedOrCancelledDecode_DisposesInput(bool corrupt, bool cancel)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddValueCodecs(codecs => codecs.WithCodec(new SystemTextJsonValueCodec<string>()));
        services.AddBlobStorage(options => options.WithPayloadType<string, TextRepresentation>("records"))
            .WithInMemoryClient("reports", options => options.MaxBlobSize = 32);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<BlobPayloadService>();
        var store = scope.ServiceProvider.GetRequiredKeyedService<IBlobStoreProvider>("reports");
        var key = new BlobKey("data", "record.txt");

        using var source = new MemoryStream("invalid"u8.ToArray());
        var written = await store.UploadAsync(new StoredBlobUpload
        {
            Key = key,
            Content = source,
            TransformMetadata = corrupt
                ? new PropertyBag
                {
                    ["bdk_payload_type"] = "records",
                    ["bdk_payload_codec_id"] = "json",
                    ["bdk_payload_codec_version"] = 1
                }
                : new PropertyBag { ["bdk_payload_type"] = "records" }
        });
        written.IsSuccess.ShouldBeTrue();

        var client = scope.ServiceProvider.GetRequiredService<IBlobStoreClientFactory>().CreateClient("reports");
        var download = (await client.DownloadAsync(key)).Value;
        using var stream = new MemoryStream("invalid"u8.ToArray());
        await download.DisposeAsync();
        var incoming = new BlobDownload { Content = stream, Info = download.Info };

        if (cancel)
        {
            await Should.ThrowAsync<OperationCanceledException>(() =>
                sut.PrepareDownloadAsync("reports", incoming, new CancellationToken(canceled: true)));
        }
        else
        {
            var prepared = await sut.PrepareDownloadAsync("reports", incoming);
            prepared.IsFailure.ShouldBeTrue();
        }

        stream.CanRead.ShouldBeFalse();
    }

    private static ServiceProvider CreateProvider(InMemoryBlobStoreContext reportsContext = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddValueCodecs(codecs => codecs.WithCodec(new SystemTextJsonValueCodec<string>(), isDefault: true));
        services.AddBlobStorage(options => options.WithPayloadType<string, TextRepresentation>("records"))
            .WithCompressionBehavior()
            .WithUploadConcurrencyBehavior(options =>
            {
                options.MaxConcurrentUploads = 1;
                options.MaxQueuedUploads = 0;
            })
            .WithInMemoryClient("reports", options => options.MaxBlobSize = 32,
                contextFactory: reportsContext is null ? null : _ => reportsContext)
            .WithInMemoryClient("archive");
        return services.BuildServiceProvider();
    }

    /// <summary>Provides a plain-text representation for the payload service tests.</summary>
    /// <example><code>services.AddBlobStorage(options => options.WithPayloadType&lt;string, TextRepresentation&gt;("records"));</code></example>
    public sealed class TextRepresentation : IBlobPayloadRepresentation<string>
    {
        /// <inheritdoc />
        public string MediaType => "text/plain";

        /// <inheritdoc />
        public async ValueTask<Result<string>> ReadAsync(Stream source, string charset, CancellationToken cancellationToken)
        {
            using var reader = new StreamReader(source, leaveOpen: true);
            return Result<string>.Success(await reader.ReadToEndAsync(cancellationToken));
        }

        /// <inheritdoc />
        public async ValueTask<Result> WriteAsync(string value, Stream destination, CancellationToken cancellationToken)
        {
            await destination.WriteAsync(System.Text.Encoding.UTF8.GetBytes(value), cancellationToken);
            return Result.Success();
        }
    }
}
