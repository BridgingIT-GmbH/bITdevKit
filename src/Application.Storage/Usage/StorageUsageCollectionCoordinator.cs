// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Storage;

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

/// <summary>Serializes diagnostics per database and isolates individual provider failures.</summary>
/// <example><code>await coordinator.CollectAsync(StorageUsageFeature.Blobs, options, token);</code></example>
public sealed class StorageUsageCollectionCoordinator(IEnumerable<IStorageUsageProvider> providers, IStorageUsageSnapshotWriter snapshots,
    TimeProvider clock, ILogger<StorageUsageCollectionCoordinator> logger, StorageUsageMetricsPublisher metricsPublisher,
    IEnumerable<IStorageUsageProviderSource> sources = null, IMetricsControl control = null, MetricsResourceCoordinator resources = null,
    MetricsHealthRegistry health = null)
{
    private readonly ConcurrentDictionary<(StorageUsageFeature Feature, string RawKey), string> physicalAliases = new();
    private readonly ConcurrentDictionary<StorageUsageFeature, DateTimeOffset> nextDue = new();
    private readonly ConcurrentDictionary<IStorageUsageProvider, StorageUsageProviderDescriptor> descriptions = new(ReferenceEqualityComparer.Instance);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> gates = new(StringComparer.Ordinal);

    /// <summary>Gets whether any optional adapters are registered, avoiding idle timers for ordinary in-memory storage.</summary>
    /// <example><code>var available = coordinator.HasProviders;</code></example>
    public bool HasProviders => this.Providers.Any();

    private IEnumerable<IStorageUsageProvider> Providers => providers.Concat((sources ?? []).SelectMany(source => source.GetProviders()));

    /// <summary>Checks metadata-only adapter descriptions before scheduling and publishes unsupported sources without querying them.</summary>
    /// <example><code>var supported = await coordinator.PrepareAsync(StorageUsageFeature.Documents, token);</code></example>
    public async Task<bool> PrepareAsync(StorageUsageFeature feature, CancellationToken cancellationToken = default,
        TimeSpan? interval = null, DateTimeOffset? eligibleAtUtc = null)
    {
        using var admission = control?.TryBeginOperation(MetricsActivity.Collection);
        if (control is not null && (admission is null || !control.IsStorageEnabled)) return this.HasProviders;
        var cadence = interval ?? new StorageUsageCollectionOptions().Interval;
        if (eligibleAtUtc.HasValue) this.nextDue[feature] = eligibleAtUtc.Value;
        var (described, unresolved) = await this.DescribeAsync(feature, cadence, cancellationToken);
        // A transient admission failure keeps the normal retry cycle, for example during database creation.
        var supported = unresolved;
        foreach (var registration in described)
        {
            var descriptor = registration.Descriptor;
            try
            {
                if (descriptor.Capabilities.IsSupported)
                {
                    supported = true;
                    var key = Key(descriptor);
                    health?.RegisterGroup(key, cadence, eligibleAtUtc: eligibleAtUtc);
                    if (resources is not null) await resources.AcquireAsync(key.ResourceId, key.Collector, cancellationToken);
                    continue;
                }

                var now = clock.GetUtcNow();
                snapshots.Publish(StorageUsageEstimator.Estimate(new() { Descriptor = descriptor, StartedAt = now, CompletedAt = now, State = StorageUsageState.Unsupported, ReasonCode = "provider-unsupported" }, new()));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception) { logger.LogWarning("[StorageUsage] provider admission unavailable"); }
        }

        return supported;
    }

    /// <summary>Connects a worker's nonblocking queue to provider-backed collection requests.</summary>
    /// <example><code>coordinator.OnRequested(feature, () => worker.RequestCollection());</code></example>
    public void OnRequested(StorageUsageFeature feature, Func<bool> requested) => resources?.OnRequested(FeatureName(feature), requested);

    /// <summary>Updates the shared schedule after startup or an automatic cycle. Manual work leaves the next automatic deadline in place.</summary>
    /// <example><code>coordinator.SetNextDue(StorageUsageFeature.Documents, clock.GetUtcNow() + interval);</code></example>
    public void SetNextDue(StorageUsageFeature feature, DateTimeOffset nextDueAtUtc)
    {
        if (health is null) return;
        this.nextDue[feature] = nextDueAtUtc;
        foreach (var descriptor in this.descriptions.Values.Where(item => item.Feature == feature && item.Capabilities.IsSupported))
            health.SetNextDue(Key(this.ResolveAlias(descriptor)), nextDueAtUtc);
    }

    /// <summary>Collects each unique physical feature store once, skipping a busy database.</summary>
    /// <example><code>await coordinator.CollectAsync(StorageUsageFeature.Documents, options);</code></example>
    public async Task CollectAsync(StorageUsageFeature feature, StorageUsageCollectionOptions options, CancellationToken cancellationToken = default)
    {
        using var admission = control?.TryBeginOperation(MetricsActivity.Collection);
        if (control is not null && (admission is null || !control.IsStorageEnabled)) return;
        _ = metricsPublisher;
        var state = control?.GetState();
        var (described, _) = await this.DescribeAsync(feature, options.Interval, cancellationToken);

        foreach (var group in described.GroupBy(value => value.Descriptor.PhysicalStoreKey, StringComparer.Ordinal))
        {
            var (provider, source, available, _) = group.OrderByDescending(value => value.Available).First();
            var descriptor = source with { Bindings = group.SelectMany(value => value.Descriptor.Bindings).Distinct().ToArray() };

            var key = Key(descriptor);
            if (descriptor.Capabilities.IsSupported && options.Enabled) health?.RegisterGroup(key, options.Interval);
            var authority = resources is null || !descriptor.Capabilities.IsSupported ? null : await resources.AcquireAsync(key.ResourceId, key.Collector, cancellationToken);
            if (resources is not null && descriptor.Capabilities.IsSupported && authority is null) continue;
            if (authority is not null && !this.Current(authority, state)) continue;
            var started = clock.GetUtcNow();
            var receipt = authority is not null && options.Enabled
                ? health?.BeginAttempt(key, authority, this.nextDue.TryGetValue(feature, out var due) && due > started ? due : null)
                : null;
            StorageUsageCapture capture = new() { Descriptor = descriptor, StartedAt = started, CompletedAt = started, State = !options.Enabled ? StorageUsageState.Disabled : StorageUsageState.Unsupported, ReasonCode = !options.Enabled ? "collection-disabled" : "provider-unsupported" };

            if (!available)
            {
                capture = capture with { State = StorageUsageState.Failed, ReasonCode = "description-unavailable" };
            }
            else if (options.Enabled && descriptor.Capabilities.IsSupported)
            {
                var gate = this.gates.GetOrAdd(descriptor.DatabaseKey, _ => new(1, 1));
                if (!await gate.WaitAsync(0, cancellationToken))
                {
                    capture = capture with { State = StorageUsageState.Stale, ReasonCode = "database-busy" };
                }
                else
                {
                    try
                    {
                        using var timeout = new CancellationTokenSource(options.CollectionTimeout, clock);
                        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
                        var result = await provider.CaptureAsync(options.Snapshot(), linked.Token);
                        capture = result.IsSuccess
                            ? result.Value with { Descriptor = (result.Value.Descriptor.IsPhysicalIdentityResolved ? result.Value.Descriptor : descriptor) with { Bindings = descriptor.Bindings } }
                            : capture with
                            {
                                State = StorageUsageState.Failed,
                                ReasonCode = result.Errors.OfType<StorageUsageCollectionError>().FirstOrDefault()?.ReasonCode switch
                                {
                                    "Timeout" or "timeout" or "capture-timeout" => "capture-timeout",
                                    "Busy" or "busy" or "database-busy" => "database-busy",
                                    _ => "capture-unavailable"
                                }
                            };
                    }
                    catch (TimeoutException) { capture = capture with { State = StorageUsageState.Stale, ReasonCode = "capture-timeout" }; }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { capture = capture with { State = StorageUsageState.Stale, ReasonCode = "capture-timeout" }; }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception) { capture = capture with { State = StorageUsageState.Failed, ReasonCode = "capture-failed" }; logger.LogWarning("[StorageUsage] collection unavailable for {Feature}", feature); }
                    finally { gate.Release(); }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (authority is not null && !this.Current(authority, state)) continue;
            if (capture.Descriptor.Feature != feature || group.Any(alias => this.ResolveKey(feature, alias.RawKey) != descriptor.PhysicalStoreKey)) continue;
            if (capture.Descriptor.IsPhysicalIdentityResolved && capture.Descriptor.PhysicalStoreKey != descriptor.PhysicalStoreKey)
            {
                snapshots.ResolvePhysicalStoreIdentity(feature, descriptor.PhysicalStoreKey, capture.Descriptor.PhysicalStoreKey);
                foreach (var alias in group) this.physicalAliases[(feature, alias.RawKey)] = capture.Descriptor.PhysicalStoreKey;
                resources?.Unregister(key.ResourceId);
                health?.UnregisterGroup(key);
                health?.RegisterGroup(Key(capture.Descriptor), options.Interval);
                // This read was admitted for the provisional identity. Wait for the resolved identity's own lease.
                if (authority is not null) continue;
            }

            capture = capture with { CompletedAt = clock.GetUtcNow() };
            if (receipt is not null) this.Complete(receipt, capture);
            snapshots.Publish(StorageUsageEstimator.Estimate(capture, options), authority);
        }
    }

    private async Task<(List<Description> Registrations, bool Unresolved)> DescribeAsync(StorageUsageFeature feature, TimeSpan interval, CancellationToken cancellationToken)
    {
        var described = new List<Description>();
        var unresolved = false;
        foreach (var provider in this.Providers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            StorageUsageProviderDescriptor descriptor = null;
            try
            {
                var result = await provider.DescribeAsync(cancellationToken);
                if (result.IsSuccess) descriptor = this.descriptions[provider] = result.Value;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception) { logger.LogWarning("[StorageUsage] provider description unavailable"); }

            var available = descriptor is not null;
            if (!available && !this.descriptions.TryGetValue(provider, out descriptor))
            {
                unresolved = true;
                continue;
            }

            if (descriptor.Feature == feature) described.Add(new(provider, this.ResolveAlias(descriptor), available, descriptor.PhysicalStoreKey));
        }

        if (health is not null)
        {
            var registration = new MetricsGroupKey(FeatureName(feature), "registration");
            if (unresolved) health.RegisterGroup(registration, interval, unavailableReason: "identity-unresolved");
            else health.UnregisterGroup(registration);
            var unsupported = new MetricsGroupKey(FeatureName(feature), "usage");
            if (described.Any(item => !item.Descriptor.Capabilities.IsSupported)) health.RegisterGroup(unsupported, interval, unavailableReason: "provider-unsupported");
            else health.UnregisterGroup(unsupported);
        }

        return (described, unresolved);
    }

    private bool Current(MetricsResourceAuthority authority, MetricsControlState state)
    {
        var current = resources.GetAuthority(authority.ResourceId);
        var controls = control?.GetState();
        return current is not null && current.Token == authority.Token && current.Fence == authority.Fence && current.Generation == authority.Generation
            && controls?.CollectionVersion == state?.CollectionVersion && controls?.StorageVersion == state?.StorageVersion;
    }

    private void Complete(MetricsHealthAttempt receipt, StorageUsageCapture capture)
    {
        if (capture.State == StorageUsageState.Unsupported)
        {
            health.CompleteAttempt(receipt, null, unavailableReason: "provider-unsupported");
            return;
        }

        // Read actual catalog evidence, including zero counts. Missing sampled scopes do not invalidate the catalog.
        DateTimeOffset? observed = null;
        var size = capture.PhysicalSize;
        void Observe(bool present, DateTimeOffset? at)
        {
            if (!present) return;
            var time = at ?? capture.CompletedAt;
            if (observed is null || time > observed) observed = time;
        }

        Observe(capture.ItemCount.Value.HasValue && !capture.ItemCount.IsStale, capture.ItemCount.CapturedAt);
        Observe(capture.DirectoryCount.Value.HasValue && !capture.DirectoryCount.IsStale, capture.DirectoryCount.CapturedAt);
        Observe(size.DataBytes.HasValue && !size.DataIsStale, size.DataCapturedAt ?? size.CapturedAt);
        Observe(size.DimensionsBytes.HasValue && !size.DimensionsIsStale, size.DimensionsCapturedAt ?? size.CapturedAt);
        Observe(size.DirectoriesBytes.HasValue && !size.DirectoriesIsStale, size.DirectoriesCapturedAt ?? size.CapturedAt);
        var failure = capture.ReasonCode switch
        {
            "database-busy" => "busy",
            "capture-timeout" => "timeout",
            "description-unavailable" => "description-unavailable",
            null or "catalog-only" or "sampling-unverified" or "row-versioning-required" or "sampling-layout-unsupported" or "sample-overflow"
                when observed.HasValue && capture.State is StorageUsageState.Available or StorageUsageState.Partial => null,
            _ => "read-failed"
        };
        health.CompleteAttempt(receipt, observed, failure);
    }

    private static MetricsGroupKey Key(StorageUsageProviderDescriptor descriptor) => new(FeatureName(descriptor.Feature), "usage", ResourceId(descriptor));

    private static string ResourceId(StorageUsageProviderDescriptor descriptor) => MetricsStorageIdentity.Hash(FeatureName(descriptor.Feature), descriptor.PhysicalStoreKey);

    private static string FeatureName(StorageUsageFeature feature) => feature switch { StorageUsageFeature.Documents => "documentstorage", StorageUsageFeature.Blobs => "blobstorage", _ => "filestorage" };

    private string ResolveKey(StorageUsageFeature feature, string key) =>
        this.physicalAliases.TryGetValue((feature, key), out var resolved) ? resolved : key;

    private StorageUsageProviderDescriptor ResolveAlias(StorageUsageProviderDescriptor descriptor) =>
        descriptor with { PhysicalStoreKey = this.ResolveKey(descriptor.Feature, descriptor.PhysicalStoreKey) };

    private sealed record Description(IStorageUsageProvider Provider, StorageUsageProviderDescriptor Descriptor, bool Available, string RawKey);
}
