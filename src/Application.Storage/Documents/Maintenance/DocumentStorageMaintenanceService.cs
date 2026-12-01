// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Storage;

using BridgingIT.DevKit.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>Runs bounded query deletions and provider-native expiration sweeps for document storage.</summary>
/// <param name="scopeFactory">The root scope factory used to resolve each keyed client in a fresh owned scope.</param>
/// <param name="options">The top-level feature and shared retention scheduling options.</param>
/// <param name="descriptors">The immutable named client registrations considered by each sweep.</param>
/// <param name="applicationLifetime">The host lifetime used to delay scheduling until application startup completes.</param>
/// <param name="timeProvider">The clock used for scheduling and expiration cutoffs.</param>
/// <param name="logger">The typed logger used for non-sensitive sweep outcomes.</param>
/// <param name="permalinkQueue">The optional queue for permalink change notifications.</param>
/// <remarks>
/// Unsupported providers are skipped. Retention-capable providers are resolved from the same container-owned client graph
/// used by application operations, preventing duplicate providers and respecting configured lifetimes. Scheduling is
/// serialized and monitored by <see cref="BackgroundWorkerService" />.
/// </remarks>
/// <example><code>var admitted = service.EnqueueRetentionSweep();</code></example>
public sealed class DocumentStorageMaintenanceService(
    IServiceScopeFactory scopeFactory,
    DocumentStorageOptions options,
    IEnumerable<DocumentStoreClientDescriptor> descriptors,
    IHostApplicationLifetime applicationLifetime,
    TimeProvider timeProvider,
    ILogger<DocumentStorageMaintenanceService> logger,
    IStoragePermalinkChangeQueue permalinkQueue = null) : StorageMaintenanceBackgroundService(
        (options ?? throw new ArgumentNullException(nameof(options))).GetMaintenanceServiceOptions(),
        options.IsEnabled,
        scopeFactory,
        applicationLifetime,
        logger,
        timeProvider), IDocumentStorageMaintenanceQueue
{
    private static readonly BackgroundWorkOperation<ValueTuple, IReadOnlyList<DocumentRetentionSweepResult>> Sweep = new(
        "document-retention-sweep",
        static (services, _, token) => services.GetRequiredService<DocumentStorageMaintenanceService>().SweepOnceAsync(token));

    private readonly IServiceScopeFactory scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
    private readonly ILogger<DocumentStorageMaintenanceService> logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly IReadOnlyList<DocumentStoreClientDescriptor> descriptors = descriptors?.ToArray() ?? [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DocumentRetentionDiagnostics> outcomes = new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    /// <example><code>var description = service.Description;</code></example>
    public override string Description =>
        "Removes expired documents from supported stores and processes queued deletes by query.";

    /// <summary>Gets the latest completed retention outcome for a registered client.</summary>
    /// <param name="clientId">The stable descriptor client identifier.</param>
    /// <returns>The latest outcome, or null before the first supported sweep completes.</returns>
    /// <example><code>var outcome = service.GetLastOutcome(descriptor.ClientId);</code></example>
    public DocumentRetentionDiagnostics GetLastOutcome(string clientId) =>
        string.IsNullOrWhiteSpace(clientId) ? null : this.outcomes.GetValueOrDefault(clientId);

    /// <inheritdoc />
    public Result<BackgroundWorkReceipt<DocumentBatchResult<DocumentKey>>> EnqueueDeleteByQuery<T>(
        DocumentDeleteByQueryMaintenanceRequest<T> request) where T : class, new()
    {
        if (request is null || request.Query is null || string.IsNullOrWhiteSpace(request.ClientName) ||
            request.Options is null || request.Options.MaxItems <= 0 || request.Query.Take is <= 0)
        {
            return Result<BackgroundWorkReceipt<DocumentBatchResult<DocumentKey>>>.Failure(new DocumentStoreInvalidQueryError(
                "A named client, query, and positive MaxItems are required. Query Take must be positive when supplied."));
        }

        return this.Enqueue(DeleteByQuery<T>.Operation, request, request.WorkOptions);
    }

    /// <inheritdoc />
    public Result<BackgroundWorkReceipt<IReadOnlyList<DocumentRetentionSweepResult>>> EnqueueRetentionSweep(BackgroundWorkOptions workOptions = null) =>
        this.Enqueue(Sweep, default, workOptions);

    /// <inheritdoc />
    protected override string AutomaticOperationName => Sweep.Name;

    /// <inheritdoc />
    protected override Task ExecuteIterationAsync(CancellationToken cancellationToken) =>
        this.ExecuteAutomaticAsync(Sweep, default, cancellationToken);

    private async Task<Result<IReadOnlyList<DocumentRetentionSweepResult>>> SweepOnceAsync(CancellationToken cancellationToken)
    {
        var validation = this.RetentionOptions.Validate();
        if (validation.IsFailure)
        {
            return Result<IReadOnlyList<DocumentRetentionSweepResult>>.Failure(validation);
        }

        var results = new List<DocumentRetentionSweepResult>();
        foreach (var descriptor in this.descriptors)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var scope = this.scopeFactory.CreateAsyncScope();
            var key = new DocumentStoreServiceKey(descriptor.DocumentType, descriptor.Name);
            var provider = scope.ServiceProvider.GetRequiredKeyedService<IDocumentStoreProvider>(key);
            if (provider is not IDocumentStoreRetentionProvider retention)
            {
                continue;
            }

            var sweepStartedAt = this.TimeProvider.GetUtcNow();
            var result = await retention.SweepExpiredAsync(new()
            {
                DocumentType = descriptor.TypeIdentity,
                VisibilityCutoff = sweepStartedAt,
                BatchSize = this.RetentionOptions.BatchSize,
                MaxBatches = this.RetentionOptions.MaxBatchesPerStore,
                BatchDelay = this.RetentionOptions.BatchDelay
            }, cancellationToken);
            if (result.IsFailure)
            {
                this.outcomes[descriptor.ClientId] = new()
                {
                    CompletedAt = this.TimeProvider.GetUtcNow(),
                    IsSuccess = false,
                    Detail = result.Errors.FirstOrDefault()?.Message ?? "Retention sweep failed."
                };
                this.logger.LogWarning("[DocumentStorage] retention sweep failed (clientName={ClientName}, provider={Provider})", descriptor.Name, descriptor.ProviderName);
                return Result<IReadOnlyList<DocumentRetentionSweepResult>>.Failure(result);
            }

            results.Add(result.Value);
            var accessor = scope.ServiceProvider.GetRequiredKeyedService<IDocumentStoreClientAccessor>(key);
            if (permalinkQueue is not null && accessor?.PermalinksEnabled == true)
            {
                foreach (var documentKey in result.Value.DeletedKeys)
                {
                    await permalinkQueue.EnqueueAsync(new(StorageResourceChangeKind.Deleted, StorageResourceLocation.ForDocument(descriptor.ClientId, documentKey), occurredAt: sweepStartedAt), cancellationToken);
                }
            }

            this.outcomes[descriptor.ClientId] = new()
            {
                CompletedAt = this.TimeProvider.GetUtcNow(),
                IsSuccess = true,
                DeletedCount = result.Value.DeletedCount,
                BatchCount = result.Value.BatchCount,
                HasMore = result.Value.HasMore,
                Detail = "Retention sweep completed."
            };
            this.logger.LogInformation("[DocumentStorage] retention sweep completed (clientName={ClientName}, deletedCount={DeletedCount}, batchCount={BatchCount})", descriptor.Name, result.Value.DeletedCount, result.Value.BatchCount);
        }

        return Result<IReadOnlyList<DocumentRetentionSweepResult>>.Success(results);
    }

    private static class DeleteByQuery<T> where T : class, new()
    {
        internal static readonly BackgroundWorkOperation<DocumentDeleteByQueryMaintenanceRequest<T>, DocumentBatchResult<DocumentKey>> Operation = new(
            "document-delete-by-query",
            ExecuteAsync,
            static result => result.FailedKeys.Count > 0);

        private static async Task<Result<DocumentBatchResult<DocumentKey>>> ExecuteAsync(
            IServiceProvider services, DocumentDeleteByQueryMaintenanceRequest<T> request, CancellationToken cancellationToken)
        {
            var client = services.GetService<IDocumentStoreClientFactory>()?.CreateClient<T>(request.ClientName);
            return client is null
                ? Result<DocumentBatchResult<DocumentKey>>.Failure(new NotFoundError("The requested document client is not registered."))
                : await client.DeleteByQueryAsync(request.Query, request.Options, cancellationToken).ConfigureAwait(false);
        }
    }
}
