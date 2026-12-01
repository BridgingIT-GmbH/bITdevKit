// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.UnitTests.Storage;

using BridgingIT.DevKit.Application.Storage;
using BridgingIT.DevKit.Common;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Verifies the payload service configuration and failed download ownership.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~BlobPayloadServiceTests</code></example>
[UnitTest("Application")]
public sealed class BlobPayloadServiceTests
{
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
