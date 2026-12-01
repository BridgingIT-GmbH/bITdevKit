// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Storage;

using System.Net.Http.Headers;
using BridgingIT.DevKit.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>Stores and reads typed blobs using host-registered codecs and prepares their HTTP representations.</summary>
/// <example><code>var result = await payloads.PrepareDownloadAsync(storeName, download, cancellationToken);</code></example>
public sealed class BlobPayloadService(
    IServiceProvider services,
    IEnumerable<BlobPayloadRegistration> registrations,
    ILogger<BlobPayloadService> logger)
{
    private const string PayloadTypeKey = "bdk_payload_type";
    private const string CodecIdKey = "bdk_payload_codec_id";
    private const string CodecVersionKey = "bdk_payload_codec_version";
    private const string PublicCodecIdKey = "codec_id";
    private const string PublicCodecVersionKey = "codec_version";
    private static readonly string[] MarkerKeys = [PayloadTypeKey, CodecIdKey, CodecVersionKey];
    private readonly Dictionary<string, BlobPayloadRegistration> registrationsByAlias =
        registrations.ToDictionary(registration => registration.Alias, StringComparer.OrdinalIgnoreCase);

    /// <summary>Resolves an allowed upload type, its media type, and its maximum request bytes.</summary>
    /// <example><code>var selected = payloads.ResolveUpload("reports", "measurements");</code></example>
    public Result<(BlobPayloadRegistration Registration, string MediaType, long MaximumBytes)> ResolveUpload(string storeName, string alias)
    {
        var store = this.FindStore(storeName);
        if (!BlobPayloadRegistration.IsValidAlias(alias) ||
            store is null ||
            !this.registrationsByAlias.TryGetValue(alias, out var registration))
        {
            return Result<(BlobPayloadRegistration, string, long)>.Failure(
                new BlobStoreValidationError("The payload type is unknown."));
        }

        if (store.MaxBlobSize is not { } maximum)
        {
            logger.LogWarning("A blob store with globally registered payload types has no maximum size.");
            return Result<(BlobPayloadRegistration, string, long)>.Failure(CodecFailure());
        }

        try
        {
            return Result<(BlobPayloadRegistration, string, long)>.Success(
                (registration, this.GetMediaType(registration), maximum));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            this.LogFailure("resolve", exception);
            return Result<(BlobPayloadRegistration, string, long)>.Failure(CodecFailure());
        }
    }

    /// <summary>Validates and encodes a request representation before committing the new blob.</summary>
    /// <example><code>var result = await payloads.UploadAsync(storeName, client, upload, selected.Value, "utf-8", cancellationToken);</code></example>
    public async Task<Result<BlobInfo>> UploadAsync(
        string storeName, IBlobStoreClient client, BlobUpload upload,
        (BlobPayloadRegistration Registration, string MediaType, long MaximumBytes) selection,
        string charset, CancellationToken cancellationToken = default) =>
        await this.UploadWithAdmissionAsync(this.FindStore(storeName), client, upload, selection.Registration.Alias,
            (destination, token) => this.EncodeRequestAsync(upload.Content, selection, charset, destination, token),
            cancellationToken).ConfigureAwait(false);

    /// <summary>Encodes a value with the default writer and commits the blob with its registered payload alias and codec format.</summary>
    /// <typeparam name="T">The exact value contract registered for the alias.</typeparam>
    /// <param name="client">The named blob client resolved from the host's <see cref="IBlobStoreClientFactory"/>.</param>
    /// <param name="key">The destination blob key.</param>
    /// <param name="value">The value to encode.</param>
    /// <param name="payloadType">The case-insensitive alias registered with <c>WithPayloadType</c>.</param>
    /// <param name="properties">Replacement application properties. Null preserves existing properties.</param>
    /// <param name="dimensions">Optional queryable dimensions.</param>
    /// <param name="expiresAt">The instant when the blob expires, or null for no expiration.</param>
    /// <param name="ifMatchETag">The current ETag required for conditional replacement.</param>
    /// <param name="overwriteMode">Whether to allow replacement or require a new key.</param>
    /// <param name="cancellationToken">Cancels admission, encoding, and storage I/O.</param>
    /// <returns>The committed blob metadata, or a failure for invalid configuration, size, encoding, or storage.</returns>
    /// <example><code>
    /// var blobs = factory.CreateClient("telemetry");
    /// var result = await payloads.UploadValueAsync(blobs, key, series, "timeseries",
    ///     overwriteMode: BlobOverwriteMode.FailIfExists, cancellationToken: cancellationToken);
    /// </code></example>
    public Task<Result<BlobInfo>> UploadValueAsync<T>(
        IBlobStoreClient client, BlobKey key, T value, string payloadType, PropertyBag properties = null,
        BlobDimensions dimensions = null, DateTimeOffset? expiresAt = null, string ifMatchETag = null,
        BlobOverwriteMode overwriteMode = BlobOverwriteMode.Overwrite, CancellationToken cancellationToken = default)
    {
        if (!BlobPayloadRegistration.IsValidAlias(payloadType) ||
            !this.registrationsByAlias.TryGetValue(payloadType, out var registration) ||
            !registration.MatchesValueType<T>())
        {
            return Task.FromResult(Result<BlobInfo>.Failure(
                new BlobStoreValidationError("The payload type is not registered for this value type.")));
        }

        var (storeName, _, _) = BlobStoreClient.GetValueCodecContext(client);
        var store = this.FindStore(storeName);
        if (store is null)
            return Task.FromResult(Result<BlobInfo>.Failure(new BlobStoreValidationError("A registered blob store client is required.")));

        if (store.MaxBlobSize is not { } maximum)
            return Task.FromResult(Result<BlobInfo>.Failure(CodecFailure()));

        var upload = new BlobUpload
        {
            Key = key,
            Properties = properties,
            Dimensions = dimensions,
            ExpiresAt = expiresAt,
            IfMatchETag = ifMatchETag,
            OverwriteMode = overwriteMode
        };
        return this.UploadWithAdmissionAsync(store, client, upload, registration.Alias,
            (destination, token) => this.EncodeWithHandlingAsync(() => BlobPayloadRegistration.EncodeValueAsync(
                services, () => ValueTask.FromResult(Result<T>.Success(value)), destination, maximum, token)),
            cancellationToken);
    }

    private Task<Result<BlobInfo>> UploadWithAdmissionAsync(
        BlobStoreClientRegistration store, IBlobStoreClient client, BlobUpload upload, string alias,
        Func<Stream, CancellationToken, Task<Result<ValueCodecFormat>>> encode, CancellationToken cancellationToken)
    {
        if (store?.GetUploadAdmissionOptions?.Invoke() is { } options)
        {
            return UploadConcurrencyBlobStoreClientBehavior.ExecuteWithAdmissionAsync(
                services.GetRequiredService<IBlobUploadAdmissionCoordinator>(), options, logger, store.Name,
                token => StageAndUploadAsync(client, upload, alias, encode, store.Name, token), cancellationToken);
        }

        return StageAndUploadAsync(client, upload, alias, encode, admissionStoreName: null, cancellationToken);
    }

    private async Task<Result<ValueCodecFormat>> EncodeRequestAsync(Stream source,
        (BlobPayloadRegistration Registration, string MediaType, long MaximumBytes) selection,
        string charset, Stream destination, CancellationToken cancellationToken)
    {
        await using var request = TemporaryFileHelper.Create();
        await CopyBoundedAsync(source, request.Stream, selection.MaximumBytes, cancellationToken).ConfigureAwait(false);
        return await this.EncodeWithHandlingAsync(() => selection.Registration.EncodeAsync(
            services, request.Stream, charset, destination, selection.MaximumBytes, cancellationToken)).ConfigureAwait(false);
    }

    private async Task<Result<ValueCodecFormat>> EncodeWithHandlingAsync(Func<Task<Result<ValueCodecFormat>>> encode)
    {
        try
        {
            return await encode().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or StreamSizeLimitExceededException))
        {
            this.LogFailure("encode", exception);
            return Result<ValueCodecFormat>.Failure(CodecFailure());
        }
    }

    private static async Task<Result<BlobInfo>> StageAndUploadAsync(
        IBlobStoreClient client, BlobUpload upload, string alias,
        Func<Stream, CancellationToken, Task<Result<ValueCodecFormat>>> encode,
        string admissionStoreName, CancellationToken cancellationToken)
    {
        await using var encoded = TemporaryFileHelper.Create();
        Result<ValueCodecFormat> result;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            result = await encode(encoded.Stream, cancellationToken).ConfigureAwait(false);
        }
        catch (StreamSizeLimitExceededException exception)
        {
            return Result<BlobInfo>.Failure(new BlobStoreSizeLimitExceededError(exception.ObservedBytes, exception.MaximumBytes));
        }

        if (result.IsFailure)
            return Result<BlobInfo>.Failure(result);

        cancellationToken.ThrowIfCancellationRequested();
        encoded.Stream.Position = 0;
        return await client.UploadAsync(CreatePayloadUpload(upload, encoded.Stream, alias, result.Value, admissionStoreName),
            cancellationToken).ConfigureAwait(false);
    }

    private static BlobUpload CreatePayloadUpload(
        BlobUpload upload, Stream encoded, string alias, ValueCodecFormat format, string admissionStoreName) =>
        new()
        {
            Key = upload.Key,
            Content = encoded,
            ContentType = ContentType.BIN,
            Properties = upload.Properties,
            Dimensions = upload.Dimensions,
            ExpiresAt = upload.ExpiresAt,
            IfMatchETag = upload.IfMatchETag,
            ExpectedContentHash = upload.ExpectedContentHash,
            OverwriteMode = upload.OverwriteMode,
            AdmissionStoreName = admissionStoreName,
            TransformMetadata = new PropertyBag
            {
                [PayloadTypeKey] = alias,
                [CodecIdKey] = format.Id,
                [CodecVersionKey] = format.Version
            }
        };

    /// <summary>Downloads a blob and decodes it with the reader registered for its stored format.</summary>
    /// <typeparam name="T">The value contract to resolve in <see cref="ValueCodecRegistry"/>.</typeparam>
    /// <param name="client">The blob client used to download the content and its metadata.</param>
    /// <param name="key">The source blob key.</param>
    /// <param name="cancellationToken">Cancels storage I/O, staging, and decoding.</param>
    /// <returns>The decoded value, or a storage, size, or decoding failure.</returns>
    /// <remarks>The private payload marker determines the codec format for marked blobs. Unmarked blobs use public codec properties.</remarks>
    /// <example><code>
    /// var blobs = factory.CreateClient("telemetry");
    /// var result = await payloads.DownloadValueAsync&lt;TimeSeries&gt;(blobs, key, cancellationToken);
    /// </code></example>
    public async Task<Result<T>> DownloadValueAsync<T>(
        IBlobStoreClient client, BlobKey key, CancellationToken cancellationToken = default)
    {
        if (client is null)
            return Result<T>.Failure(new BlobStoreValidationError("A blob store client is required."));

        var result = await client.DownloadAsync(key, cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
            return Result<T>.Failure(result);

        await using var download = result.Value;
        var (_, maximum, _) = BlobStoreClient.GetValueCodecContext(client);
        return await DecodeValueAsync<T>(download, () => services.GetService<ValueCodecRegistry>(), maximum, cancellationToken)
            .ConfigureAwait(false);
    }

    internal static async Task<Result<T>> DecodeValueAsync<T>(
        BlobDownload download, Func<ValueCodecRegistry> getRegistry, long maximum, CancellationToken cancellationToken)
    {
        var info = download.Info;
        var metadata = info?.TransformMetadata;
        var hasFormat = HasPayloadMarker(info)
            ? TryGetCodecFormat(metadata, CodecIdKey, CodecVersionKey, out var format) &&
                metadata.TryGet<string>(PayloadTypeKey, out var alias) && BlobPayloadRegistration.IsValidAlias(alias)
            : TryGetCodecFormat(info?.Properties, PublicCodecIdKey, PublicCodecVersionKey, out format);
        if (!hasFormat)
        {
            return Result<T>.Failure(new BlobStoreSerializationError("Blob codec metadata is missing or invalid."));
        }

        try
        {
            var registry = getRegistry?.Invoke();
            if (registry is null || !registry.TryGet<T>(format, out var codec))
                return Result<T>.Failure(new BlobStoreSerializationError("Blob payload reader is unavailable."));

            await using var encoded = TemporaryFileHelper.Create();
            await CopyBoundedAsync(download.Content, encoded.Stream, maximum, cancellationToken).ConfigureAwait(false);
            return await codec.DecodeAsync(encoded.Stream, cancellationToken).ConfigureAwait(false);
        }
        catch (StreamSizeLimitExceededException exception)
        {
            return Result<T>.Failure(new BlobStoreSizeLimitExceededError(exception.ObservedBytes, exception.MaximumBytes));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Result<T>.Failure(CodecFailure());
        }
    }

    private static bool TryGetCodecFormat(PropertyBag metadata, string idKey, string versionKey, out ValueCodecFormat format)
    {
        if (metadata is not null && metadata.TryGet<string>(idKey, out var id) && !string.IsNullOrWhiteSpace(id) &&
            metadata.TryGet<int>(versionKey, out var version) && version > 0)
        {
            format = new ValueCodecFormat(id, version);
            return true;
        }

        format = default;
        return false;
    }

    /// <summary>Checks whether the downloaded version contains a private payload marker.</summary>
    /// <example><code>if (BlobPayloadService.HasPayloadMarker(info)) return Results.StatusCode(415);</code></example>
    public static bool HasPayloadMarker(BlobInfo info) => CopyPayloadMarker(info, target: null);

    /// <summary>Prepares a download for HTTP. The caller owns the returned download on success.</summary>
    /// <remarks>Unmarked downloads transfer the original download unchanged. Marked downloads always close the supplied download.</remarks>
    /// <example><code>var prepared = await payloads.PrepareDownloadAsync("reports", download, cancellationToken);</code></example>
    public async Task<Result<(BlobDownload Download, string MediaType)>> PrepareDownloadAsync(
        string storeName, BlobDownload download, CancellationToken cancellationToken = default)
    {
        if (!HasPayloadMarker(download.Info))
            return Result<(BlobDownload, string)>.Success((download, null));

        TemporaryFileLease output = null;
        try
        {
            string mediaType;
            await using (download.ConfigureAwait(false))
            {
                var metadata = download.Info.TransformMetadata;
                if (!metadata.TryGet<string>(PayloadTypeKey, out var alias) || !BlobPayloadRegistration.IsValidAlias(alias) ||
                    !TryGetCodecFormat(metadata, CodecIdKey, CodecVersionKey, out var format) ||
                    !this.registrationsByAlias.TryGetValue(alias, out var registration))
                {
                    logger.LogWarning("A blob has invalid or unrecognized payload codec metadata.");
                    return Result<(BlobDownload, string)>.Failure(CodecFailure());
                }

                var maximum = this.FindStore(storeName)?.MaxBlobSize ?? BlobStoreOptions.DefaultMaxBlobSize;
                mediaType = this.GetMediaType(registration);
                await using var encoded = TemporaryFileHelper.Create();
                await CopyBoundedAsync(download.Content, encoded.Stream, maximum, cancellationToken).ConfigureAwait(false);

                output = TemporaryFileHelper.Create();
                var decoded = await registration.DecodeAsync(
                    services, format, encoded.Stream, output.Stream, maximum, cancellationToken).ConfigureAwait(false);
                if (decoded.IsFailure)
                {
                    logger.LogWarning("The registered codec could not decode a blob payload.");
                    return Result<(BlobDownload, string)>.Failure(CodecFailure());
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            output.Stream.Position = 0;
            var prepared = new BlobDownload
            {
                Info = download.Info,
                Content = new OwnedStream(output.Stream, output.DisposeAsync)
            };
            output = null;
            return Result<(BlobDownload, string)>.Success((prepared, mediaType));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            this.LogFailure("decode", exception);
            return Result<(BlobDownload, string)>.Failure(CodecFailure());
        }
        finally
        {
            if (output is not null)
                await output.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal static PropertyBag CopyPayloadMarker(BlobInfo info)
    {
        var marker = new PropertyBag();
        return CopyPayloadMarker(info, marker) ? marker : null;
    }

    private static bool CopyPayloadMarker(BlobInfo info, PropertyBag target)
    {
        if (info?.TransformMetadata is not { } metadata)
            return false;

        var found = false;
        foreach (var key in MarkerKeys)
        {
            if (!metadata.TryGetValue(key, out var value))
                continue;
            if (target is null)
                return true;
            target[key] = value;
            found = true;
        }

        return found;
    }

    private BlobStoreClientRegistration FindStore(string name) =>
        services.GetService<IBlobStoreClientFactory>()?.GetRegistrations()
            .FirstOrDefault(store => string.Equals(store.Name, name, StringComparison.OrdinalIgnoreCase));

    private string GetMediaType(BlobPayloadRegistration registration)
    {
        if (!MediaTypeHeaderValue.TryParse(registration.GetMediaType(services), out var mediaType) ||
            mediaType.Parameters.Count != 0 || mediaType.MediaType.Contains('*'))
        {
            throw new InvalidOperationException("The payload representation requires a concrete media type without parameters.");
        }

        return mediaType.MediaType;
    }

    private static async Task CopyBoundedAsync(Stream source, Stream destination, long maximum, CancellationToken cancellationToken)
    {
        await StreamHelper.CopyAsync(source, destination,
            new StreamCopyOptions { MaximumBytes = maximum }, cancellationToken).ConfigureAwait(false);
        destination.Position = 0;
    }

    private static BlobStoreSerializationError CodecFailure() => new("The server could not process the blob payload.");

    private void LogFailure(string operation, Exception exception) =>
        logger.LogWarning("Blob payload {Operation} failed ({ExceptionType}).", operation, exception.GetType().Name);
}
