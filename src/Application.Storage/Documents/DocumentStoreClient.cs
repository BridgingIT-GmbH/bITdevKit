// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Storage;

using BridgingIT.DevKit.Common;

/// <summary>Validates, serializes, hashes, and coordinates typed document operations.</summary>
/// <typeparam name="T">The document type.</typeparam>
/// <example><code>var client = new DocumentStoreClient&lt;Person&gt;(provider);</code></example>
public class DocumentStoreClient<T> : IDocumentStoreClient<T>, IDocumentStoreProviderAccessor, IDocumentStoreClientIdentity where T : class, new()
{
    private readonly DocumentTypeIdentity type = DocumentTypeIdentity.For<T>();
    private readonly ISerializer serializer;
    private readonly DocumentStoreOptions options;
    private readonly TimeProvider timeProvider;
    private readonly IReadOnlyList<IDocumentPayloadTransform> transforms;
    private readonly IReadOnlyDictionary<string, IDocumentPayloadTransform> transformsById;
    private readonly string filterProviderName;
    private readonly IContinuationTokenProtector filterTokenProtector;

    /// <summary>Initializes a document client.</summary>
    /// <param name="provider">The serialized persistence provider.</param>
    /// <param name="serializer">The logical document serializer.</param>
    /// <param name="options">Document safety options.</param>
    /// <param name="timeProvider">The operation clock.</param>
    /// <param name="transforms">The ordered payload transforms applied during serialization and deserialization.</param>
    /// <param name="clientName">The normalized client name used to identify this registration.</param>
    /// <example><code>var client = new DocumentStoreClient&lt;Person&gt;(provider);</code></example>
    public DocumentStoreClient(
        IDocumentStoreProvider provider,
        ISerializer serializer = null,
        DocumentStoreOptions options = null,
        TimeProvider timeProvider = null,
        IEnumerable<IDocumentPayloadTransform> transforms = null,
        string clientName = "default")
        : this(provider, serializer, options, timeProvider, transforms, clientName, null, null)
    {
    }

    /// <summary>Initializes a document client with a registered provider identity and filter continuation token protection.</summary>
    public DocumentStoreClient(IDocumentStoreProvider provider, ISerializer serializer, DocumentStoreOptions options,
        TimeProvider timeProvider, IEnumerable<IDocumentPayloadTransform> transforms, string clientName,
        string providerName, IContinuationTokenProtector protector)
    {
        EnsureArg.IsNotNull(provider, nameof(provider));
        this.Provider = provider;
        this.serializer = serializer ?? new SystemTextJsonSerializer();
        this.options = options ?? new DocumentStoreOptions();
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.ClientName = string.IsNullOrWhiteSpace(clientName) ? "default" : clientName.Trim().ToLowerInvariant();
        this.transforms = transforms?.ToArray() ?? [];
        this.transformsById = this.transforms.ToDictionary(x => x.Identifier, StringComparer.Ordinal);
        this.filterProviderName = providerName ?? provider.GetType().FullName;
        this.filterTokenProtector = protector;
    }

    /// <summary>Gets the provider used by this client.</summary>
    protected IDocumentStoreProvider Provider { get; }

    /// <inheritdoc />
    public string ClientName { get; }

    IDocumentStoreProvider IDocumentStoreProviderAccessor.Provider => this.Provider;

    /// <inheritdoc />
    public async Task<Result<DocumentInfoPage>> ListPageAsync(DocumentFilterScope scope, FilterModel filter, string continuationToken,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var prepared = DocumentFilterQuery.Prepare(scope, filter, continuationToken, this.filterProviderName,
            this.ClientName, this.type.Value, this.options, this.Provider.Capabilities, this.filterTokenProtector);
        if (prepared.IsFailure) return prepared.Wrap<DocumentInfoPage>();

        var (query, pageSize, hash) = prepared.Value;
        var page = await this.Provider.ListPageAsync(this.type, query, this.timeProvider.GetUtcNow(), pageSize, cancellationToken).ConfigureAwait(false);
        if (page.IsFailure) return page;

        var token = StorageFilterQuery.WrapPosition(page.Value.ContinuationToken, DocumentFilterQuery.Purpose,
            this.filterProviderName, this.ClientName, this.type.Value, hash, this.filterTokenProtector, DocumentFilterQuery.IsValidPosition);
        if (token.IsFailure) return Result<DocumentInfoPage>.Failure(new DocumentStoreProviderError(token.Errors.First().Message));

        return Result<DocumentInfoPage>.Success(new()
        {
            Items = page.Value.Items,
            ContinuationToken = token.Value
        });
    }

    /// <inheritdoc />
    public async Task<Result<DocumentEntry<T>>> GetAsync(DocumentKey key, CancellationToken cancellationToken = default)
    {
        var validation = ValidateKey(key);
        if (validation.IsFailure)
        {
            return Result<DocumentEntry<T>>.Failure(validation);
        }

        var result = await this.Provider.GetAsync(this.type, key, this.timeProvider.GetUtcNow(), cancellationToken);
        return result.IsFailure ? result.Wrap<DocumentEntry<T>>() : await this.DeserializeAsync(result.Value, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Result<IReadOnlyList<Result<DocumentEntry<T>>>>> GetManyAsync(
        IReadOnlyList<DocumentKey> keys,
        CancellationToken cancellationToken = default)
    {
        if (keys is null)
        {
            return Result<IReadOnlyList<Result<DocumentEntry<T>>>>.Failure(new DocumentStoreInvalidQueryError("Keys must not be null."));
        }

        if (keys.Any(x => ValidateKey(x).IsFailure))
        {
            return Result<IReadOnlyList<Result<DocumentEntry<T>>>>.Failure(new DocumentStoreInvalidQueryError("PartitionKey and RowKey must not be null or whitespace."));
        }

        if (keys.Count > this.options.MaxTake)
        {
            return Result<IReadOnlyList<Result<DocumentEntry<T>>>>.Failure(new DocumentStoreInvalidQueryError($"GetMany accepts at most {this.options.MaxTake} keys."));
        }

        if (keys.Count == 0)
        {
            return Result<IReadOnlyList<Result<DocumentEntry<T>>>>.Success([]);
        }

        var distinct = keys.Distinct().ToArray();
        var cutoff = this.timeProvider.GetUtcNow();
        var found = new Dictionary<DocumentKey, Result<DocumentEntry<T>>>(distinct.Length);
        if (this.Provider is IDocumentStoreBatchGetProvider batchProvider)
        {
            var batch = await batchProvider.GetManyAsync(this.type, distinct, cutoff, cancellationToken);
            if (batch.IsFailure)
            {
                return batch.Wrap<IReadOnlyList<Result<DocumentEntry<T>>>>();
            }

            foreach (var stored in batch.Value)
            {
                found[stored.Key] = await this.DeserializeAsync(stored, cancellationToken);
            }
        }
        else
        {
            foreach (var key in distinct)
            {
                var stored = await this.Provider.GetAsync(this.type, key, cutoff, cancellationToken);
                found[key] = stored.IsFailure ? stored.Wrap<DocumentEntry<T>>() : await this.DeserializeAsync(stored.Value, cancellationToken);
            }
        }

        var results = new Result<DocumentEntry<T>>[keys.Count];
        for (var index = 0; index < results.Length; index++)
        {
            results[index] = found.TryGetValue(keys[index], out var entry)
                ? entry
                : Result<DocumentEntry<T>>.Failure(new DocumentStoreNotFoundError());
        }

        return Result<IReadOnlyList<Result<DocumentEntry<T>>>>.Success(results);
    }

    /// <inheritdoc />
    public async Task<Result<DocumentPage<T>>> FindPageAsync(DocumentQuery query, CancellationToken cancellationToken = default)
    {
        var validation = DocumentQueryValidator.ValidatePage<T>("find", this.type.Value, query, this.Provider.Capabilities, this.options);
        if (validation.IsFailure)
        {
            return Result<DocumentPage<T>>.Failure(validation);
        }

        var visibilityCutoff = validation.Value.ContinuationToken?.VisibilityCutoff ?? this.timeProvider.GetUtcNow();
        var result = await this.Provider.FindPageAsync(this.type, query, visibilityCutoff, cancellationToken);
        if (result.IsFailure)
        {
            return result.Wrap<DocumentPage<T>>();
        }

        var items = new List<DocumentEntry<T>>(result.Value.Items.Count);
        foreach (var stored in result.Value.Items)
        {
            var item = await this.DeserializeAsync(stored, cancellationToken);
            if (item.IsFailure)
            {
                return item.Wrap<DocumentPage<T>>();
            }

            items.Add(item.Value);
        }

        return Result<DocumentPage<T>>.Success(new DocumentPage<T>
        {
            Items = items,
            ContinuationToken = result.Value.ContinuationToken
        });
    }

    /// <inheritdoc />
    public Task<Result<DocumentKeyPage>> ListPageAsync(DocumentQuery query, CancellationToken cancellationToken = default)
    {
        var validation = DocumentQueryValidator.ValidatePage<T>("list", this.type.Value, query, this.Provider.Capabilities, this.options);
        var visibilityCutoff = validation.IsSuccess
            ? validation.Value.ContinuationToken?.VisibilityCutoff ?? this.timeProvider.GetUtcNow()
            : default;
        return validation.IsFailure
            ? Task.FromResult(Result<DocumentKeyPage>.Failure(validation))
            : this.Provider.ListPageAsync(this.type, query, visibilityCutoff, cancellationToken);
    }

    /// <inheritdoc />
    public Task<Result<long>> CountAsync(DocumentCountQuery query, CancellationToken cancellationToken = default)
    {
        var validation = DocumentQueryValidator.ValidateCount<T>("count", query, this.Provider.Capabilities, this.options);
        return validation.IsFailure
            ? Task.FromResult(Result<long>.Failure(validation))
            : this.Provider.CountAsync(this.type, query, this.timeProvider.GetUtcNow(), cancellationToken);
    }

    /// <inheritdoc />
    public Task<Result<bool>> ExistsAsync(DocumentKey key, CancellationToken cancellationToken = default)
    {
        var validation = ValidateKey(key);
        return validation.IsFailure
            ? Task.FromResult(Result<bool>.Failure((IResult)validation))
            : this.Provider.ExistsAsync(this.type, key, this.timeProvider.GetUtcNow(), cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Result<DocumentInfo>> UpsertAsync(
        DocumentKey key,
        T value,
        DocumentWriteOptions options = null,
        CancellationToken cancellationToken = default)
    {
        var prepared = await this.PrepareWriteAsync(key, value, options, cancellationToken);
        if (prepared.IsFailure)
        {
            return prepared.Wrap<DocumentInfo>();
        }

        try
        {
            var written = await this.Provider.UpsertAsync(this.type, prepared.Value.Write, cancellationToken);
            return written.IsFailure
                ? written
                : Result<DocumentInfo>.Success(written.Value with { ContentLength = prepared.Value.ContentLength, StoredContentLength = prepared.Value.Write.StoredContentLength }).WithMessages(written.Messages);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Result<DocumentInfo>.Failure(new DocumentStoreSerializationError("Document serialization failed.", ex));
        }
    }

    /// <inheritdoc />
    public async Task<Result<DocumentBatchResult<DocumentInfo>>> UpsertManyAsync(
        IReadOnlyCollection<DocumentWrite<T>> writes,
        CancellationToken cancellationToken = default)
    {
        if (writes is null)
        {
            return Result<DocumentBatchResult<DocumentInfo>>.Failure(new DocumentStoreInvalidQueryError("Writes must not be null."));
        }

        if (writes.Any(write => write?.Options?.Dimensions is not null) && this.Provider.Capabilities?.Dimensions?.SupportsDimensions != true)
            return Result<DocumentBatchResult<DocumentInfo>>.Failure(new DocumentDimensionsNotSupportedError());
        var materialized = writes.ToArray();
        if (materialized.Any(x => x is null || ValidateKey(x.Key).IsFailure || x.Value is null))
        {
            return Result<DocumentBatchResult<DocumentInfo>>.Failure(new DocumentStoreInvalidQueryError("Every write must contain a valid key and value."));
        }

        return this.Provider is IDocumentStoreBulkWriteProvider bulkProvider
            ? await this.UpsertManyBulkAsync(bulkProvider, materialized, cancellationToken)
            : await this.UpsertManySequentialAsync(materialized, cancellationToken);
    }

    private async Task<Result<DocumentBatchResult<DocumentInfo>>> UpsertManySequentialAsync(
        DocumentWrite<T>[] materialized,
        CancellationToken cancellationToken)
    {
        var completed = new List<DocumentInfo>(materialized.Length);
        foreach (var write in materialized)
        {
            var result = await this.UpsertAsync(write.Key, write.Value, write.Options, cancellationToken);
            if (result.IsFailure)
            {
                var prefix = Result<DocumentBatchResult<DocumentInfo>>.Success(new()
                {
                    Items = completed,
                    FailedKey = write.Key,
                    FailedKeys = [write.Key]
                }).WithMessages(result.Messages);
                return result.HasError<DocumentStoreIndeterminateOperationError>() ? prefix.WithErrors(result.Errors) : prefix;
            }

            completed.Add(result.Value);
        }

        return Result<DocumentBatchResult<DocumentInfo>>.Success(new() { Items = completed });
    }

    private async Task<Result<DocumentBatchResult<DocumentInfo>>> UpsertManyBulkAsync(
        IDocumentStoreBulkWriteProvider bulkProvider,
        DocumentWrite<T>[] materialized,
        CancellationToken cancellationToken)
    {
        // Prepare in input order until the first write that cannot be prepared. The writes before it still go to the
        // provider, as they would have been committed one by one.
        var prepared = new List<PreparedWrite>(materialized.Length);
        DocumentWrite<T> preparationFailedWrite = null;
        IReadOnlyList<string> preparationMessages = null;
        foreach (var write in materialized)
        {
            var result = await this.PrepareWriteAsync(write.Key, write.Value, write.Options, cancellationToken);
            if (result.IsFailure)
            {
                preparationFailedWrite = write;
                preparationMessages = result.Messages;
                break;
            }

            prepared.Add(result.Value);
        }

        var completed = new List<DocumentInfo>(prepared.Count);
        if (prepared.Count > 0)
        {
            var batch = await bulkProvider.UpsertManyAsync(this.type, prepared.Select(x => x.Write).ToArray(), cancellationToken);
            if (batch.IsFailure)
            {
                if (batch.Value is not { } prefix) return batch;
                return Result<DocumentBatchResult<DocumentInfo>>.Failure(prefix with
                {
                    Items = prefix.Items.Select((item, index) => item with { ContentLength = prepared[index].ContentLength, StoredContentLength = prepared[index].Write.StoredContentLength }).ToArray()
                }).WithErrors(batch.Errors).WithMessages(batch.Messages);
            }

            for (var index = 0; index < batch.Value.Items.Count; index++)
            {
                completed.Add(batch.Value.Items[index] with { ContentLength = prepared[index].ContentLength, StoredContentLength = prepared[index].Write.StoredContentLength });
            }

            if (batch.Value.FailedKey is not null)
            {
                return Result<DocumentBatchResult<DocumentInfo>>.Success(new()
                {
                    Items = completed,
                    FailedKey = batch.Value.FailedKey,
                    FailedKeys = batch.Value.FailedKeys
                }).WithMessages(batch.Messages);
            }
        }

        return preparationFailedWrite is null
            ? Result<DocumentBatchResult<DocumentInfo>>.Success(new() { Items = completed })
            : Result<DocumentBatchResult<DocumentInfo>>.Success(new()
            {
                Items = completed,
                FailedKey = preparationFailedWrite.Key,
                FailedKeys = [preparationFailedWrite.Key]
            }).WithMessages(preparationMessages);
    }

    private async Task<Result<PreparedWrite>> PrepareWriteAsync(
        DocumentKey key,
        T value,
        DocumentWriteOptions options,
        CancellationToken cancellationToken)
    {
        var validation = ValidateKey(key);
        if (validation.IsFailure)
        {
            return Result<PreparedWrite>.Failure(validation);
        }

        if (value is null)
        {
            return Result<PreparedWrite>.Failure(new DocumentStoreInvalidQueryError("Document value must not be null."));
        }

        if (options?.Dimensions is not null && !this.Provider.Capabilities.Dimensions.SupportsDimensions)
            return Result<PreparedWrite>.Failure(new DocumentDimensionsNotSupportedError());
        options ??= new DocumentWriteOptions();
        var condition = DocumentWriteValidator.Validate(options);
        if (condition.IsFailure) return Result<PreparedWrite>.Failure(condition);
        var applicationProperties = DocumentPropertyValues.Clone(options.Properties);
        var propertiesValidation = DocumentPropertyValues.Validate(applicationProperties);
        if (propertiesValidation.IsFailure)
        {
            return Result<PreparedWrite>.Failure(propertiesValidation);
        }

        try
        {
            using var stream = new MemoryStream();
            this.serializer.Serialize(value, stream);
            var content = stream.ToArray();
            if (content.LongLength > this.options.MaxDocumentSize)
            {
                return Result<PreparedWrite>.Failure(new DocumentStoreSizeLimitError($"Document size {content.LongLength} exceeds {this.options.MaxDocumentSize} bytes."));
            }

            var hash = ContentHashHelper.ComputeSha256(content);
            if (!string.IsNullOrWhiteSpace(options.ExpectedContentHash) &&
                !string.Equals(hash, options.ExpectedContentHash, StringComparison.OrdinalIgnoreCase))
            {
                return Result<PreparedWrite>.Failure(new DocumentStoreIntegrityError("Serialized content does not match ExpectedContentHash."));
            }

            var storedContent = content;
            var transformDescriptors = new List<ContentTransformDescriptor>(this.transforms.Count);
            foreach (var transform in this.transforms)
            {
                if (!transform.AppliesToWrites) continue;
                var metadata = new PropertyBag();
                storedContent = await transform.WriteAsync(storedContent, metadata, cancellationToken);
                transformDescriptors.Add(new() { Id = transform.Identifier, Properties = metadata.Clone() });
            }

            var storedHash = ContentHashHelper.ComputeSha256(storedContent);
            var transformMetadata = new PropertyBag();
            transformMetadata.Set("bdk_transform_envelope", ContentTransformEnvelopeCodec.Encode(new()
            {
                LogicalLength = content.LongLength,
                LogicalContentHash = hash,
                StoredLength = storedContent.LongLength,
                StoredContentHash = storedHash,
                Transforms = transformDescriptors
            }));
            var expiration = ExpirationHelper.Resolve(options.Expiration, null, this.timeProvider);
            return Result<PreparedWrite>.Success(new PreparedWrite(
                new StoredDocumentWrite
                {
                    Key = key,
                    Content = storedContent,
                    ContentLength = content.LongLength,
                    StoredContentLength = storedContent.LongLength,
                    ContentHash = hash,
                    StoredContentHash = storedHash,
                    TransformMetadata = transformMetadata,
                    Dimensions = options.Dimensions,
                    Properties = applicationProperties,
                    ExpiresAt = expiration,
                    PreserveExpiration = options.Expiration.Mode == ExpirationChangeMode.Preserve,
                    Options = options
                },
                content.LongLength));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Result<PreparedWrite>.Failure(new DocumentStoreSerializationError("Document serialization failed.", ex));
        }
    }

    private sealed record PreparedWrite(StoredDocumentWrite Write, long ContentLength);

    /// <inheritdoc />
    public Task<Result<DocumentInfo>> UpdateDimensionsAsync(DocumentDimensionsUpdate update, CancellationToken cancellationToken = default)
    {
        if (!this.Provider.Capabilities.Dimensions.SupportsDimensions)
            return Task.FromResult(Result<DocumentInfo>.Failure(new DocumentDimensionsNotSupportedError()));
        if (update is null || update.Dimensions is null || ValidateKey(update.Key).IsFailure)
            return Task.FromResult(Result<DocumentInfo>.Failure(new DocumentStoreInvalidQueryError("Dimension update key and replacement collection are required.")));
        var condition = DocumentWriteValidator.Validate(new DocumentDeleteOptions { IfMatchETag = update.IfMatchETag });
        return condition.IsFailure ? Task.FromResult(Result<DocumentInfo>.Failure(condition)) : this.Provider.UpdateDimensionsAsync(this.type, update, cancellationToken);
    }

    /// <inheritdoc />
    public Task<Result<DocumentInfo>> UpdatePropertiesAsync(DocumentPropertiesUpdate update, CancellationToken cancellationToken = default)
    {
        if (update is null || ValidateKey(update.Key).IsFailure)
        {
            return Task.FromResult(Result<DocumentInfo>.Failure(new DocumentStoreInvalidQueryError("A valid properties update is required.")));
        }

        var condition = DocumentWriteValidator.Validate(update);
        if (condition.IsFailure) return Task.FromResult(Result<DocumentInfo>.Failure(condition));
        var properties = DocumentPropertyValues.Clone(update.Properties);
        var propertiesValidation = DocumentPropertyValues.Validate(properties);
        if (propertiesValidation.IsFailure)
        {
            return Task.FromResult(Result<DocumentInfo>.Failure(propertiesValidation));
        }

        var expiresAt = ExpirationHelper.Resolve(update.Expiration, null, this.timeProvider);
        return this.Provider.UpdatePropertiesAsync(
            this.type,
            update with { Properties = properties },
            expiresAt,
            update.Expiration.Mode == ExpirationChangeMode.Preserve,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<Result> DeleteAsync(DocumentKey key, DocumentDeleteOptions options = null, CancellationToken cancellationToken = default)
    {
        var validation = ValidateKey(key);
        if (validation.IsSuccess) validation = DocumentWriteValidator.Validate(options);
        return validation.IsFailure
            ? Task.FromResult(validation)
            : this.Provider.DeleteAsync(this.type, key, options, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Result<DocumentBatchResult<DocumentKey>>> DeleteManyAsync(
        IReadOnlyCollection<DocumentDelete> deletes,
        CancellationToken cancellationToken = default)
    {
        if (deletes is null || deletes.Any(x => x is null || ValidateKey(x.Key).IsFailure || DocumentWriteValidator.Validate(x.Options).IsFailure))
        {
            return Result<DocumentBatchResult<DocumentKey>>.Failure(new DocumentStoreInvalidQueryError("Every delete must contain a valid key."));
        }

        if (this.Provider is IDocumentStoreBulkWriteProvider bulkProvider)
        {
            return deletes.Count == 0
                ? Result<DocumentBatchResult<DocumentKey>>.Success(new())
                : await bulkProvider.DeleteManyAsync(this.type, deletes.ToArray(), cancellationToken);
        }

        var completed = new List<DocumentKey>(deletes.Count);
        foreach (var delete in deletes)
        {
            var result = await this.DeleteAsync(delete.Key, delete.Options, cancellationToken);
            if (result.IsFailure)
            {
                return Result<DocumentBatchResult<DocumentKey>>.Success(new()
                {
                    Items = completed,
                    FailedKey = delete.Key,
                    FailedKeys = [delete.Key]
                }).WithMessages(result.Messages);
            }

            completed.Add(delete.Key);
        }

        return Result<DocumentBatchResult<DocumentKey>>.Success(new() { Items = completed });
    }

    private async Task<Result<DocumentEntry<T>>> DeserializeAsync(StoredDocument stored, CancellationToken cancellationToken)
    {
        try
        {
            var storedHash = ContentHashHelper.ComputeSha256(stored.Content);
            if (!string.Equals(storedHash, stored.StoredContentHash, StringComparison.OrdinalIgnoreCase))
            {
                return Result<DocumentEntry<T>>.Failure(new DocumentStoreIntegrityError());
            }

            var encodedEnvelope = stored.TransformMetadata?.Get<string>("bdk_transform_envelope");
            if (string.IsNullOrWhiteSpace(encodedEnvelope))
            {
                return Result<DocumentEntry<T>>.Failure(new DocumentStoreSerializationError("Document transform envelope is missing."));
            }

            var envelope = ContentTransformEnvelopeCodec.Decode(encodedEnvelope);
            if (envelope.StoredLength != stored.Content.LongLength || envelope.StoredLength != stored.StoredContentLength || envelope.LogicalLength != stored.ContentLength ||
                !string.Equals(envelope.StoredContentHash, stored.StoredContentHash, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(envelope.LogicalContentHash, stored.ContentHash, StringComparison.OrdinalIgnoreCase))
            {
                return Result<DocumentEntry<T>>.Failure(new DocumentStoreIntegrityError());
            }

            // The provider returns a snapshot it owns, so the first reverse transform can read it without a defensive copy.
            var logicalContent = stored.Content;
            for (var index = envelope.Transforms.Count - 1; index >= 0; index--)
            {
                var descriptor = envelope.Transforms[index];
                if (!this.transformsById.TryGetValue(descriptor.Id, out var transform))
                {
                    return Result<DocumentEntry<T>>.Failure(new DocumentStoreSerializationError($"Document transform '{descriptor.Id}' is not registered."));
                }

                logicalContent = await transform.ReadAsync(logicalContent, DocumentPropertyValues.Clone(descriptor.Properties), cancellationToken);
            }

            if (envelope.LogicalLength != logicalContent.LongLength ||
                !string.Equals(ContentHashHelper.ComputeSha256(logicalContent), stored.ContentHash, StringComparison.OrdinalIgnoreCase))
            {
                return Result<DocumentEntry<T>>.Failure(new DocumentStoreIntegrityError());
            }

            using var stream = new MemoryStream(logicalContent, writable: false);
            var value = this.serializer.Deserialize<T>(stream);
            return value is null
                ? Result<DocumentEntry<T>>.Failure(new DocumentStoreSerializationError("Document deserialized to null."))
                : Result<DocumentEntry<T>>.Success(new DocumentEntry<T>
                {
                    Key = stored.Key,
                    Value = value,
                    ETag = stored.ETag,
                    ContentHash = stored.ContentHash,
                    ContentLength = logicalContent.LongLength,
                    StoredContentLength = stored.StoredContentLength,
                    CreatedAt = stored.CreatedAt,
                    LastModifiedAt = stored.LastModifiedAt,
                    ExpiresAt = stored.ExpiresAt,
                    Dimensions = stored.Dimensions,
                    Properties = DocumentPropertyValues.Clone(stored.Properties) ?? new PropertyBag()
                });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Result<DocumentEntry<T>>.Failure(new DocumentStoreSerializationError("Document deserialization failed.", ex));
        }
    }

    private static Result ValidateKey(DocumentKey key)
    {
        if (string.IsNullOrWhiteSpace(key.PartitionKey) || string.IsNullOrWhiteSpace(key.RowKey))
        {
            return Result.Failure(new DocumentStoreInvalidQueryError("PartitionKey and RowKey must not be null or whitespace."));
        }

        return Result.Success();
    }
}
