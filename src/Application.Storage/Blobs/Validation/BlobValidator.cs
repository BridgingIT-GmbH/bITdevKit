// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Storage;

/// <summary>
/// Validates provider-neutral blob operation models.
/// </summary>
/// <example>
/// <code>
/// var validation = BlobValidator.Validate(upload, options);
/// </code>
/// </example>
public static class BlobValidator
{
    /// <summary>
    /// Validates a blob key.
    /// </summary>
    /// <param name="key">The blob key to validate.</param>
    /// <returns>A success result when the key has required values.</returns>
    /// <example>
    /// <code>
    /// var validation = BlobValidator.Validate(new BlobKey("reports", "2026/06/report.pdf"));
    /// </code>
    /// </example>
    public static Result Validate(BlobKey key)
    {
        if (key is null)
        {
            return Result.Failure(new BlobStoreValidationError("Blob key is required."));
        }

        if (string.IsNullOrWhiteSpace(key.Container))
        {
            return Result.Failure(new BlobStoreValidationError("Blob key container is required."));
        }

        if (string.IsNullOrWhiteSpace(key.Name))
        {
            return Result.Failure(new BlobStoreValidationError("Blob key name is required."));
        }

        return Result.Success();
    }

    /// <summary>
    /// Validates a blob upload model before provider execution.
    /// </summary>
    /// <param name="upload">The upload model to validate.</param>
    /// <param name="options">The blob store options used for size checks.</param>
    /// <returns>A success result when the upload is valid.</returns>
    /// <example>
    /// <code>
    /// var validation = BlobValidator.Validate(upload, options);
    /// </code>
    /// </example>
    public static Result Validate(BlobUpload upload, BlobStoreOptions options = null)
    {
        options ??= new BlobStoreOptions();

        var optionsResult = options.Validate();
        if (optionsResult.IsFailure)
        {
            return optionsResult;
        }

        if (upload is null)
        {
            return Result.Failure(new BlobStoreValidationError("Blob upload is required."));
        }

        var keyResult = Validate(upload.Key);
        if (keyResult.IsFailure)
        {
            return keyResult;
        }

        if (upload.Content is null)
        {
            return Result.Failure(new BlobStoreValidationError("Blob upload content stream is required."));
        }

        if (!upload.Content.CanRead)
        {
            return Result.Failure(new BlobStoreValidationError("Blob upload content stream must be readable."));
        }

        if (!Enum.IsDefined(typeof(BlobOverwriteMode), upload.OverwriteMode))
        {
            return Result.Failure(new BlobStoreValidationError("Blob overwrite mode is invalid."));
        }

        var condition = ValidateCondition(upload.IfMatchETag, upload.OverwriteMode == BlobOverwriteMode.FailIfExists);
        if (condition.IsFailure) return condition;

        var propertiesValidation = BlobPropertyValues.Validate(upload.Properties);
        if (propertiesValidation.IsFailure)
        {
            return propertiesValidation;
        }

        var contentTypeResult = ValidateContentType(upload.ContentType);
        if (contentTypeResult.IsFailure)
        {
            return contentTypeResult;
        }

        var hashResult = BlobContentHash.ValidateExpectedHash(upload.ExpectedContentHash);
        if (hashResult.IsFailure)
        {
            return hashResult;
        }

        return BlobSizeLimit.ValidateKnownLength(upload.Content, options.MaxBlobSize);
    }

    /// <summary>
    /// Validates a blob properties update model before provider execution.
    /// </summary>
    /// <param name="update">The properties update model to validate.</param>
    /// <returns>A success result when the update is valid.</returns>
    /// <example>
    /// <code>
    /// var validation = BlobValidator.Validate(update);
    /// </code>
    /// </example>
    public static Result Validate(BlobPropertiesUpdate update)
    {
        if (update is null)
        {
            return Result.Failure(new BlobStoreValidationError("Blob properties update is required."));
        }

        var keyResult = Validate(update.Key);
        if (keyResult.IsFailure)
        {
            return keyResult;
        }

        var propertiesValidation = BlobPropertyValues.Validate(update.Properties);
        if (propertiesValidation.IsFailure)
        {
            return propertiesValidation;
        }

        var condition = ValidateCondition(update.IfMatchETag);
        return condition.IsFailure ? condition : ValidateContentType(update.ContentType);
    }

    /// <summary>Validates a provider-facing upload without changing its preserve semantics.</summary>
    /// <param name="upload">The stored upload.</param>
    /// <param name="options">The size limits.</param>
    /// <returns>The input validation result.</returns>
    /// <example><code>var result = BlobValidator.Validate(upload, options);</code></example>
    public static Result Validate(StoredBlobUpload upload, BlobStoreOptions options = null) => upload?.OriginalLength is < 0 ? Result.Failure(new BlobStoreValidationError("Original payload length cannot be negative.")) : Validate(upload is null ? null : new BlobUpload
    {
        Key = upload.Key, Content = upload.Content, ContentType = upload.ContentType,
        ExpectedContentHash = upload.ExpectedContentHash, ExpiresAt = upload.ExpiresAt,
        OverwriteMode = upload.OverwriteMode, Properties = upload.Properties, IfMatchETag = upload.IfMatchETag
    }, options);

    /// <summary>Validates a provider-facing metadata update.</summary>
    /// <param name="update">The stored update.</param>
    /// <returns>The input validation result.</returns>
    /// <example><code>var result = BlobValidator.Validate(update);</code></example>
    public static Result Validate(StoredBlobPropertiesUpdate update) => Validate(update is null ? (BlobPropertiesUpdate)null : new BlobPropertiesUpdate
    {
        Key = update.Key, ContentType = update.ContentType, ExpiresAt = update.ExpiresAt,
        Properties = update.Properties, IfMatchETag = update.IfMatchETag
    });

    /// <summary>Validates optional exact-delete conditions.</summary>
    /// <example><code>var result = BlobValidator.Validate(new BlobDeleteOptions());</code></example>
    public static Result Validate(BlobDeleteOptions options) => ValidateCondition(options?.IfMatchETag);

    /// <summary>Validates a concrete version condition and its create-only combination.</summary>
    /// <example><code>var result = BlobValidator.ValidateCondition(etag);</code></example>
    public static Result ValidateCondition(string etag, bool createOnly = false) =>
        etag?.Trim() == "*" || (createOnly && !string.IsNullOrWhiteSpace(etag))
            ? Result.Failure(new BlobStoreValidationError("A concrete ETag cannot be combined with create-only; wildcard ETags are unsupported."))
            : Result.Success();

    private static Result ValidateContentType(ContentType? contentType)
    {
        if (contentType is null)
        {
            return Result.Success();
        }

        return string.IsNullOrWhiteSpace(contentType.Value.MimeType())
            ? Result.Failure(new BlobStoreValidationError("ContentType must map to a MIME type."))
            : Result.Success();
    }
}
