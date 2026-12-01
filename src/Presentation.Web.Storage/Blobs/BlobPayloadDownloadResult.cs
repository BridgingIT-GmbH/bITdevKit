// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Presentation.Web.Storage;

using BridgingIT.DevKit.Application.Storage;
using BridgingIT.DevKit.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using HttpResult = Microsoft.AspNetCore.Http.IResult;

/// <summary>Prepares the HTTP representation and streams a blob attachment.</summary>
/// <example><code>return BlobPayloadDownloadResult.Stream(download, mediaType, name, fileName, cancellationToken);</code></example>
public static class BlobPayloadDownloadResult
{
    internal static async Task<Result<(BlobDownload Download, string MediaType)>> PrepareAsync(
        HttpContext context, string storeName, BlobDownload download, CancellationToken cancellationToken)
    {
        if (!BlobPayloadService.HasPayloadMarker(download.Info))
            return Result<(BlobDownload, string)>.Success((download, null));

        var service = context.RequestServices.GetService<BlobPayloadService>();
        if (service is not null)
            return await service.PrepareDownloadAsync(storeName, download, cancellationToken).ConfigureAwait(false);

        await download.DisposeAsync().ConfigureAwait(false);
        return Result<(BlobDownload, string)>.Failure(new BlobStoreSerializationError("The server could not process the blob payload."));
    }

    internal static HttpResult Stream(BlobDownload download, string mediaType, string blobName, string fileName,
        CancellationToken cancellationToken, Action<string> record = null)
    {
        var contentType = mediaType ?? download.Info?.ContentType?.MimeType();
        if (string.IsNullOrWhiteSpace(contentType))
            contentType = ContentTypeExtensions.FromFileName(blobName, ContentType.DEFAULT).MimeType();

        return Results.Stream(async output =>
        {
            try
            {
                await using (download.ConfigureAwait(false))
                    await download.Content.CopyToAsync(output, cancellationToken).ConfigureAwait(false);

                record?.Invoke("success");
            }
            catch (OperationCanceledException)
            {
                record?.Invoke("cancelled");
                throw;
            }
            catch
            {
                record?.Invoke("failure");
                throw;
            }
        }, string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType, fileName);
    }
}
