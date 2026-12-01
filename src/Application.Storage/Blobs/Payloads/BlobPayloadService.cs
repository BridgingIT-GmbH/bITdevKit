// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Storage;

using System.Net.Http.Headers;
using BridgingIT.DevKit.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>Applies host-registered codecs at the boundary between blob storage and HTTP representations.</summary>
/// <example><code>var result = await payloads.PrepareDownloadAsync(storeName, download, cancellationToken);</code></example>
public sealed class BlobPayloadService(
    IServiceProvider services,
    IEnumerable<BlobPayloadRegistration> registrations,
    ILogger<BlobPayloadService> logger)
{
    private const string PayloadTypeKey = "bdk_payload_type";
    private const string CodecIdKey = "bdk_payload_codec_id";
    private const string CodecVersionKey = "bdk_payload_codec_version";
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
        string charset, CancellationToken cancellationToken = default)
    {
        var store = this.FindStore(storeName);
        if (store?.GetUploadAdmissionOptions?.Invoke() is { } options)
        {
            return await UploadConcurrencyBlobStoreClientBehavior.ExecuteWithAdmissionAsync(
                services.GetRequiredService<IBlobUploadAdmissionCoordinator>(), options, logger, store.Name,
                token => this.StageAndUploadAsync(client, upload, selection, charset, store.Name, token),
                cancellationToken).ConfigureAwait(false);
        }

        return await this.StageAndUploadAsync(client, upload, selection, charset, admissionStoreName: null, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<Result<BlobInfo>> StageAndUploadAsync(
        IBlobStoreClient client, BlobUpload upload,
        (BlobPayloadRegistration Registration, string MediaType, long MaximumBytes) selection,
        string charset, string admissionStoreName, CancellationToken cancellationToken)
    {
        await using var encoded = TemporaryFileHelper.Create();
        ValueCodecFormat format;
        try
        {
            await using var request = TemporaryFileHelper.Create();
            await CopyBoundedAsync(upload.Content, request.Stream, selection.MaximumBytes, cancellationToken).ConfigureAwait(false);
            Result<ValueCodecFormat> result;
            try
            {
                result = await selection.Registration.EncodeAsync(
                    services, request.Stream, charset, encoded.Stream, selection.MaximumBytes, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not (OperationCanceledException or StreamSizeLimitExceededException))
            {
                this.LogFailure("encode", exception);
                return Result<BlobInfo>.Failure(CodecFailure());
            }

            if (result.IsFailure)
                return Result<BlobInfo>.Failure(result);

            format = result.Value;
        }
        catch (StreamSizeLimitExceededException exception)
        {
            return Result<BlobInfo>.Failure(new BlobStoreSizeLimitExceededError(exception.ObservedBytes, exception.MaximumBytes));
        }

        cancellationToken.ThrowIfCancellationRequested();
        encoded.Stream.Position = 0;
        return await client.UploadAsync(new BlobUpload
        {
            Key = upload.Key,
            Content = encoded.Stream,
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
                [PayloadTypeKey] = selection.Registration.Alias,
                [CodecIdKey] = format.Id,
                [CodecVersionKey] = format.Version
            }
        }, cancellationToken).ConfigureAwait(false);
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
                    !metadata.TryGet<string>(CodecIdKey, out var id) || string.IsNullOrWhiteSpace(id) ||
                    !metadata.TryGet<int>(CodecVersionKey, out var version) || version < 1 ||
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
                    services, new ValueCodecFormat(id, version), encoded.Stream, output.Stream, maximum, cancellationToken).ConfigureAwait(false);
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
