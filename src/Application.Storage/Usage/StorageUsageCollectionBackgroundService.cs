// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Storage;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>Schedules independent usage cycles after host startup without a job scheduler.</summary>
/// <example><code>services.AddBackgroundWorker&lt;BlobStorageUsageCollectionService, BlobStorageUsageCollectionService&gt;();</code></example>
public abstract class StorageUsageCollectionBackgroundService : BackgroundWorkerService
{
    private static readonly BackgroundWorkOperation<(StorageUsageFeature Feature, StorageUsageCollectionOptions Options), ValueTuple> Collect = new(
        "collect-storage-usage", async (services, request, token) =>
        {
            await services.GetRequiredService<StorageUsageCollectionCoordinator>().CollectAsync(request.Feature, request.Options, token).ConfigureAwait(false);
            return Result<ValueTuple>.Success(default);
        });
    private readonly StorageUsageCollectionCoordinator coordinator;
    private readonly StorageUsageCollectionOptions options;
    private readonly StorageUsageFeature feature;
    private readonly TimeSpan startupDelay;
    private bool enabled;

    /// <summary>Creates a periodic worker with a bounded randomized startup delay.</summary>
    /// <example><code>base(feature, options, enabled, coordinator, scopes, lifetime, logger, clock);</code></example>
    protected StorageUsageCollectionBackgroundService(StorageUsageFeature feature, StorageUsageCollectionOptions options, bool enabled,
        StorageUsageCollectionCoordinator coordinator, IServiceScopeFactory scopes, IHostApplicationLifetime lifetime, ILogger logger, TimeProvider clock)
        : this(feature, options, enabled, coordinator, scopes, lifetime, logger, clock,
            options.StartupDelay + TimeSpan.FromMilliseconds(Random.Shared.NextDouble() * options.StartupJitter.TotalMilliseconds))
    {
    }

    private StorageUsageCollectionBackgroundService(StorageUsageFeature feature, StorageUsageCollectionOptions options, bool enabled,
        StorageUsageCollectionCoordinator coordinator, IServiceScopeFactory scopes, IHostApplicationLifetime lifetime, ILogger logger, TimeProvider clock, TimeSpan startupDelay)
        : base(new BackgroundWorkerServiceOptions { Interval = options.Interval, QueueCapacity = 1, StartupDelay = startupDelay }, lifetime, scopes, logger, clock)
    {
        this.feature = feature;
        this.options = options.Snapshot();
        this.coordinator = coordinator;
        this.enabled = enabled && options.Enabled && coordinator.HasProviders;
        this.startupDelay = startupDelay;
    }

    /// <inheritdoc />
    public override string Description => $"Collects cached {this.feature} usage observations.";

    /// <summary>Gets whether the running worker has room for an on-demand collection.</summary>
    /// <example><code>var available = worker.CollectionAvailable;</code></example>
    public bool CollectionAvailable
    {
        get
        {
            var status = this.GetStatus();
            return status.IsRunning && status.QueueEnabled && status.QueueDepth < status.QueueCapacity;
        }
    }

    /// <summary>Queues a feature-wide capture without waiting for provider measurements.</summary>
    /// <returns>The accepted work identifier, or an unavailable result when collection is inactive or its queue is full.</returns>
    /// <example><code>var request = worker.RequestCollection();</code></example>
    public Result<Guid> RequestCollection()
    {
        var result = this.Enqueue(Collect, (this.feature, this.options));
        return result.IsSuccess
            ? Result<Guid>.Success(result.Value.RequestId)
            : Result<Guid>.Failure(result.Messages, result.Errors);
    }

    /// <inheritdoc />
    protected override bool IsEnabled => this.enabled;

    /// <inheritdoc />
    protected override string AutomaticOperationName => Collect.Name;

    /// <inheritdoc />
    protected override bool PropagateWorkerFault => false;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (this.enabled)
        {
            this.enabled = await this.coordinator.PrepareAsync(this.feature, stoppingToken, this.options.Interval, this.TimeProvider.GetUtcNow() + this.startupDelay);
            this.coordinator.OnRequested(this.feature, () => this.RequestCollection().IsSuccess);
        }

        await base.ExecuteAsync(stoppingToken);
    }

    /// <inheritdoc />
    protected override Task DelayAutomaticWorkAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        // Startup can wait for the host. Later delays start only after an automatic cycle finishes.
        this.coordinator.SetNextDue(this.feature, this.TimeProvider.GetUtcNow() + delay);
        return base.DelayAutomaticWorkAsync(delay, cancellationToken);
    }

    /// <inheritdoc />
    protected override Task ExecuteIterationAsync(CancellationToken cancellationToken) =>
        this.ExecuteAutomaticAsync(Collect, (this.feature, this.options), cancellationToken);
}
