// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Storage;

using BridgingIT.DevKit.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// Runs bounded prefix deletes and provider-native expiration sweeps for blob storage.
/// </summary>
/// <remarks>
/// The service is safe to register even when no configured provider supports retention sweeping. Each provider is
/// responsible for using native indexes, leases, or conditional deletes so multiple application nodes can sweep safely.
/// </remarks>
/// <example>
/// <code>
/// services.AddBlobStorage().WithMaintenanceService(o =&gt; o.SweepInterval(TimeSpan.FromHours(1)));
/// </code>
/// </example>
/// <param name="scopeFactory">The root scope factory used to resolve keyed providers.</param>
/// <param name="registrations">The configured blob-store client registrations.</param>
/// <param name="options">The blob-storage options.</param>
/// <param name="applicationLifetime">The host application lifetime.</param>
/// <param name="timeProvider">The time provider used for deterministic scheduling.</param>
/// <param name="loggerFactory">The logger factory.</param>
/// <param name="permalinkQueue">The optional queue for permalink change notifications.</param>
public sealed partial class BlobStorageMaintenanceService(
    IServiceScopeFactory scopeFactory,
    IEnumerable<BlobStoreClientRegistration> registrations,
    BlobStorageOptions options,
    IHostApplicationLifetime applicationLifetime,
    TimeProvider timeProvider = null,
    ILoggerFactory loggerFactory = null,
    IStoragePermalinkChangeQueue permalinkQueue = null) : StorageMaintenanceBackgroundService(
        (options ?? throw new ArgumentNullException(nameof(options))).GetMaintenanceServiceOptions(),
        options.IsEnabled,
        scopeFactory,
        applicationLifetime,
        (loggerFactory ?? NullLoggerFactory.Instance).CreateLogger<BlobStorageMaintenanceService>(),
        timeProvider), IBlobStorageMaintenanceQueue
{
    private static readonly BackgroundWorkOperation<ValueTuple, BlobRetentionSweepSummary> Sweep = new(
        "blob-retention-sweep",
        static (services, _, token) => services.GetRequiredService<BlobStorageMaintenanceService>().SweepOnceAsync(token));

    private static readonly BackgroundWorkOperation<BlobDeletePrefixMaintenanceRequest, BlobDeletePrefixResult> DeletePrefix = new(
        "blob-delete-prefix",
        DeletePrefixAsync);

    private readonly IServiceScopeFactory scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
    private readonly IReadOnlyList<BlobStoreClientRegistration> registrations = registrations?.OrderBy(registration => registration.Name, StringComparer.OrdinalIgnoreCase).ToArray() ?? [];
    private readonly ILogger<BlobStorageMaintenanceService> logger = (loggerFactory ?? NullLoggerFactory.Instance).CreateLogger<BlobStorageMaintenanceService>();
    private readonly string workerId = $"{Environment.MachineName}:{Guid.NewGuid():N}";

    /// <inheritdoc />
    /// <example><code>var description = service.Description;</code></example>
    public override string Description =>
        "Removes expired blobs from supported stores and processes queued deletes by prefix.";

    /// <inheritdoc />
    public Result<BackgroundWorkReceipt<BlobDeletePrefixResult>> EnqueueBlobDeletePrefix(BlobDeletePrefixMaintenanceRequest request)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.StoreName) || string.IsNullOrWhiteSpace(request.Container) ||
            request.Options is null || request.Options.MaxItems is null or <= 0 || request.Options.Take is <= 0)
        {
            return Result<BackgroundWorkReceipt<BlobDeletePrefixResult>>.Failure(
                new BlobStoreValidationError("A named store, container, and positive MaxItems are required. Take must be positive when supplied."));
        }

        if (string.IsNullOrWhiteSpace(request.Prefix) && !request.Options.AllowFullScan)
        {
            return Result<BackgroundWorkReceipt<BlobDeletePrefixResult>>.Failure(
                new BlobStoreQueryTooBroadError("A nonblank prefix is required unless a full scan is approved."));
        }

        return this.Enqueue(DeletePrefix, request, request.WorkOptions);
    }

    /// <inheritdoc />
    public Result<BackgroundWorkReceipt<BlobRetentionSweepSummary>> EnqueueRetentionSweep(BackgroundWorkOptions workOptions = null) =>
        this.Enqueue(Sweep, default, workOptions);

    /// <inheritdoc />
    protected override string AutomaticOperationName => Sweep.Name;

    /// <inheritdoc />
    protected override Task ExecuteIterationAsync(CancellationToken cancellationToken) =>
        this.ExecuteAutomaticAsync(Sweep, default, cancellationToken);

    private static async Task<Result<BlobDeletePrefixResult>> DeletePrefixAsync(
        IServiceProvider services, BlobDeletePrefixMaintenanceRequest request, CancellationToken cancellationToken)
    {
        var factory = services.GetService<IBlobStoreClientFactory>();
        if (factory is null || !factory.GetRegistrations().Any(registration =>
            string.Equals(registration.Name, request.StoreName, StringComparison.OrdinalIgnoreCase)))
        {
            return Result<BlobDeletePrefixResult>.Failure(new NotFoundError("The requested blob store is not registered."));
        }

        return await factory.CreateClient(request.StoreName)
            .DeleteByPrefixAsync(request.Container, request.Prefix, request.Options, cancellationToken).ConfigureAwait(false);
    }

    private async Task<Result<BlobRetentionSweepSummary>> SweepOnceAsync(CancellationToken cancellationToken)
    {
        var validation = this.RetentionOptions.Validate();
        if (validation.IsFailure)
        {
            return Result<BlobRetentionSweepSummary>.Failure(validation);
        }

        var started = this.TimeProvider.GetUtcNow();
        var results = new List<BlobRetentionSweepResult>();
        var failedClientNames = new List<string>();
        var supportedClientCount = 0;

        LogSweepStarting(this.logger, Constants.LogKey, this.workerId, this.registrations.Count, started);

        foreach (var registration in this.registrations)
        {
            cancellationToken.ThrowIfCancellationRequested();

            await using var scope = this.scopeFactory.CreateAsyncScope();
            var provider = scope.ServiceProvider.GetKeyedService<IBlobStoreProvider>(registration.Name)
                as IBlobStoreRetentionProvider;
            if (provider is null)
            {
                LogStoreSkippedUnsupported(this.logger, Constants.LogKey, registration.Name, registration.ProviderName);
                continue;
            }

            supportedClientCount++;
            var request = new BlobRetentionSweepRequest
            {
                StoreName = registration.Name,
                ProviderName = registration.ProviderName,
                StartedAt = started,
                ExpiresOnOrBefore = started,
                BatchSize = this.RetentionOptions.BatchSize,
                MaxBatches = this.RetentionOptions.MaxBatchesPerStore,
                BatchDelay = this.RetentionOptions.BatchDelay,
                WorkerId = this.workerId
            };

            LogStoreSweepStarting(this.logger, Constants.LogKey, registration.Name, registration.ProviderName, request.BatchSize, request.MaxBatches);
            var result = await provider.SweepExpiredAsync(request, cancellationToken).ConfigureAwait(false);
            if (result.IsFailure)
            {
                failedClientNames.Add(registration.Name);
                LogStoreSweepFailed(
                    this.logger,
                    Constants.LogKey,
                    registration.Name,
                    registration.ProviderName,
                    string.Join("; ", result.Errors.Select(error => error.Message)));
                continue;
            }

            results.Add(result.Value);
            var client = scope.ServiceProvider.GetRequiredKeyedService<IBlobStoreClient>(registration.Name);
            if (permalinkQueue is not null && StoragePermalinkExtensions.FindBlobAccessor(client) is not null)
            {
                foreach (var key in result.Value.DeletedKeys)
                {
                    await permalinkQueue.EnqueueAsync(new(StorageResourceChangeKind.Deleted, StorageResourceLocation.ForBlob(registration.Name, key), occurredAt: started), cancellationToken).ConfigureAwait(false);
                }
            }

            LogStoreSweepCompleted(
                this.logger,
                Constants.LogKey,
                registration.Name,
                registration.ProviderName,
                result.Value.DeletedCount,
                result.Value.SkippedCount,
                result.Value.BatchCount);
        }

        var completed = this.TimeProvider.GetUtcNow();
        var summary = new BlobRetentionSweepSummary
        {
            StartedAt = started,
            CompletedAt = completed,
            ClientCount = this.registrations.Count,
            SupportedClientCount = supportedClientCount,
            DeletedCount = results.Sum(result => result.DeletedCount),
            Results = results,
            FailedClientNames = failedClientNames
        };

        LogSweepCompleted(
            this.logger,
            Constants.LogKey,
            this.workerId,
            summary.ClientCount,
            summary.SupportedClientCount,
            summary.DeletedCount,
            summary.FailedClientNames.Count);

        return summary.FailedClientNames.Count == 0
            ? Result<BlobRetentionSweepSummary>.Success(summary)
            : Result<BlobRetentionSweepSummary>.Failure(new BlobStoreProviderError(
                $"Blob retention sweep failed for client(s): {string.Join(", ", summary.FailedClientNames)}."));
    }

    [LoggerMessage(0, LogLevel.Debug, "[{LogKey}] blob retention sweep starting (workerId={WorkerId}, clientCount={ClientCount}, cutoff={Cutoff})")]
    private static partial void LogSweepStarting(ILogger logger, string logKey, string workerId, int clientCount, DateTimeOffset cutoff);

    [LoggerMessage(1, LogLevel.Debug, "[{LogKey}] blob retention skipped unsupported store (store={Store}, provider={Provider})")]
    private static partial void LogStoreSkippedUnsupported(ILogger logger, string logKey, string store, string provider);

    [LoggerMessage(2, LogLevel.Debug, "[{LogKey}] blob retention store sweep starting (store={Store}, provider={Provider}, batchSize={BatchSize}, maxBatches={MaxBatches})")]
    private static partial void LogStoreSweepStarting(ILogger logger, string logKey, string store, string provider, int batchSize, int maxBatches);

    [LoggerMessage(3, LogLevel.Warning, "[{LogKey}] blob retention store sweep failed (store={Store}, provider={Provider}, message={Message})")]
    private static partial void LogStoreSweepFailed(ILogger logger, string logKey, string store, string provider, string message);

    [LoggerMessage(4, LogLevel.Debug, "[{LogKey}] blob retention store sweep completed (store={Store}, provider={Provider}, deleted={DeletedCount}, skipped={SkippedCount}, batches={BatchCount})")]
    private static partial void LogStoreSweepCompleted(ILogger logger, string logKey, string store, string provider, int deletedCount, int skippedCount, int batchCount);

    [LoggerMessage(5, LogLevel.Debug, "[{LogKey}] blob retention sweep completed (workerId={WorkerId}, clientCount={ClientCount}, supportedClientCount={SupportedClientCount}, deleted={DeletedCount}, failedClientCount={FailedClientCount})")]
    private static partial void LogSweepCompleted(ILogger logger, string logKey, string workerId, int clientCount, int supportedClientCount, int deletedCount, int failedClientCount);

}
