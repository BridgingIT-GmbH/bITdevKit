// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework.Storage;

using System.Buffers;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using System.Transactions;
using Application.Storage;
using BridgingIT.DevKit.Common;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using IsolationLevel = System.Data.IsolationLevel;

/// <summary>
/// Provides the Entity Framework blob-store provider.
/// </summary>
/// <remarks>
/// Resolves operation-scoped <typeparamref name="TContext" /> instances and persists blob metadata and content chunks
/// through EF Core.
/// </remarks>
/// <typeparam name="TContext">The EF Core context type that implements <see cref="IBlobStoreContext" />.</typeparam>
/// <example>
/// <code>
/// services.AddBlobStorage()
///     .WithEntityFrameworkClient&lt;AppDbContext&gt;("reports");
/// </code>
/// </example>
public sealed partial class EntityFrameworkBlobStoreProvider<TContext> : EntityFrameworkBlobStoreProvider, IBlobStoreProvider, IBlobStoreBatchDownloadProvider, IBlobStoreRetentionProvider, IBlobStoreContainerCatalog
    where TContext : DbContext, IBlobStoreContext
{
    /// <summary>
    /// Defines the provider name used for diagnostics and continuation-token binding.
    /// </summary>
    public const string ProviderName = "Entity Framework";

    private readonly IServiceScopeFactory scopeFactory;
    private readonly BlobDimensionNameResolver<TContext> dimensionNames;
    private readonly BlobStoreOptions options;
    private readonly IContinuationTokenProtector continuationTokenProtector;
    private readonly IMetricsService metricsService;
    private readonly ILogger logger;
    private readonly string storeName;
    private readonly TimeProvider timeProvider;
    private readonly string leaseOwner = $"{Environment.MachineName}:{Guid.NewGuid():N}";

    // Per instance on purpose: EF binds a compiled query to the first provider it runs against, and the same
    // TContext type can be used with different database providers in one process.
    private readonly Func<TContext, string, string, long, IAsyncEnumerable<BlobInlineReadRow>> readBlobWithInlineContentQuery =
        EF.CompileAsyncQuery((TContext dbContext, string containerHash, string nameHash, long inlineLimit) =>
            from b in dbContext.StorageBlobs.AsNoTracking()
            where b.ContainerHash == containerHash && b.NameHash == nameHash
            join c in dbContext.StorageBlobChunks.AsNoTracking().Where(c => c.Index == 0)
                on b.Id equals c.BlobId into chunks
            from c in chunks.DefaultIfEmpty()
            select new BlobInlineReadRow
            {
                Blob = b,
                Content = b.Length <= inlineLimit ? c.Content : null,
                ChunkLength = b.Length <= inlineLimit && c != null ? (int?)c.Length : null
            });

    // Same projection for many blobs of one container, the name hashes travel as one collection parameter.
    private readonly Func<TContext, string, string[], long, IAsyncEnumerable<BlobInlineReadRow>> readBlobsWithInlineContentQuery =
        EF.CompileAsyncQuery((TContext dbContext, string containerHash, string[] nameHashes, long inlineLimit) =>
            from b in dbContext.StorageBlobs.AsNoTracking()
            where b.ContainerHash == containerHash && nameHashes.Contains(b.NameHash)
            join c in dbContext.StorageBlobChunks.AsNoTracking().Where(c => c.Index == 0)
                on b.Id equals c.BlobId into chunks
            from c in chunks.DefaultIfEmpty()
            select new BlobInlineReadRow
            {
                Blob = b,
                Content = b.Length <= inlineLimit ? c.Content : null,
                ChunkLength = b.Length <= inlineLimit && c != null ? (int?)c.Length : null
            });

    /// <summary>
    /// Initializes a new instance of the <see cref="EntityFrameworkBlobStoreProvider{TContext}" /> class for
    /// DI-managed usage with fresh scoped contexts per operation.
    /// </summary>
    /// <param name="scopeFactory">The root scope factory used to create provider-owned operation contexts.</param>
    /// <param name="options">The blob-store options.</param>
    /// <param name="continuationTokenProtector">The optional continuation-token protector.</param>
    /// <param name="metricsService">The optional shared metrics service for chunk-flush metrics.</param>
    /// <param name="loggerFactory">The optional logger factory for chunk-flush diagnostics.</param>
    /// <param name="storeName">The low-cardinality named-store identifier.</param>
    /// <example>
    /// <code>
    /// var provider = new EntityFrameworkBlobStoreProvider&lt;AppDbContext&gt;(scopeFactory);
    /// </code>
    /// </example>
    public EntityFrameworkBlobStoreProvider(
        IServiceScopeFactory scopeFactory,
        BlobStoreOptions options,
        IContinuationTokenProtector continuationTokenProtector,
        IMetricsService metricsService,
        ILoggerFactory loggerFactory,
        string storeName)
        : this(scopeFactory, options, continuationTokenProtector, metricsService, loggerFactory, storeName, null)
    {
    }

    /// <summary>Initializes an EF blob store using the supplied clock.</summary>
    /// <param name="scopeFactory">The root scope factory for operation contexts.</param>
    /// <param name="options">The blob-store options.</param>
    /// <param name="continuationTokenProtector">The optional continuation-token protector.</param>
    /// <param name="metricsService">The optional shared metrics service.</param>
    /// <param name="loggerFactory">The optional logger factory.</param>
    /// <param name="storeName">The configured blob-store name.</param>
    /// <param name="timeProvider">The clock. A null value selects the system clock.</param>
    /// <example><code>var provider = new EntityFrameworkBlobStoreProvider&lt;AppDbContext&gt;(scopeFactory, timeProvider: clock);</code></example>
    public EntityFrameworkBlobStoreProvider(
        IServiceScopeFactory scopeFactory,
        BlobStoreOptions options = null,
        IContinuationTokenProtector continuationTokenProtector = null,
        IMetricsService metricsService = null,
        ILoggerFactory loggerFactory = null,
        string storeName = null,
        TimeProvider timeProvider = null)
    {
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        this.dimensionNames = new(scopeFactory);
        this.Capabilities = ResolveCapabilities(scopeFactory);
        this.options = options ?? new BlobStoreOptions();
        this.continuationTokenProtector = continuationTokenProtector;
        this.metricsService = metricsService;
        this.logger = (loggerFactory ?? NullLoggerFactory.Instance)
            .CreateLogger<EntityFrameworkBlobStoreProvider<TContext>>();
        this.storeName = string.IsNullOrWhiteSpace(storeName) ? "default" : storeName;
    }

    /// <summary>Resolves engine metadata through an owned scope without opening a connection.</summary>
    public static BlobStoreProviderCapabilities GetCapabilities(IServiceProvider services) =>
        ResolveCapabilities(services.GetRequiredService<IServiceScopeFactory>());

    private static BlobStoreProviderCapabilities ResolveCapabilities(IServiceScopeFactory scopes)
    {
        using var scope = scopes.CreateScope();
        var options = scope?.ServiceProvider?.GetService<DbContextOptions<TContext>>();
        if (options is not null)
        {
            var provider = options.Extensions.SingleOrDefault(extension => extension.Info.IsDatabaseProvider);
            return CreateCapabilities(provider?.GetType().Assembly.GetName().Name);
        }

        // Direct test/host factories may register only the context, without its options service.
        var context = scope?.ServiceProvider?.GetService<TContext>();
        return CreateCapabilities(context?.Database.ProviderName);
    }

    private static BlobDimensionCapabilities CreateDimensionsCapabilities(string provider)
    {
        var qualified = provider is "Microsoft.EntityFrameworkCore.SqlServer" or "Npgsql.EntityFrameworkCore.PostgreSQL" or "Microsoft.EntityFrameworkCore.Sqlite";
        return new()
        {
            SupportsDimensions = qualified,
            SupportsMetadataUpdates = qualified,
            SupportsQueries = qualified,
            SupportsDecimalComparisons = qualified && provider != "Microsoft.EntityFrameworkCore.Sqlite"
        };
    }

    /// <inheritdoc />
    public BlobStoreProviderCapabilities Capabilities { get; }

    /// <inheritdoc />
    /// <example><code>var containers = await provider.ListContainersAsync(cancellationToken);</code></example>
    public async Task<Result<IReadOnlyList<string>>> ListContainersAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await using var scope = this.scopeFactory.CreateAsyncScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<TContext>();
            var containers = await QueryLiveBlobs(dbContext, this.timeProvider.GetUtcNow()).AsNoTracking()
                .Select(blob => new { blob.Container, blob.ContainerHash })
                .Distinct()
                .Select(blob => blob.Container)
                .ToArrayAsync(cancellationToken).ConfigureAwait(false);
            // The catalog requires ordinal ordering regardless of the database collation.
            Array.Sort(containers, StringComparer.Ordinal);
            return Result<IReadOnlyList<string>>.Success(containers);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            return Result<IReadOnlyList<string>>.Failure(SqlServerBlobErrors.ProviderError(exception));
        }
    }

    /// <summary>
    /// Creates the provider capabilities for the Entity Framework blob-store provider.
    /// </summary>
    /// <returns>The provider capability descriptor.</returns>
    /// <example>
    /// <code>
    /// var capabilities = EntityFrameworkBlobStoreProvider&lt;AppDbContext&gt;.CreateCapabilities();
    /// </code>
    /// </example>
    /// <param name="databaseProvider">The EF provider name, without connecting to the database.</param>
    public static BlobStoreProviderCapabilities CreateCapabilities(string databaseProvider = null) => new()
    {
        UsageCollection = StorageUsageProviderProfile.CapabilitiesFor(databaseProvider),
        Dimensions = CreateDimensionsCapabilities(databaseProvider),
        SupportsFilterModel = CreateDimensionsCapabilities(databaseProvider).SupportsQueries,
        SupportsContinuationPaging = true,
        SupportsPrefixListing = true,
        SupportsFullContainerScan = true,
        SupportsProperties = true,
        SupportsContentType = true,
        SupportsETag = true,
        SupportsContentHash = true,
        SupportsInternalLeases = true,
        SupportsConditionalPropertiesUpdate = true,
        SupportsStreamingUpload = true,
        SupportsStreamingDownload = true,
        SupportsExpiration = true,
        SupportsRetentionSweep = true,
        SupportsNativeRetention = true
    };

    /// <inheritdoc />
    public async Task<Result<StoredBlobInfo>> UploadAsync(
        StoredBlobUpload upload,
        CancellationToken cancellationToken = default)
    {
        if (upload?.Dimensions is not null && !this.Capabilities.Dimensions.SupportsDimensions) return Result<StoredBlobInfo>.Failure(new BlobDimensionsNotSupportedError());

        cancellationToken.ThrowIfCancellationRequested();

        var validation = BlobValidator.Validate(upload, this.options);
        if (validation.IsFailure)
        {
            return Result<StoredBlobInfo>.Failure(validation);
        }

        await using var lease = this.CreateContextLease();
        var dbContext = lease.Context;
        using var mutationGate = await AcquireMutationGateAsync(dbContext, upload.Key, cancellationToken).ConfigureAwait(false);
        await using var dimensions = upload.Dimensions is not null ? this.dimensionNames.BeginSession() : null;
        BlobSnapshot snapshot = null;
        BlobMutationLease mutationLease = null;
        IDbContextTransaction transaction = null;

        try
        {
            transaction = await this.BeginTransactionIfSupportedAsync(dbContext, cancellationToken).ConfigureAwait(false);

            var key = CreateKeyIdentity(upload.Key);
            var blob = await this.QueryExactBlob(dbContext, key).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            var now = this.timeProvider.GetUtcNow();
            if (blob is not null && IsExpired(blob, now))
            {
                if (!string.IsNullOrWhiteSpace(upload.IfMatchETag))
                {
                    await this.RollbackAsync(transaction, cancellationToken).ConfigureAwait(false);
                    return Result<StoredBlobInfo>.Failure(new BlobStoreConflictError("The blob ETag changed or the blob was deleted."));
                }

                if (!await this.TryAcquireLeaseAsync(dbContext, blob, cancellationToken, throwOnConcurrency: true).ConfigureAwait(false))
                {
                    await this.RollbackAsync(transaction, cancellationToken).ConfigureAwait(false);
                    return Result<StoredBlobInfo>.Failure(new BlobStoreLeaseError("Could not acquire the expired blob's upload lease."));
                }

                if (!dbContext.Database.IsRelational())
                {
                    var chunks = await dbContext.StorageBlobChunks.Where(chunk => chunk.BlobId == blob.Id)
                        .ToListAsync(cancellationToken).ConfigureAwait(false);
                    dbContext.StorageBlobChunks.RemoveRange(chunks);
                    if (dbContext.Model.FindEntityType(typeof(StorageBlobDimension)) is not null)
                    {
                        var values = await dbContext.Set<StorageBlobDimension>().Where(value => value.BlobId == blob.Id)
                            .ToListAsync(cancellationToken).ConfigureAwait(false);
                        dbContext.RemoveRange(values);
                    }
                }

                dbContext.StorageBlobs.Remove(blob);
                await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                blob = null;
            }

            var isNew = blob is null;

            if (blob is not null && upload.OverwriteMode == BlobOverwriteMode.FailIfExists)
            {
                await this.RollbackAsync(transaction, cancellationToken).ConfigureAwait(false);
                return Result<StoredBlobInfo>.Failure(new BlobStoreConflictError(
                    $"Blob with container '{upload.Key.Container}' and name '{upload.Key.Name}' already exists."));
            }

            if (!string.IsNullOrWhiteSpace(upload.IfMatchETag) && (blob is null || blob.ETag != upload.IfMatchETag))
            {
                await this.RollbackAsync(transaction, cancellationToken).ConfigureAwait(false);
                return Result<StoredBlobInfo>.Failure(new BlobStoreConflictError("The blob ETag changed or the blob was deleted."));
            }

            var createdAt = blob?.CreatedAt ?? now;
            if (blob is null)
            {
                blob = new StorageBlob
                {
                    Id = StorageBlob.CreateId(),
                    Container = upload.Key.Container,
                    Name = upload.Key.Name,
                    ContainerHash = key.ContainerHash,
                    NameHash = key.NameHash,
                    CreatedAt = createdAt,
                    LastModifiedAt = now,
                    Length = 0,
                    ETag = CreateETag()
                };
                this.AcquireNewLease(blob);
                dbContext.StorageBlobs.Add(blob);
                await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (!await this.TryAcquireLeaseAsync(dbContext, blob, cancellationToken, throwOnConcurrency: true).ConfigureAwait(false))
            {
                await this.RollbackAsync(transaction, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(upload.IfMatchETag))
                {
                    var latest = await this.QueryExactBlob(dbContext, key).AsNoTracking().SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
                    if (latest is null || latest.ETag != upload.IfMatchETag)
                        return Result<StoredBlobInfo>.Failure(new BlobStoreConflictError("The blob ETag changed."));
                }

                return Result<StoredBlobInfo>.Failure(new BlobStoreLeaseError(
                    $"Could not acquire blob upload lease for '{upload.Key.Container}/{upload.Key.Name}'."));
            }

            mutationLease = new(blob.Id, blob.LeaseId, blob.ConcurrencyVersion);
            snapshot = transaction is not null ? null : isNew
                ? new BlobSnapshot(key, null, [])
                : await this.CreateSnapshotAsync(dbContext, key, cancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(upload.IfMatchETag) && blob.ETag != upload.IfMatchETag)
            {
                await this.RollbackAsync(transaction, cancellationToken).ConfigureAwait(false);
                return Result<StoredBlobInfo>.Failure(new BlobStoreConflictError("The blob ETag changed."));
            }

            if (!isNew)
            {
                await this.DeleteChunksAsync(dbContext, blob.Id, cancellationToken).ConfigureAwait(false);
            }

            var contentHash = await this.WriteChunksAsync(
                dbContext,
                blob.Id,
                upload.Content,
                cancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(upload.ExpectedContentHash) &&
                !string.Equals(upload.ExpectedContentHash, contentHash.Hash, StringComparison.Ordinal))
            {
                throw new BlobStoreResultException(new BlobStoreIntegrityError(
                    "ExpectedContentHash does not match uploaded content."));
            }

            if (upload.Dimensions is not null)
            {
                var dimensionResult = await BlobDimensionMutations.ApplyAsync(dbContext, blob, upload.Dimensions, this.dimensionNames, dimensions, cancellationToken).ConfigureAwait(false);
                if (dimensionResult.IsFailure) throw new BlobStoreResultException(dimensionResult.Errors.First());
            }

            blob.Length = contentHash.Length;
            blob.OriginalLength = upload.OriginalLength ?? contentHash.Length;
            blob.ContentHash = contentHash.Hash;
            blob.ContentTypeMimeType = upload.ContentType?.MimeType();
            blob.ETag = CreateETag();
            blob.CreatedAt = createdAt;
            blob.LastModifiedAt = this.timeProvider.GetUtcNow();
            blob.ExpiresAt = ToUtc(upload.ExpiresAt);
            blob.Properties = ToDictionary(upload.Properties ?? new PropertyBag(blob.Properties));
            blob.TransformMetadata = ToDictionary(upload.TransformMetadata);
            blob.LeaseId = null;
            blob.LeaseAcquiredBy = null;
            blob.LeaseAcquiredUntil = null;
            blob.ConcurrencyVersion = Guid.NewGuid();

            await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            if (transaction is not null)
            {
                var committed = await CommitBlobMutationAsync(transaction, "upload", cancellationToken).ConfigureAwait(false);
                if (committed.IsFailure) return Result<StoredBlobInfo>.Failure(committed);
            }

            if (dimensions is not null) this.dimensionNames.PublishCommitted(dimensions);
            return Result<StoredBlobInfo>.Success(ToInfo(blob));
        }
        catch (BlobStoreResultException exception)
        {
            await this.RollbackAsync(transaction, CancellationToken.None).ConfigureAwait(false);
            await this.RestoreSnapshotIfNeededAsync(dbContext, snapshot, mutationLease, transaction, CancellationToken.None).ConfigureAwait(false);
            return Result<StoredBlobInfo>.Failure(exception.Error);
        }
        catch (OperationCanceledException)
        {
            await this.RollbackAsync(transaction, CancellationToken.None).ConfigureAwait(false);
            await this.RestoreSnapshotIfNeededAsync(dbContext, snapshot, mutationLease, transaction, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (DbUpdateException exception) when (exception is DbUpdateConcurrencyException || IsUniqueConstraintViolation(exception))
        {
            await this.RollbackAsync(transaction, CancellationToken.None).ConfigureAwait(false);
            await this.RestoreSnapshotIfNeededAsync(dbContext, snapshot, mutationLease, transaction, CancellationToken.None).ConfigureAwait(false);

            return exception is not DbUpdateConcurrencyException && upload.OverwriteMode == BlobOverwriteMode.FailIfExists
                ? Result<StoredBlobInfo>.Failure(new BlobStoreConflictError(
                    $"Blob with container '{upload.Key.Container}' and name '{upload.Key.Name}' already exists."))
                : Result<StoredBlobInfo>.Failure(new BlobStoreLeaseError(
                    $"Lost the blob upload lease for '{upload.Key.Container}/{upload.Key.Name}'."));
        }
        catch (Exception exception)
        {
            await this.RollbackAsync(transaction, CancellationToken.None).ConfigureAwait(false);
            await this.RestoreSnapshotIfNeededAsync(dbContext, snapshot, mutationLease, transaction, CancellationToken.None).ConfigureAwait(false);
            return Result<StoredBlobInfo>.Failure(SqlServerBlobErrors.ProviderError(exception));
        }
        finally
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public async Task<Result<StoredBlobDownload>> DownloadAsync(
        BlobKey key,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var validation = BlobValidator.Validate(key);
        if (validation.IsFailure)
        {
            return Result<StoredBlobDownload>.Failure(validation);
        }

        var lease = this.CreateContextLease();
        try
        {
            var identity = CreateKeyIdentity(key);
            var inlineLimit = this.options.ChunkSize;
            var now = this.timeProvider.GetUtcNow();

            // Blobs up to one chunk are loaded together with their first chunk in one query.
            var row = await ReadWithStableOwnerAsync(
                lease.Context,
                (lockRows, token) => this.ReadBlobWithInlineContentAsync(lease.Context, identity.ContainerHash, identity.NameHash,
                    inlineLimit, lockRows, token),
                cancellationToken).ConfigureAwait(false);

            if (row is null || IsExpired(row.Blob, now))
            {
                await lease.DisposeAsync().ConfigureAwait(false);
                return Result<StoredBlobDownload>.Failure(new BlobStoreNotFoundError(key));
            }

            var blob = row.Blob;
            if (TryGetInlineBytes(row, inlineLimit, out var inlineBytes))
            {
                await lease.DisposeAsync().ConfigureAwait(false);

                return Result<StoredBlobDownload>.Success(new StoredBlobDownload
                {
                    Info = ToInfo(blob),
                    Content = new MemoryStream(inlineBytes, 0, inlineBytes.Length, writable: false, publiclyVisible: true)
                });
            }

            return Result<StoredBlobDownload>.Success(new StoredBlobDownload
            {
                Info = ToInfo(blob),
                Content = new BlobChunkReadStream(lease, blob.Id, blob.ETag, blob.Length)
            });
        }
        catch (OperationCanceledException)
        {
            await lease.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception exception)
        {
            await lease.DisposeAsync().ConfigureAwait(false);
            return Result<StoredBlobDownload>.Failure(SqlServerBlobErrors.ProviderError(exception));
        }
    }

    /// <inheritdoc />
    public int MaxDownloadBatchSize => this.options.DownloadBatchSize;

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<BlobKey, Result<StoredBlobDownload>>> DownloadManyAsync(
        IReadOnlyCollection<BlobKey> keys,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var results = new Dictionary<BlobKey, Result<StoredBlobDownload>>();
        if (keys is null || keys.Count == 0)
        {
            return results;
        }

        await using var lease = this.CreateContextLease();
        try
        {
            var inlineLimit = this.options.ChunkSize;
            var now = this.timeProvider.GetUtcNow();
            var requested = keys.Where(key => BlobValidator.Validate(key).IsSuccess).Distinct();

            foreach (var container in requested.GroupBy(key => key.Container))
            {
                var byNameHash = container.ToDictionary(key => HashHelper.ComputeSha256(key.Name));
                var found = new HashSet<BlobKey>();

                // One query and one context for every blob of the container, blobs up to one chunk arrive with their content.
                await foreach (var row in this.readBlobsWithInlineContentQuery(
                        lease.Context,
                        HashHelper.ComputeSha256(container.Key),
                        [.. byNameHash.Keys],
                        inlineLimit)
                    .WithCancellation(cancellationToken)
                    .ConfigureAwait(false))
                {
                    if (IsExpired(row.Blob, now) || !byNameHash.TryGetValue(row.Blob.NameHash, out var key))
                    {
                        continue;
                    }

                    found.Add(key);

                    // Blobs above one chunk are left out and streamed by the single read.
                    if (TryGetInlineBytes(row, inlineLimit, out var inlineBytes))
                    {
                        results[key] = Result<StoredBlobDownload>.Success(new StoredBlobDownload
                        {
                            Info = ToInfo(row.Blob),
                            Content = new MemoryStream(inlineBytes, 0, inlineBytes.Length, writable: false, publiclyVisible: true)
                        });
                    }
                }

                foreach (var key in container.Where(key => !found.Contains(key)))
                {
                    results[key] = Result<StoredBlobDownload>.Failure(new BlobStoreNotFoundError(key));
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            // The caller reads every key that is missing from the result with the single download.
            TypedLogger.LogBatchDownloadFailed(this.logger, this.storeName, keys.Count, exception.GetFullMessage());
        }

        return results;
    }

    /// <inheritdoc />
    public async Task<Result<StoredBlobInfo>> GetPropertiesAsync(BlobKey key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var validation = BlobValidator.Validate(key);
        if (validation.IsFailure)
        {
            return Result<StoredBlobInfo>.Failure(validation);
        }

        await using var lease = this.CreateContextLease();
        try
        {
            var identity = CreateKeyIdentity(key);
            var blob = await this.QueryExactBlob(lease.Context, identity)
                .AsNoTracking()
                .SingleOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);

            return blob is null || IsExpired(blob, this.timeProvider.GetUtcNow())
                ? Result<StoredBlobInfo>.Failure(new BlobStoreNotFoundError(key))
                : Result<StoredBlobInfo>.Success(ToInfo(blob));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return Result<StoredBlobInfo>.Failure(SqlServerBlobErrors.ProviderError(exception));
        }
    }

    /// <inheritdoc />
    public async Task<Result<StoredBlobInfo>> UpdatePropertiesAsync(
        StoredBlobPropertiesUpdate update,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var validation = BlobValidator.Validate(update);
        if (validation.IsFailure)
        {
            return Result<StoredBlobInfo>.Failure(validation);
        }

        if (update.Dimensions is not null)
        {
            return await this.UpdateDimensionsAsync(
                new BlobDimensionsUpdate { Key = update.Key, Dimensions = update.Dimensions, IfMatchETag = update.IfMatchETag },
                update,
                cancellationToken).ConfigureAwait(false);
        }

        await using var lease = this.CreateContextLease();
        var dbContext = lease.Context;
        using var mutationGate = await AcquireMutationGateAsync(dbContext, update.Key, cancellationToken).ConfigureAwait(false);
        StorageBlob snapshot = null;
        BlobMutationLease mutationLease = null;
        IDbContextTransaction transaction = null;

        try
        {
            transaction = await this.BeginTransactionIfSupportedAsync(dbContext, cancellationToken).ConfigureAwait(false);

            var identity = CreateKeyIdentity(update.Key);
            var blob = await this.QueryExactBlob(dbContext, identity).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);

            if (blob is null || IsExpired(blob, this.timeProvider.GetUtcNow()))
            {
                await this.RollbackAsync(transaction, cancellationToken).ConfigureAwait(false);
                return Result<StoredBlobInfo>.Failure(new BlobStoreNotFoundError(update.Key));
            }

            if (!string.IsNullOrWhiteSpace(update.IfMatchETag) &&
                !string.Equals(update.IfMatchETag, blob.ETag, StringComparison.Ordinal))
            {
                await this.RollbackAsync(transaction, cancellationToken).ConfigureAwait(false);
                return Result<StoredBlobInfo>.Failure(new BlobStoreConflictError(
                    $"Blob ETag does not match for '{update.Key.Container}/{update.Key.Name}'."));
            }

            if (!await this.TryAcquireLeaseAsync(dbContext, blob, cancellationToken).ConfigureAwait(false))
            {
                await this.RollbackAsync(transaction, cancellationToken).ConfigureAwait(false);
                return Result<StoredBlobInfo>.Failure(new BlobStoreLeaseError(
                    $"Could not acquire blob property update lease for '{update.Key.Container}/{update.Key.Name}'."));
            }

            mutationLease = new(blob.Id, blob.LeaseId, blob.ConcurrencyVersion);
            snapshot = CloneBlob(blob);
            ApplyPropertyUpdate(blob, update);
            blob.ETag = CreateETag();
            blob.LastModifiedAt = this.timeProvider.GetUtcNow();
            blob.LeaseId = null;
            blob.LeaseAcquiredBy = null;
            blob.LeaseAcquiredUntil = null;
            blob.ConcurrencyVersion = Guid.NewGuid();

            await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            if (transaction is not null)
            {
                var committed = await CommitBlobMutationAsync(transaction, "update-properties", cancellationToken).ConfigureAwait(false);
                if (committed.IsFailure) return Result<StoredBlobInfo>.Failure(committed);
            }

            return Result<StoredBlobInfo>.Success(ToInfo(blob));
        }
        catch (OperationCanceledException)
        {
            await this.RollbackAsync(transaction, CancellationToken.None).ConfigureAwait(false);
            await this.RestoreMetadataSnapshotIfNeededAsync(dbContext, snapshot, mutationLease, transaction, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception exception)
        {
            await this.RollbackAsync(transaction, CancellationToken.None).ConfigureAwait(false);
            await this.RestoreMetadataSnapshotIfNeededAsync(dbContext, snapshot, mutationLease, transaction, CancellationToken.None).ConfigureAwait(false);
            return Result<StoredBlobInfo>.Failure(SqlServerBlobErrors.ProviderError(exception));
        }
        finally
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static void ApplyPropertyUpdate(StorageBlob blob, StoredBlobPropertiesUpdate update)
    {
        blob.ContentTypeMimeType = update.ContentType?.MimeType();
        blob.ExpiresAt = ToUtc(update.ExpiresAt);
        if (update.Properties is not null)
        {
            blob.Properties = ToDictionary(update.Properties);
        }

        if (update.TransformMetadata is not null)
        {
            blob.TransformMetadata = ToDictionary(update.TransformMetadata);
        }
    }

    /// <inheritdoc />
    public async Task<Result<bool>> ExistsAsync(BlobKey key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var validation = BlobValidator.Validate(key);
        if (validation.IsFailure)
        {
            return Result<bool>.Failure((IResult)validation);
        }

        await using var lease = this.CreateContextLease();
        try
        {
            var identity = CreateKeyIdentity(key);
            var exists = await QueryLiveBlobs(lease.Context, this.timeProvider.GetUtcNow())
                .AnyAsync(blob => blob.ContainerHash == identity.ContainerHash && blob.NameHash == identity.NameHash, cancellationToken)
                .ConfigureAwait(false);

            return Result<bool>.Success(exists);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return Result<bool>.Failure(SqlServerBlobErrors.ProviderError(exception));
        }
    }

    /// <inheritdoc />
    public async Task<Result<StoredBlobPage>> ListPageAsync(BlobQuery query, CancellationToken cancellationToken = default)
    {
        if (query?.DimensionFilter is not null && !this.Capabilities.Dimensions.SupportsQueries) return Result<StoredBlobPage>.Failure(new BlobDimensionsNotSupportedError());

        cancellationToken.ThrowIfCancellationRequested();

        var validation = BlobQueryValidator.NormalizeAndValidate(
            ProviderName,
            query,
            this.options,
            this.Capabilities,
            this.continuationTokenProtector);
        if (validation.IsFailure)
        {
            return Result<StoredBlobPage>.Failure(validation);
        }

        await using var lease = this.CreateContextLease();
        try
        {
            var container = validation.Value.Query.Container;
            var containerHash = HashHelper.ComputeSha256(container);
            var rows = QueryLiveBlobs(lease.Context, this.timeProvider.GetUtcNow())
                .AsNoTracking()
                .Where(e => e.ContainerHash == containerHash && e.Container == container);

            if (!string.IsNullOrEmpty(validation.Value.Query.Prefix))
            {
                rows = rows.Where(e => e.Name.StartsWith(validation.Value.Query.Prefix));
            }

            if (validation.Value.Query.DimensionFilter is not null)
            {
                var translated = await BlobDimensionQueryTranslator.ApplyAsync(lease.Context, rows, validation.Value.Query.Container,
                    validation.Value.Query.DimensionFilter, this.Capabilities.Dimensions, this.dimensionNames, cancellationToken).ConfigureAwait(false);
                if (translated.IsFailure) return Result<StoredBlobPage>.Failure(translated);
                rows = translated.Value;
            }

            if (validation.Value.ContinuationToken?.Name is { Length: > 0 } anchorName)
            {
                var anchorHash = HashHelper.ComputeSha256(anchorName);
                rows = rows.Where(e => string.Compare(e.Name, anchorName) > 0 ||
                    (e.Name == anchorName && string.Compare(e.NameHash, anchorHash) > 0));
            }

            if (validation.Value.Query.DimensionFilter is not null)
            {
                var pageIds = rows.OrderBy(e => e.Name).ThenBy(e => e.NameHash)
                    .Select(e => e.Id).Take(validation.Value.Take + 1);
                rows = lease.Context.StorageBlobs.AsNoTracking().Where(e => pageIds.Contains(e.Id));
            }

            var pageRows = await rows
                .OrderBy(e => e.Name)
                .ThenBy(e => e.NameHash)
                .Select(e => new BlobInfoProjection(
                    e.OriginalLength,
                    e.Container,
                    e.Name,
                    e.Length,
                    e.ContentTypeMimeType,
                    e.ContentHash,
                    e.ETag,
                    e.CreatedAt,
                    e.LastModifiedAt,
                    e.ExpiresAt,
                    e.PropertiesJson, e.TransformMetadataJson, e.DimensionsJson))
                .Take(validation.Value.Take + 1)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var items = pageRows
                .Take(validation.Value.Take)
                .Select(ToInfo)
                .ToList();
            var continuationToken = pageRows.Count > validation.Value.Take
                ? this.CreateContinuationToken(validation.Value.QueryHash, items[^1].Key)
                : null;

            return Result<StoredBlobPage>.Success(new StoredBlobPage
            {
                Items = items,
                ContinuationToken = continuationToken
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return Result<StoredBlobPage>.Failure(SqlServerBlobErrors.ProviderError(exception));
        }
    }

    /// <inheritdoc />
    public async Task<Result> DeleteAsync(
        BlobKey key,
        BlobDeleteOptions options = null,
        CancellationToken cancellationToken = default)
    {
        var condition = BlobValidator.Validate(options);
        if (condition.IsFailure) return condition;

        cancellationToken.ThrowIfCancellationRequested();

        var validation = BlobValidator.Validate(key);
        if (validation.IsFailure)
        {
            return validation;
        }

        await using var lease = this.CreateContextLease();
        var dbContext = lease.Context;
        using var mutationGate = await AcquireMutationGateAsync(dbContext, key, cancellationToken).ConfigureAwait(false);
        BlobSnapshot snapshot = null;
        BlobMutationLease mutationLease = null;
        IDbContextTransaction transaction = null;

        try
        {
            transaction = await this.BeginTransactionIfSupportedAsync(dbContext, cancellationToken).ConfigureAwait(false);

            var identity = CreateKeyIdentity(key);
            var blob = await this.QueryExactBlob(dbContext, identity).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);

            if (blob is null)
            {
                // An acknowledgement retry succeeds without deleting again while the key remains absent.
                if (transaction is not null)
                {
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                }

                return Result.Success();
            }

            if (!string.IsNullOrWhiteSpace(options?.IfMatchETag) &&
                !string.Equals(options.IfMatchETag, blob.ETag, StringComparison.Ordinal))
            {
                await this.RollbackAsync(transaction, cancellationToken).ConfigureAwait(false);
                return Result.Failure(new BlobStoreConflictError(
                    $"Blob ETag does not match for '{key.Container}/{key.Name}'."));
            }

            if (!await this.TryAcquireLeaseAsync(dbContext, blob, cancellationToken).ConfigureAwait(false))
            {
                await this.RollbackAsync(transaction, cancellationToken).ConfigureAwait(false);
                return Result.Failure(new BlobStoreLeaseError(
                    $"Could not acquire blob delete lease for '{key.Container}/{key.Name}'."));
            }

            mutationLease = new(blob.Id, blob.LeaseId, blob.ConcurrencyVersion);
            snapshot = transaction is null
                ? await this.CreateSnapshotAsync(dbContext, identity, cancellationToken).ConfigureAwait(false)
                : null;
            // Relational deletes cascade to chunks. Pre-deletion can deadlock with that cascade on SQL Server.
            if (!dbContext.Database.IsRelational())
            {
                await this.DeleteChunksAsync(dbContext, blob.Id, cancellationToken).ConfigureAwait(false);
            }

            dbContext.StorageBlobs.Remove(blob);
            await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            return Result.Success();
        }
        catch (OperationCanceledException)
        {
            await this.RollbackAsync(transaction, CancellationToken.None).ConfigureAwait(false);
            await this.RestoreSnapshotIfNeededAsync(dbContext, snapshot, mutationLease, transaction, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception exception)
        {
            await this.RollbackAsync(transaction, CancellationToken.None).ConfigureAwait(false);
            await this.RestoreSnapshotIfNeededAsync(dbContext, snapshot, mutationLease, transaction, CancellationToken.None).ConfigureAwait(false);
            return Result.Failure(SqlServerBlobErrors.ProviderError(exception));
        }
        finally
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public async Task<Result<BlobRetentionSweepResult>> SweepExpiredAsync(
        BlobRetentionSweepRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        await using var lease = this.CreateContextLease();
        var dbContext = lease.Context;
        var deleted = 0;
        var deletedKeys = new List<BlobKey>();
        var attempted = new HashSet<Guid>();
        var skipped = 0;
        var batches = 0;
        (DateTimeOffset ExpiresAt, Guid Id)? cursor = null;

        try
        {
            for (var batch = 0; batch < Math.Max(1, request.MaxBatches); batch++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var candidates = await ReadExpiredCandidatesAsync(dbContext, request, cursor, cancellationToken).ConfigureAwait(false);

                if (candidates.Count == 0)
                {
                    break;
                }

                // Advance past the original batch even when a candidate must be retried in a later sweep.
                cursor = (candidates[^1].ExpiresAt.Value, candidates[^1].Id);
                batches++;
                foreach (var blob in candidates)
                {
                    if (!attempted.Add(blob.Id))
                    {
                        dbContext.Entry(blob).State = EntityState.Detached;
                        continue;
                    }

                    var key = new BlobKey(blob.Container, blob.Name);
                    using var mutationGate = await AcquireMutationGateAsync(dbContext, key, cancellationToken).ConfigureAwait(false);
                    await using var transaction = await this.BeginTransactionIfSupportedAsync(dbContext, cancellationToken).ConfigureAwait(false);
                    if (dbContext.Entry(blob).State == EntityState.Detached)
                    {
                        dbContext.Attach(blob);
                    }

                    List<StorageBlobChunk> chunks = null;

                    try
                    {
                        if (mutationGate is not null)
                        {
                            await dbContext.Entry(blob).ReloadAsync(cancellationToken).ConfigureAwait(false);
                            if (dbContext.Entry(blob).State == EntityState.Detached || blob.ExpiresAt is null || blob.ExpiresAt > request.ExpiresOnOrBefore)
                            {
                                dbContext.Entry(blob).State = EntityState.Detached;
                                skipped++;
                                continue;
                            }
                        }

                        if (!await this.TryAcquireLeaseAsync(dbContext, blob, cancellationToken, throwOnConcurrency: true,
                                expiresOnOrBefore: request.ExpiresOnOrBefore).ConfigureAwait(false))
                        {
                            dbContext.Entry(blob).State = EntityState.Detached;
                            skipped++;
                            continue;
                        }

                        if (!dbContext.Database.IsRelational())
                        {
                            chunks = await dbContext.StorageBlobChunks.Where(chunk => chunk.BlobId == blob.Id)
                                .ToListAsync(cancellationToken).ConfigureAwait(false);
                            dbContext.StorageBlobChunks.RemoveRange(chunks);
                        }

                        dbContext.StorageBlobs.Remove(blob);
                        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                        if (transaction is not null)
                        {
                            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                        }

                        deleted++;
                        deletedKeys.Add(key);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException &&
                        (exception is DbUpdateConcurrencyException || SqlServerBlobErrors.IsTransient(exception)))
                    {
                        await this.RollbackAsync(transaction, CancellationToken.None).ConfigureAwait(false);
                        dbContext.Entry(blob).State = EntityState.Detached;
                        if (chunks is not null)
                        {
                            foreach (var chunk in chunks)
                            {
                                dbContext.Entry(chunk).State = EntityState.Unchanged;
                            }
                        }

                        skipped++;
                    }
                    catch
                    {
                        await this.RollbackAsync(transaction, CancellationToken.None).ConfigureAwait(false);
                        throw;
                    }
                }

                if (request.BatchDelay > TimeSpan.Zero)
                {
                    await Task.Delay(request.BatchDelay, cancellationToken).ConfigureAwait(false);
                }
            }

            return Result<BlobRetentionSweepResult>.Success(new BlobRetentionSweepResult
            {
                StoreName = request.StoreName,
                ProviderName = request.ProviderName,
                BatchCount = batches,
                DeletedCount = deleted,
                DeletedKeys = deletedKeys,
                SkippedCount = skipped,
                CompletedAt = this.timeProvider.GetUtcNow()
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return Result<BlobRetentionSweepResult>.Failure(SqlServerBlobErrors.ProviderError(exception));
        }
    }

    private ContextLease CreateContextLease()
    {
        var scope = this.scopeFactory.CreateScope();
        return new ContextLease(scope, scope.ServiceProvider.GetRequiredService<TContext>());
    }

    private async Task<IDbContextTransaction> BeginTransactionIfSupportedAsync(
        TContext dbContext,
        CancellationToken cancellationToken)
    {
        if (!dbContext.Database.IsRelational())
        {
            return null;
        }

        return await dbContext.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RollbackAsync(IDbContextTransaction transaction, CancellationToken cancellationToken)
    {
        if (transaction is not null)
        {
            try
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is InvalidOperationException or DbException)
            {
                // The database may already have ended the transaction. Preserve the original failure.
            }
        }
    }

    private async Task RestoreSnapshotIfNeededAsync(
        TContext dbContext,
        BlobSnapshot snapshot,
        BlobMutationLease mutationLease,
        IDbContextTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (transaction is not null || snapshot is null || mutationLease is null || dbContext.Database.IsRelational())
        {
            return;
        }

        var blob = await this.FindOwnedBlobAsync(dbContext, mutationLease, cancellationToken).ConfigureAwait(false);
        if (blob is null)
        {
            return;
        }

        var chunks = await dbContext.StorageBlobChunks.Where(e => e.BlobId == blob.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (snapshot.Blob is null)
        {
            dbContext.StorageBlobs.Remove(blob);
            dbContext.StorageBlobChunks.RemoveRange(chunks);
        }
        else
        {
            RestoreMetadata(blob, snapshot.Blob);
            var originals = snapshot.Chunks.ToDictionary(chunk => chunk.Index);
            foreach (var chunk in chunks)
            {
                if (originals.Remove(chunk.Index, out var original))
                {
                    chunk.Content = original.Content;
                    chunk.Length = original.Length;
                }
                else
                {
                    dbContext.StorageBlobChunks.Remove(chunk);
                }
            }

            dbContext.StorageBlobChunks.AddRange(originals.Values);
        }

        await SaveRestorationAsync(dbContext, cancellationToken).ConfigureAwait(false);
    }

    private async Task RestoreMetadataSnapshotIfNeededAsync(
        TContext dbContext,
        StorageBlob snapshot,
        BlobMutationLease mutationLease,
        IDbContextTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (transaction is not null || snapshot is null || mutationLease is null || dbContext.Database.IsRelational())
        {
            return;
        }

        var blob = await this.FindOwnedBlobAsync(dbContext, mutationLease, cancellationToken).ConfigureAwait(false);
        if (blob is null)
        {
            return;
        }

        RestoreMetadata(blob, snapshot);
        await SaveRestorationAsync(dbContext, cancellationToken).ConfigureAwait(false);
    }

    private async Task<StorageBlob> FindOwnedBlobAsync(TContext dbContext, BlobMutationLease mutationLease, CancellationToken cancellationToken)
    {
        dbContext.ChangeTracker.Clear();
        return await dbContext.StorageBlobs.SingleOrDefaultAsync(
            blob => blob.Id == mutationLease.BlobId && blob.LeaseId == mutationLease.LeaseId &&
                blob.ConcurrencyVersion == mutationLease.ConcurrencyVersion,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task SaveRestorationAsync(TContext dbContext, CancellationToken cancellationToken)
    {
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            dbContext.ChangeTracker.Clear();
        }
    }

    private static void RestoreMetadata(StorageBlob blob, StorageBlob snapshot)
    {
        blob.Container = snapshot.Container;
        blob.Name = snapshot.Name;
        blob.ContainerHash = snapshot.ContainerHash;
        blob.NameHash = snapshot.NameHash;
        blob.Length = snapshot.Length;
        blob.OriginalLength = snapshot.OriginalLength;
        blob.ContentTypeMimeType = snapshot.ContentTypeMimeType;
        blob.ContentHash = snapshot.ContentHash;
        blob.ETag = snapshot.ETag;
        blob.CreatedAt = snapshot.CreatedAt;
        blob.LastModifiedAt = snapshot.LastModifiedAt;
        blob.ExpiresAt = ToUtc(snapshot.ExpiresAt);
        blob.Properties = ToDictionary(new PropertyBag(snapshot.Properties));
        blob.TransformMetadata = ToDictionary(new PropertyBag(snapshot.TransformMetadata));
        blob.LeaseId = null;
        blob.LeaseAcquiredBy = null;
        blob.LeaseAcquiredUntil = null;
        blob.ConcurrencyVersion = Guid.NewGuid();
    }

    private async Task<BlobSnapshot> CreateSnapshotAsync(
        TContext dbContext,
        KeyIdentity key,
        CancellationToken cancellationToken)
    {
        var blob = await dbContext.StorageBlobs
            .AsNoTracking()
            .SingleOrDefaultAsync(e => e.ContainerHash == key.ContainerHash && e.NameHash == key.NameHash, cancellationToken)
            .ConfigureAwait(false);

        if (blob is null)
        {
            return new BlobSnapshot(key, null, []);
        }

        var chunks = await dbContext.StorageBlobChunks
            .AsNoTracking()
            .Where(e => e.BlobId == blob.Id)
            .OrderBy(e => e.Index)
            .Select(e => new StorageBlobChunk
            {
                BlobId = e.BlobId,
                Index = e.Index,
                Content = e.Content,
                Length = e.Length
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return new BlobSnapshot(key, CloneBlob(blob), chunks);
    }

    private async Task DeleteChunksAsync(TContext dbContext, Guid blobId, CancellationToken cancellationToken)
    {
        if (dbContext.Database.IsRelational() && !IsSqlite(dbContext))
        {
            await dbContext.StorageBlobChunks
                .Where(e => e.BlobId == blobId)
                .ExecuteDeleteAsync(cancellationToken)
                .ConfigureAwait(false);

            return;
        }

        var chunks = await dbContext.StorageBlobChunks
            .Where(e => e.BlobId == blobId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        dbContext.StorageBlobChunks.RemoveRange(chunks);
        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<ContentWriteResult> WriteChunksAsync(
        TContext dbContext,
        Guid blobId,
        Stream content,
        CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var chunkSize = Math.Max(1, this.options.ChunkSize);
        var bufferSize = GetInitialChunkBufferSize(content, chunkSize);
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        var total = 0L;
        var index = 0;
        var pendingChunkBytes = 0L;
        var pendingChunks = new List<StorageBlobChunk>(
            Math.Min(this.options.ChunkFlushCount, 128));
        var flushCount = 0;

        try
        {
            var endOfStream = false;
            while (!endOfStream)
            {
                var filled = 0;
                while (filled < chunkSize)
                {
                    var read = await content.ReadAsync(buffer.AsMemory(filled, bufferSize - filled), cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        endOfStream = true;
                        break;
                    }

                    total += read;
                    if (this.options.MaxBlobSize is { } maximum && total > maximum)
                    {
                        throw new BlobStoreResultException(new BlobStoreSizeLimitExceededError(total, maximum));
                    }

                    filled += read;
                    if (filled == bufferSize && bufferSize < chunkSize)
                    {
                        bufferSize = (int)Math.Min((long)bufferSize * 2, chunkSize);
                        if (bufferSize > buffer.Length)
                        {
                            var largerBuffer = ArrayPool<byte>.Shared.Rent(bufferSize);
                            buffer.AsSpan(0, filled).CopyTo(largerBuffer);
                            ArrayPool<byte>.Shared.Return(buffer);
                            buffer = largerBuffer;
                        }
                    }
                }

                if (filled == 0)
                {
                    break;
                }

                var contentBytes = buffer.AsSpan(0, filled);
                hash.AppendData(contentBytes);
                var chunk = new StorageBlobChunk
                {
                    BlobId = blobId,
                    Index = index++,
                    Content = contentBytes.ToArray(),
                    Length = filled
                };

                dbContext.StorageBlobChunks.Add(chunk);
                pendingChunks.Add(chunk);
                pendingChunkBytes += filled;

                if (pendingChunks.Count >= this.options.ChunkFlushCount ||
                    pendingChunkBytes >= this.options.MaxPendingChunkBytes)
                {
                    await this.FlushChunksAsync(
                        dbContext,
                        pendingChunks,
                        pendingChunkBytes,
                        cancellationToken).ConfigureAwait(false);
                    pendingChunkBytes = 0;
                    flushCount++;
                }
            }

            if (pendingChunks.Count > 0)
            {
                await this.FlushChunksAsync(
                    dbContext,
                    pendingChunks,
                    pendingChunkBytes,
                    cancellationToken).ConfigureAwait(false);
                flushCount++;
            }

            return new ContentWriteResult(
                $"{BlobContentHash.Prefix}{Convert.ToHexStringLower(hash.GetHashAndReset())}",
                total,
                index,
                flushCount);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static int GetInitialChunkBufferSize(Stream content, int chunkSize)
    {
        if (content.CanSeek)
        {
            try
            {
                var remaining = Math.Max(0L, content.Length - content.Position);
                return (int)Math.Min(remaining, chunkSize - 1L) + 1;
            }
            catch (NotSupportedException)
            {
                // Some seekable streams cannot report their length.
            }
        }

        return Math.Min(chunkSize, 64 * 1024);
    }

    private async Task FlushChunksAsync(
        TContext dbContext,
        List<StorageBlobChunk> pendingChunks,
        long pendingChunkBytes,
        CancellationToken cancellationToken)
    {
        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var chunkCount = pendingChunks.Count;

        foreach (var chunk in pendingChunks)
        {
            dbContext.Entry(chunk).State = EntityState.Detached;
        }

        pendingChunks.Clear();
        this.RecordChunkFlush(chunkCount, pendingChunkBytes);
    }

    private void RecordChunkFlush(int chunkCount, long byteCount)
    {
        try
        {
            MetricTag[] tags =
            {
                new("provider", ProviderName),
                new("store", this.storeName)
            };

            this.metricsService?.AddCounter("bdk_blobstorage_ef_chunks_written", chunkCount, tags);
            this.metricsService?.AddCounter("bdk_blobstorage_ef_chunk_flushes", tags: tags);
            this.metricsService?.RecordHistogram(
                "bdk_blobstorage_ef_chunks_per_flush",
                chunkCount,
                "{chunk}",
                tags);
            this.metricsService?.RecordHistogram(
                "bdk_blobstorage_ef_bytes_per_flush",
                byteCount,
                "By",
                tags);
            TypedLogger.LogChunkFlush(
                this.logger,
                this.storeName,
                chunkCount,
                byteCount);
        }
        catch (Exception exception) when (
            exception is not OutOfMemoryException and
            not StackOverflowException and
            not AccessViolationException)
        {
            // Observability must never change persistence behavior.
        }
    }

    private async Task<bool> TryAcquireLeaseAsync(TContext dbContext, StorageBlob blob, CancellationToken cancellationToken,
        bool reload = true, bool throwOnConcurrency = false, DateTimeOffset? expiresOnOrBefore = null)
    {
        var now = this.timeProvider.GetUtcNow();
        var owner = this.GetLeaseOwner();
        var leaseUntil = now.Add(this.options.LeaseDuration);

        if (dbContext.Database.IsRelational() && !IsSqlite(dbContext))
        {
            var currentVersion = blob.ConcurrencyVersion;
            var leaseId = Guid.NewGuid().ToString("N");
            var nextVersion = Guid.NewGuid();
            var candidates = dbContext.StorageBlobs
                .Where(e => e.Id == blob.Id &&
                    e.ConcurrencyVersion == currentVersion &&
                    (e.LeaseAcquiredUntil == null || e.LeaseAcquiredUntil < now));
            if (expiresOnOrBefore is { } cutoff)
            {
                candidates = candidates.Where(e => e.ExpiresAt != null && e.ExpiresAt <= cutoff);
            }

            var affected = await candidates
                .ExecuteUpdateAsync(setters => setters
                        .SetProperty(e => e.LeaseId, _ => leaseId)
                        .SetProperty(e => e.LeaseAcquiredBy, _ => owner)
                        .SetProperty(e => e.LeaseAcquiredUntil, _ => leaseUntil)
                        .SetProperty(e => e.ConcurrencyVersion, _ => nextVersion),
                    cancellationToken)
                .ConfigureAwait(false);

            if (affected == 0)
            {
                return false;
            }

            if (reload)
            {
                await dbContext.Entry(blob).ReloadAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // The version predicate proves the loaded metadata is current; adopt only the lease fields just written.
                var lease = new
                {
                    LeaseId = leaseId,
                    LeaseAcquiredBy = owner,
                    LeaseAcquiredUntil = (DateTimeOffset?)leaseUntil,
                    ConcurrencyVersion = nextVersion
                };
                var entry = dbContext.Entry(blob);
                entry.CurrentValues.SetValues(lease);
                entry.OriginalValues.SetValues(lease);
            }

            return true;
        }

        if (blob.LeaseAcquiredUntil is not null &&
            blob.LeaseAcquiredUntil >= now)
        {
            return false;
        }

        blob.LeaseId = Guid.NewGuid().ToString("N");
        blob.LeaseAcquiredBy = owner;
        blob.LeaseAcquiredUntil = leaseUntil;
        blob.ConcurrencyVersion = Guid.NewGuid();

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateConcurrencyException) when (!throwOnConcurrency)
        {
            return false;
        }
    }

    private void AcquireNewLease(StorageBlob blob)
    {
        blob.LeaseId = Guid.NewGuid().ToString("N");
        blob.LeaseAcquiredBy = this.GetLeaseOwner();
        blob.LeaseAcquiredUntil = this.timeProvider.GetUtcNow().Add(this.options.LeaseDuration);
        blob.ConcurrencyVersion = Guid.NewGuid();
    }

    private string GetLeaseOwner() => string.IsNullOrWhiteSpace(this.options.LeaseOwner)
        ? this.leaseOwner
        : this.options.LeaseOwner;

    private IQueryable<StorageBlob> QueryExactBlob(TContext dbContext, KeyIdentity key) =>
        dbContext.StorageBlobs.Where(e => e.ContainerHash == key.ContainerHash && e.NameHash == key.NameHash);

    private static Task<TResult> ReadWithStableOwnerAsync<TResult>(TContext context,
        Func<bool, CancellationToken, Task<TResult>> read, CancellationToken cancellationToken)
    {
        if (context.Database.ProviderName != "Microsoft.EntityFrameworkCore.SqlServer")
        {
            return read(false, cancellationToken);
        }

        var local = context.Database.CurrentTransaction;
        var ambient = context.Database.GetEnlistedTransaction() ?? Transaction.Current;
        if (local is not null || ambient is not null)
        {
            // The caller owns the transaction. Protect locking reads on both tables and preserve snapshot visibility.
            var usesSnapshot = local?.GetDbTransaction().IsolationLevel == IsolationLevel.Snapshot ||
                ambient?.IsolationLevel == System.Transactions.IsolationLevel.Snapshot;
            return read(!usesSnapshot, cancellationToken);
        }

        // Locking read committed can release the owner lock before the join reads the chunk.
        return context.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token).ConfigureAwait(false);
            var result = await read(false, token).ConfigureAwait(false);
            await transaction.CommitAsync(token).ConfigureAwait(false);
            return result;
        }, cancellationToken);
    }

    private static IQueryable<TEntity> LockReadRows<TEntity>(TContext context, DbSet<TEntity> rows) where TEntity : class
    {
        var entity = context.Model.FindEntityType(typeof(TEntity));
        var table = context.GetService<ISqlGenerationHelper>().DelimitIdentifier(entity.GetTableName(), entity.GetSchema());
        var query = $"SELECT * FROM {table} WITH (HOLDLOCK)";
        return rows.FromSqlRaw(query).AsNoTracking();
    }

    private async Task<BlobInlineReadRow> ReadBlobWithInlineContentAsync(
        TContext dbContext,
        string containerHash,
        string nameHash,
        long inlineLimit,
        bool lockRows,
        CancellationToken cancellationToken)
    {
        if (lockRows)
        {
            return await (from blob in LockReadRows(dbContext, dbContext.StorageBlobs)
                          where blob.ContainerHash == containerHash && blob.NameHash == nameHash
                          join chunk in LockReadRows(dbContext, dbContext.StorageBlobChunks).Where(chunk => chunk.Index == 0)
                              on blob.Id equals chunk.BlobId into chunks
                          from chunk in chunks.DefaultIfEmpty()
                          select new BlobInlineReadRow
                          {
                              Blob = blob,
                              Content = blob.Length <= inlineLimit ? chunk.Content : null,
                              ChunkLength = blob.Length <= inlineLimit && chunk != null ? (int?)chunk.Length : null
                          }).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        }

        // The unique (ContainerHash, NameHash) index guarantees at most one row.
        await foreach (var row in this.readBlobWithInlineContentQuery(dbContext, containerHash, nameHash, inlineLimit)
            .WithCancellation(cancellationToken)
            .ConfigureAwait(false))
        {
            return row;
        }

        return null;
    }

    private static bool TryGetInlineBytes(BlobInlineReadRow row, long inlineLimit, out byte[] bytes)
    {
        var blob = row.Blob;
        bytes = null;
        if (blob.Length > inlineLimit)
        {
            return false;
        }

        if (row.ChunkLength is { } chunkLength && chunkLength == blob.Length && row.Content?.Length >= chunkLength)
        {
            bytes = row.Content.Length == chunkLength
                ? row.Content
                : row.Content.AsSpan(0, chunkLength).ToArray();
        }
        else if (blob.Length == 0 && row.ChunkLength is null)
        {
            bytes = [];
        }

        return bytes is not null;
    }

    private static bool IsSqlite(DbContext dbContext) =>
        dbContext.Database.ProviderName?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) == true;

    private static KeyIdentity CreateKeyIdentity(BlobKey key) =>
        new(key.Container, HashHelper.ComputeSha256(key.Container), key.Name, HashHelper.ComputeSha256(key.Name));

    private static string CreateETag() => $"\"{Guid.NewGuid():N}\"";

    private static DateTimeOffset? ToUtc(DateTimeOffset? value) => value?.ToUniversalTime();

    private static IDictionary<string, object> ToDictionary(PropertyBag properties) =>
        BlobPropertyValues.Clone(properties)?.ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase) ??
        new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

    private static PropertyBag ToPropertyBag(IDictionary<string, object> properties) =>
        properties is null ? new PropertyBag() : new PropertyBag(properties);

    private static PropertyBag ToPropertyBag(string propertiesJson)
    {
        if (string.IsNullOrWhiteSpace(propertiesJson))
        {
            return new PropertyBag();
        }

        return BlobPropertyValues.Deserialize(propertiesJson);
    }

    private static StoredBlobInfo ToInfo(StorageBlob blob) => new()
    {
        Dimensions = ReadDimensions(blob.DimensionsJson),
        Key = new BlobKey(blob.Container, blob.Name),
        Length = blob.Length,
        ContentType = string.IsNullOrWhiteSpace(blob.ContentTypeMimeType)
            ? null
            : ContentTypeExtensions.FromMimeType(blob.ContentTypeMimeType),
        OriginalLength = blob.OriginalLength, ContentHash = blob.ContentHash,
        ETag = blob.ETag,
        CreatedAt = blob.CreatedAt,
        LastModifiedAt = blob.LastModifiedAt,
        ExpiresAt = ToUtc(blob.ExpiresAt),
        Properties = ToPropertyBag(blob.Properties),
        TransformMetadata = ToPropertyBag(blob.TransformMetadata)
    };

    private static StoredBlobInfo ToInfo(BlobInfoProjection blob) => new()
    {
        Dimensions = ReadDimensions(blob.DimensionsJson),
        Key = new BlobKey(blob.Container, blob.Name),
        Length = blob.Length,
        ContentType = string.IsNullOrWhiteSpace(blob.ContentTypeMimeType)
            ? null
            : ContentTypeExtensions.FromMimeType(blob.ContentTypeMimeType),
        OriginalLength = blob.OriginalLength, ContentHash = blob.ContentHash,
        ETag = blob.ETag,
        CreatedAt = blob.CreatedAt,
        LastModifiedAt = blob.LastModifiedAt,
        ExpiresAt = ToUtc(blob.ExpiresAt),
        Properties = ToPropertyBag(blob.PropertiesJson),
        TransformMetadata = ToPropertyBag(blob.TransformMetadataJson)
    };

    private string CreateContinuationToken(string queryHash, BlobKey lastKey)
    {
        var result = BlobContinuationTokenSerializer.Serialize(new BlobContinuationToken
        {
            Provider = ProviderName,
            QueryHash = queryHash,
            Container = lastKey.Container,
            Name = lastKey.Name
        }, this.continuationTokenProtector);

        return result.IsSuccess ? result.Value : null;
    }

    private static StorageBlob CloneBlob(StorageBlob blob) => new()
    {
        Id = blob.Id,
        DimensionsJson = blob.DimensionsJson,
        Container = blob.Container,
        Name = blob.Name,
        ContainerHash = blob.ContainerHash,
        NameHash = blob.NameHash,
        Length = blob.Length,
        ContentTypeMimeType = blob.ContentTypeMimeType,
        OriginalLength = blob.OriginalLength, ContentHash = blob.ContentHash,
        ETag = blob.ETag,
        CreatedAt = blob.CreatedAt,
        LastModifiedAt = blob.LastModifiedAt,
        ExpiresAt = ToUtc(blob.ExpiresAt),
        Properties = ToDictionary(new PropertyBag(blob.Properties)),
        TransformMetadata = ToDictionary(new PropertyBag(blob.TransformMetadata)),
        LeaseId = blob.LeaseId,
        LeaseAcquiredBy = blob.LeaseAcquiredBy,
        LeaseAcquiredUntil = blob.LeaseAcquiredUntil,
        ConcurrencyVersion = blob.ConcurrencyVersion
    };

    private static bool IsUniqueConstraintViolation(DbUpdateException exception) =>
        exception.GetFullMessage().Contains("unique", StringComparison.OrdinalIgnoreCase) ||
        exception.GetFullMessage().Contains("duplicate", StringComparison.OrdinalIgnoreCase);

    private readonly record struct KeyIdentity(string Container, string ContainerHash, string Name, string NameHash);

    private sealed record BlobInfoProjection(
        long OriginalLength,
        string Container,
        string Name,
        long Length,
        string ContentTypeMimeType,
        string ContentHash,
        string ETag,
        DateTimeOffset CreatedAt,
        DateTimeOffset LastModifiedAt,
        DateTimeOffset? ExpiresAt,
        string PropertiesJson,
        string TransformMetadataJson,
        string DimensionsJson);

    private sealed record BlobMutationLease(Guid BlobId, string LeaseId, Guid ConcurrencyVersion);

    private sealed record BlobSnapshot(KeyIdentity Key, StorageBlob Blob, IReadOnlyList<StorageBlobChunk> Chunks);

    private sealed class BlobInlineReadRow
    {
        public StorageBlob Blob { get; init; }

        public byte[] Content { get; init; }

        public int? ChunkLength { get; init; }
    }

    private readonly record struct ContentWriteResult(
        string Hash,
        long Length,
        int ChunkCount,
        int FlushCount);

    private sealed class BlobStoreResultException(IResultError error) : Exception(error.Message)
    {
        public IResultError Error { get; } = error;
    }

    private static partial class TypedLogger
    {
        [LoggerMessage(
            0,
            LogLevel.Debug,
            "blob EF chunk group flushed (store={StoreName}, provider=Entity Framework, chunks={ChunkCount}, bytes={ByteCount})")]
        public static partial void LogChunkFlush(
            ILogger logger,
            string storeName,
            int chunkCount,
            long byteCount);

        [LoggerMessage(
            1,
            LogLevel.Warning,
            "blob EF batch download failed, falling back to single reads (store={StoreName}, provider=Entity Framework, keys={KeyCount}, error={Error})")]
        public static partial void LogBatchDownloadFailed(
            ILogger logger,
            string storeName,
            int keyCount,
            string error);
    }

    private sealed class BlobChunkReadStream(ContextLease lease, Guid blobId, string etag, long length) : Stream
    {
        private byte[] currentChunk;
        private int currentOffset;
        private int nextIndex;
        private bool completed;
        private bool disposed;

        public override bool CanRead => !this.disposed;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length { get; } = length;

        public override long Position { get; set; }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) =>
            this.ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);

            if (buffer.Length == 0)
            {
                return 0;
            }

            if (!await this.EnsureChunkAsync(cancellationToken).ConfigureAwait(false))
            {
                return 0;
            }

            var available = this.currentChunk.Length - this.currentOffset;
            var count = Math.Min(buffer.Length, available);
            this.currentChunk.AsMemory(this.currentOffset, count).CopyTo(buffer);
            this.currentOffset += count;
            this.Position += count;

            return count;
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException("Blob downloads do not support seeking.");

        public override void SetLength(long value) =>
            throw new NotSupportedException("Blob downloads do not support setting length.");

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException("Blob downloads are read-only.");

        protected override void Dispose(bool disposing)
        {
            if (disposing && !this.disposed)
            {
                lease.Dispose();
                this.disposed = true;
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (!this.disposed)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
                this.disposed = true;
            }

            await base.DisposeAsync().ConfigureAwait(false);
        }

        private async Task<bool> EnsureChunkAsync(CancellationToken cancellationToken)
        {
            if (this.completed)
            {
                return false;
            }

            if (this.currentChunk is not null && this.currentOffset < this.currentChunk.Length)
            {
                return true;
            }

            // The blob length is known, so no extra lookup is needed to detect the end of the stream.
            if (this.Position >= this.Length)
            {
                this.completed = true;
                return false;
            }

            var chunk = await ReadWithStableOwnerAsync(lease.Context, (lockRows, token) =>
            {
                var context = lease.Context;
                var owners = lockRows ? LockReadRows(context, context.StorageBlobs) : context.StorageBlobs.AsNoTracking();
                var chunks = lockRows ? LockReadRows(context, context.StorageBlobChunks) : context.StorageBlobChunks.AsNoTracking();
                return (from content in chunks
                        where content.BlobId == blobId && content.Index == this.nextIndex
                        join owner in owners on content.BlobId equals owner.Id
                        where owner.ETag == etag
                        select new { content.Content, content.Length }).SingleOrDefaultAsync(token);
            }, cancellationToken)
                .ConfigureAwait(false);

            if (chunk is null)
            {
                throw new InvalidDataException($"Blob chunk {this.nextIndex} of blob {blobId} is missing or its version changed.");
            }

            this.nextIndex++;
            this.currentOffset = 0;
            this.currentChunk = chunk.Length == chunk.Content.Length
                ? chunk.Content
                : chunk.Content.AsSpan(0, chunk.Length).ToArray();

            return true;
        }
    }

    private sealed class ContextLease(IServiceScope scope, TContext context) : IDisposable, IAsyncDisposable
    {
        public TContext Context { get; } = context;

        public void Dispose()
        {
            scope.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            if (scope is IAsyncDisposable asyncDisposable)
            {
                return asyncDisposable.DisposeAsync();
            }

            this.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Shares bounded process coordination for nonrelational EF blob mutations across context types.</summary>
/// <example><code>services.AddBlobStorage().WithEntityFrameworkClient&lt;AppDbContext&gt;("reports");</code></example>
public abstract class EntityFrameworkBlobStoreProvider
{
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    /// <summary>Acquires local mutation coordination; relational contexts retain database transaction coordination.</summary>
    /// <example><code>using var gate = await AcquireMutationGateAsync(context, key, cancellationToken);</code></example>
    protected static async Task<IDisposable> AcquireMutationGateAsync(DbContext context, BlobKey key, CancellationToken cancellationToken)
    {
        if (context.Database.IsRelational())
        {
            return null;
        }

        var index = (int)((uint)HashCode.Combine(key.Container, key.Name) % (uint)Gates.Length);
        var semaphore = Gates[index];
        await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Lease(semaphore);
    }

    private sealed class Lease(SemaphoreSlim semaphore) : IDisposable
    {
        public void Dispose() => semaphore.Release();
    }
}
