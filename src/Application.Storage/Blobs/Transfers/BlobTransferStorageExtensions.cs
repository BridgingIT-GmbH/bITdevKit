// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Storage;

/// <summary>
/// Provides provider-neutral blob transfer helpers built on the public blob client contract.
/// </summary>
/// <example>
/// <code>
/// var result = await source.CopyToAsync(sourceKey, target, targetKey);
/// </code>
/// </example>
public static class BlobTransferStorageExtensions
{
    private const int MaximumCandidateNames = 1000;

    private const int BufferSize = 81920;

    /// <summary>
    /// Copies one blob to another blob client and key.
    /// </summary>
    /// <param name="sourceClient">The source blob client.</param>
    /// <param name="sourceKey">The source blob key.</param>
    /// <param name="targetClient">The target blob client.</param>
    /// <param name="targetKey">The target blob key.</param>
    /// <param name="options">Optional copy options.</param>
    /// <param name="cancellationToken">A token to cancel the copy.</param>
    /// <returns>A result describing the copy.</returns>
    /// <example>
    /// <code>
    /// var result = await source.CopyToAsync(sourceKey, target, targetKey);
    /// </code>
    /// </example>
    public static async Task<Result<BlobTransferResult>> CopyToAsync(
        this IBlobStoreClient sourceClient,
        BlobKey sourceKey,
        IBlobStoreClient targetClient,
        BlobKey targetKey,
        BlobCopyOptions options = null,
        CancellationToken cancellationToken = default)
    {
        if (sourceClient is null)
        {
            return Result<BlobTransferResult>.Failure(new ArgumentError("Source blob client cannot be null."));
        }

        if (targetClient is null)
        {
            return Result<BlobTransferResult>.Failure(new ArgumentError("Target blob client cannot be null."));
        }

        var sourceValidation = BlobValidator.Validate(sourceKey);
        if (sourceValidation.IsFailure)
        {
            return Result<BlobTransferResult>.Failure(sourceValidation);
        }

        var targetValidation = BlobValidator.Validate(targetKey);
        if (targetValidation.IsFailure)
        {
            return Result<BlobTransferResult>.Failure(targetValidation);
        }

        options ??= new BlobCopyOptions();
        var condition = BlobValidator.ValidateCondition(options.IfMatchETag, options.OverwriteMode == BlobOverwriteMode.FailIfExists);
        if (condition.IsFailure) return Result<BlobTransferResult>.Failure(condition);
        var downloadResult = await sourceClient.DownloadAsync(sourceKey, cancellationToken).ConfigureAwait(false);
        if (downloadResult.IsFailure)
        {
            return Result<BlobTransferResult>.Failure(downloadResult);
        }

        await using var download = downloadResult.Value;
        if (download?.Info is null)
        {
            return Result<BlobTransferResult>.Failure(new BlobStoreProviderError("Blob download did not include metadata."));
        }

        var dimensions = options.Dimensions ?? download.Info.Dimensions;
        if (targetClient.DimensionCapabilities?.SupportsDimensions != true)
        {
            if (options.Dimensions is not null || dimensions.Count > 0)
                return Result<BlobTransferResult>.Failure(new BlobDimensionsNotSupportedError());
            dimensions = null;
        }

        var expectedContentHash = options.PreserveContentHash ? download.Info.ContentHash : null;
        FileStream bufferedContent = null;
        var content = download.Content;
        try
        {
            if (!string.IsNullOrWhiteSpace(expectedContentHash) && content is { CanSeek: false })
            {
                bufferedContent = BlobBehaviorTransform.CreateTemporaryStream();
                var copy = await BlobVerifiedDownloadExtensions.CopyAndHashAsync(
                    content,
                    bufferedContent,
                    BufferSize,
                    cancellationToken).ConfigureAwait(false);
                if (copy.IsFailure)
                {
                    return Result<BlobTransferResult>.Failure(copy);
                }

                if (!string.Equals(expectedContentHash, copy.Value.Hash, StringComparison.Ordinal))
                {
                    return Result<BlobTransferResult>.Failure(new BlobStoreIntegrityError("Downloaded content hash does not match blob metadata."));
                }

                bufferedContent.Position = 0;
                content = bufferedContent;
            }

            var uploadResult = await targetClient.UploadAsync(
                new BlobUpload
                {
                    Key = targetKey,
                    Content = content,
                    ContentType = options.ContentType ?? (options.PreserveContentType ? download.Info.ContentType : null),
                    ExpectedContentHash = expectedContentHash,
                    ExpiresAt = options.ExpiresAtOverride ?? (options.PreserveExpiration ? download.Info.ExpiresAt : null),
                    Properties = CreateTargetProperties(download.Info, options),
                    Dimensions = dimensions,
                    IfMatchETag = options.IfMatchETag,
                    OverwriteMode = options.OverwriteMode,
                    TransformMetadata = BlobPayloadService.CopyPayloadMarker(download.Info)
                },
                cancellationToken).ConfigureAwait(false);
            if (uploadResult.IsFailure)
            {
                return Result<BlobTransferResult>.Failure(uploadResult);
            }

            return Result<BlobTransferResult>.Success(new BlobTransferResult
            {
                Source = download.Info,
                Target = uploadResult.Value
            });
        }
        finally
        {
            if (bufferedContent is not null)
            {
                await bufferedContent.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Moves one blob by copying it to the target and deleting the source after a successful copy.
    /// </summary>
    /// <param name="sourceClient">The source blob client.</param>
    /// <param name="sourceKey">The source blob key.</param>
    /// <param name="targetClient">The target blob client.</param>
    /// <param name="targetKey">The target blob key.</param>
    /// <param name="options">Optional move options.</param>
    /// <param name="cancellationToken">A token to cancel the move.</param>
    /// <returns>A result describing the move.</returns>
    /// <example>
    /// <code>
    /// var result = await source.MoveToAsync(sourceKey, target, targetKey);
    /// </code>
    /// </example>
    public static async Task<Result<BlobTransferResult>> MoveToAsync(
        this IBlobStoreClient sourceClient,
        BlobKey sourceKey,
        IBlobStoreClient targetClient,
        BlobKey targetKey,
        BlobMoveOptions options = null,
        CancellationToken cancellationToken = default)
    {
        if (sourceClient is null)
        {
            return Result<BlobTransferResult>.Failure(new ArgumentError("Source blob client cannot be null."));
        }

        if (targetClient is null)
        {
            return Result<BlobTransferResult>.Failure(new ArgumentError("Target blob client cannot be null."));
        }

        var sourceValidation = BlobValidator.Validate(sourceKey);
        if (sourceValidation.IsFailure)
        {
            return Result<BlobTransferResult>.Failure(sourceValidation);
        }

        var targetValidation = BlobValidator.Validate(targetKey);
        if (targetValidation.IsFailure)
        {
            return Result<BlobTransferResult>.Failure(targetValidation);
        }

        options ??= new BlobMoveOptions();
        if (ReferenceEquals(sourceClient, targetClient) && sourceKey == targetKey)
        {
            var existing = await sourceClient.GetPropertiesAsync(sourceKey, cancellationToken).ConfigureAwait(false);
            return existing.IsFailure
                ? Result<BlobTransferResult>.Failure(existing)
                : Result<BlobTransferResult>.Success(new BlobTransferResult
                {
                    Source = existing.Value,
                    Target = existing.Value,
                    SourceDeleted = false
                });
        }

        var sourceCoordinator = StoragePermalinkExtensions.FindBlobMoveCoordinator(sourceClient);
        var targetCoordinator = StoragePermalinkExtensions.FindBlobMoveCoordinator(targetClient);
        var preservePermalink = sourceCoordinator is not null && targetCoordinator is not null && sourceCoordinator.RegistrationName == targetCoordinator.RegistrationName;
        using var sourceSuppression = preservePermalink ? sourceCoordinator.SuppressChangeTracking() : null;
        using var targetSuppression = preservePermalink ? targetCoordinator.SuppressChangeTracking() : null;
        var targetWritten = false;
        var moveTracked = false;
        try
        {
            var copyResult = await sourceClient.CopyToAsync(sourceKey, targetClient, targetKey, MoveCopyOptions(options), cancellationToken).ConfigureAwait(false);
            if (copyResult.IsFailure) return copyResult;
            targetWritten = true;

            var deleteResult = await sourceClient.DeleteAsync(sourceKey, new BlobDeleteOptions { IfMatchETag = copyResult.Value.Source.ETag }, cancellationToken).ConfigureAwait(false);
            if (deleteResult.IsFailure)
            {
                return Result<BlobTransferResult>.Failure(new BlobStoreTransferError("Source delete failed after the target copy succeeded.", sourceKey, targetKey, true, false, copyResult.Value.Source, copyResult.Value.Target));
            }

            if (preservePermalink)
            {
                await sourceCoordinator.TrackMoveAsync(StorageResourceLocation.ForBlob(sourceCoordinator.RegistrationName, sourceKey), StorageResourceLocation.ForBlob(targetCoordinator.RegistrationName, targetKey)).ConfigureAwait(false);
                moveTracked = true;
            }

            return Result<BlobTransferResult>.Success(new BlobTransferResult { Source = copyResult.Value.Source, Target = copyResult.Value.Target, SourceDeleted = true });
        }
        finally
        {
            if (preservePermalink && targetWritten && !moveTracked)
            {
                await targetCoordinator.TrackUpsertAsync(StorageResourceLocation.ForBlob(targetCoordinator.RegistrationName, targetKey)).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Deletes all blobs matching a container and prefix.
    /// </summary>
    /// <param name="blobClient">The blob client to delete from.</param>
    /// <param name="container">The container to scan.</param>
    /// <param name="prefix">The blob name prefix.</param>
    /// <param name="options">Optional delete options.</param>
    /// <param name="cancellationToken">A token to cancel the delete operation.</param>
    /// <returns>A result describing the prefix delete operation.</returns>
    /// <example>
    /// <code>
    /// var result = await blobs.DeleteByPrefixAsync("reports", "tmp/");
    /// </code>
    /// </example>
    public static async Task<Result<BlobDeletePrefixResult>> DeleteByPrefixAsync(
        this IBlobStoreClient blobClient,
        string container,
        string prefix,
        BlobDeletePrefixOptions options = null,
        CancellationToken cancellationToken = default)
    {
        if (blobClient is null)
        {
            return Result<BlobDeletePrefixResult>.Failure(new ArgumentError("Blob client cannot be null."));
        }

        options ??= new BlobDeletePrefixOptions();
        var query = new BlobQuery
        {
            Container = container,
            Prefix = prefix,
            Take = options.Take,
            AllowFullScan = options.AllowFullScan
        };
        if (string.IsNullOrEmpty(query.Container))
        {
            return Result<BlobDeletePrefixResult>.Failure(new BlobStoreValidationError("Container is required."));
        }

        if (string.IsNullOrEmpty(query.Prefix) && !query.AllowFullScan)
        {
            return Result<BlobDeletePrefixResult>.Failure(new BlobStoreQueryTooBroadError("DeleteByPrefixAsync requires a prefix unless full scan is explicitly approved."));
        }

        if (options.MaxItems is <= 0)
        {
            return Result<BlobDeletePrefixResult>.Failure(new BlobStoreValidationError("MaxItems must be greater than zero when supplied."));
        }

        var candidateNames = new List<string>();
        var failures = new List<string>();
        var candidateCount = 0;
        var deleted = 0;

        await foreach (var item in blobClient.EnumerateAsync(query, new BlobEnumerationOptions { MaxItems = options.MaxItems }, cancellationToken).ConfigureAwait(false))
        {
            if (item.IsFailure)
            {
                return Result<BlobDeletePrefixResult>.Failure(item);
            }

            candidateCount++;
            if (candidateNames.Count < MaximumCandidateNames)
            {
                candidateNames.Add(item.Value.Key.Name);
            }

            if (options.DryRun)
            {
                continue;
            }

            var deleteResult = await blobClient.DeleteAsync(
                    item.Value.Key,
                    new BlobDeleteOptions { IfMatchETag = item.Value.ETag },
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (deleteResult.IsFailure)
            {
                var failure = $"{item.Value.Key.Name}: {CreateDetails(deleteResult)}";
                failures.Add(failure);
                if (!options.ContinueOnError)
                {
                    return Result<BlobDeletePrefixResult>.Failure(new BlobStoreTransferError(
                        $"Delete by prefix failed for '{item.Value.Key.Name}' after deleting {deleted} of {candidateCount} observed candidate(s).",
                        item.Value.Key,
                        null,
                        false,
                        false));
                }
            }
            else
            {
                deleted++;
            }
        }

        var result = new BlobDeletePrefixResult
        {
            Container = query.Container,
            Prefix = query.Prefix,
            DryRun = options.DryRun,
            CandidateCount = candidateCount,
            DeletedCount = deleted,
            CandidateNames = candidateNames,
            Failures = failures
        };

        return failures.Count > 0
            ? Result<BlobDeletePrefixResult>.Failure(result).WithError(new BlobStoreTransferError(
                $"Delete by prefix deleted {deleted} of {candidateCount} candidate(s) with {failures.Count} failure(s).",
                null,
                null,
                false,
                false))
            : Result<BlobDeletePrefixResult>.Success(result);
    }

    private static PropertyBag CreateTargetProperties(BlobInfo source, BlobCopyOptions options)
    {
        var properties = options.PreserveProperties
            ? BlobPropertyValues.Clone(source.Properties) ?? new PropertyBag()
            : new PropertyBag();
        if (options.Properties is not null)
        {
            properties.Merge(BlobPropertyValues.Clone(options.Properties));
        }

        return properties;
    }

    private static string CreateDetails(IResult result)
    {
        var errors = result.Errors?.Select(error => error.Message).Where(message => !string.IsNullOrWhiteSpace(message)).ToArray() ?? [];
        if (errors.Length > 0)
        {
            return string.Join("; ", errors);
        }

        return "failed";
    }
    private static BlobCopyOptions MoveCopyOptions(BlobMoveOptions options)
    {
        if (options.Dimensions is null) return options.Copy;
        var copy = options.Copy ?? new();
        return new()
        {
            Dimensions = options.Dimensions, IfMatchETag = copy.IfMatchETag, PreserveProperties = copy.PreserveProperties,
            PreserveContentType = copy.PreserveContentType, PreserveContentHash = copy.PreserveContentHash,
            PreserveExpiration = copy.PreserveExpiration, ExpiresAtOverride = copy.ExpiresAtOverride,
            ContentType = copy.ContentType, Properties = copy.Properties, OverwriteMode = copy.OverwriteMode
        };
    }

}
