// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Storage;

using Microsoft.Extensions.DependencyInjection;

/// <summary>Exports fixed registered summaries from cache without provider access.</summary>
/// <example><code>using var publisher = new StorageUsageMetricsPublisher(serviceProvider, snapshots, clock);</code></example>
public sealed class StorageUsageMetricsPublisher : IDisposable
{
    private readonly List<IDisposable> registrations = [];

    /// <summary>Registers the optional gauges once for the configured features.</summary>
    /// <example><code>var publisher = new StorageUsageMetricsPublisher(services, snapshots, clock);</code></example>
    public StorageUsageMetricsPublisher(IServiceProvider services, IStorageUsageSnapshotService snapshots, TimeProvider clock)
    {
        var metrics = services.GetService<IMetricsService>();
        if (metrics is null) return;
        // Capability factories may create metadata-only scopes. Resolve them before meter callbacks run.
        _ = services.GetServices<DocumentStoreClientDescriptor>().ToArray();
        _ = services.GetServices<BlobStoreClientRegistration>().ToArray();
        var files = services.GetService<FileStorageOptions>() is null ? [] : (services.GetService<IFileStorageProviderFactory>() as FileStorageProviderFactory)?.GetUsageRegistrations() ?? [];
        foreach (var feature in Enum.GetValues<StorageUsageFeature>())
        {
            if (feature == StorageUsageFeature.Files ? services.GetService<FileStorageOptions>() is null : feature == StorageUsageFeature.Blobs ? services.GetService<BlobStorageOptions>() is null : services.GetService<DocumentStorageOptions>() is null) continue;
            var prefix = feature == StorageUsageFeature.Files ? "bdk_filestorage_usage_" : feature == StorageUsageFeature.Blobs ? "bdk_blobstorage_usage_" : "bdk_documentstorage_usage_";
            var suffixes = feature == StorageUsageFeature.Files ? new[] { "items", "directories", "payload_bytes", "physical_data_bytes", "physical_directories_bytes", "physical_total_bytes", "snapshot_age_seconds" } : new[] { "items", "original_bytes", "stored_bytes", "bytes_saved", "compression_ratio", "physical_data_bytes", "physical_dimensions_bytes", "physical_total_bytes", "snapshot_age_seconds" };

            foreach (var suffix in suffixes)
            {
                var unit = suffix is "items" or "directories" ? "{item}" : (suffix == "bytes_saved" || suffix.EndsWith("bytes", StringComparison.Ordinal)) ? "By" : suffix == "snapshot_age_seconds" ? "s" : null;
                this.registrations.Add(metrics.RegisterObservableGauge(prefix + suffix, () => Observe(feature, suffix, services, snapshots, clock, files), unit));
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var registration in this.registrations) registration?.Dispose();
    }

    private static IEnumerable<MetricGaugeMeasurement> Observe(StorageUsageFeature feature, string suffix, IServiceProvider services, IStorageUsageSnapshotService snapshots, TimeProvider clock, IReadOnlyList<FileStorageUsageRegistration> files)
    {
        var resources = services.GetService<MetricsResourceCoordinator>();
        var summaries = new List<(StorageUsageSnapshot View, List<MetricTag> Tags)>();
        foreach (var (source, captured) in snapshots.GetCapturedSources(feature))
        {
            var resourceId = MetricsStorageIdentity.Hash(feature == StorageUsageFeature.Documents ? "documentstorage" : feature == StorageUsageFeature.Blobs ? "blobstorage" : "filestorage", source.PhysicalStoreKey);
            if (resources?.GetAuthority(resourceId) is not { } authority) continue;
            if (captured is null || captured.Token != authority.Token || captured.Fence != authority.Fence || captured.Generation != authority.Generation) continue;
            var ownershipTags = new List<MetricTag> { new("resource_id", resourceId), new("resource_lease_token", authority.Token.ToString("N")), new("resource_lease_fence", authority.Fence), new("metrics_generation", authority.Generation) };

            summaries.Add((source, [new("scope_kind", "feature"), .. ownershipTags]));
            if (suffix.StartsWith("physical_", StringComparison.Ordinal)) continue;
            foreach (var binding in source.Bindings)
            {
                var scopeName = binding.LocationName ?? binding.DocumentType;
                var point = scopeName is null ? source.Totals : source.Scopes.FirstOrDefault(value => value.Scope == scopeName);
                if (point is not null) summaries.Add((source with { Totals = point }, [new("scope_kind", "client"), new("client", binding.ClientId), .. ownershipTags]));
            }

            if (feature != StorageUsageFeature.Blobs)
            {
                var registered = source.Bindings.Select(binding => binding.LocationName ?? binding.DocumentType).Where(scope => scope is not null).ToHashSet(StringComparer.Ordinal);
                foreach (var scope in source.Scopes.Where(scope => registered.Contains(scope.Scope)))
                    summaries.Add((source with { Totals = scope }, [new("scope_kind", feature == StorageUsageFeature.Documents ? "document_type" : "location"), new(feature == StorageUsageFeature.Documents ? "document.type" : "location", scope.Scope), .. ownershipTags]));
            }
        }

        /* Registered selectors are represented by each source's bindings. */
        foreach (var (view, tags) in summaries)
        {
            var point = view.Totals;
            var observation = suffix switch { "directories" => point.DirectoryCount, "payload_bytes" => point.PayloadBytes, "items" => point.ItemCount, "original_bytes" => point.OriginalBytes, "stored_bytes" => point.StoredBytes, _ => null };

            var value = suffix switch
            {
                "items" or "directories" or "payload_bytes" or "original_bytes" or "stored_bytes" => observation.Value,
                "bytes_saved" => point.BytesSaved, "compression_ratio" => point.CompressionRatio,
                "physical_directories_bytes" => view.PhysicalSize.DirectoriesBytes, "physical_data_bytes" => view.PhysicalSize.DataBytes, "physical_dimensions_bytes" => view.PhysicalSize.DimensionsBytes, "physical_total_bytes" => view.PhysicalSize.TotalBytes,
                "snapshot_age_seconds" => (tags[0].Value is "feature" ? new[] { point.CapturedAt, view.PhysicalSize.CapturedAt }.Where(value => value.HasValue).Min() : point.CapturedAt) is { } time ? Math.Max(0, (clock.GetUtcNow() - time).TotalSeconds) : null, _ => null
            };

            if (!value.HasValue) continue;
            tags.Add(new("state", observation?.IsStale == true || point.State == StorageUsageState.Stale || (suffix.StartsWith("physical_", StringComparison.Ordinal) && view.PhysicalSize.IsStale) ? "stale" : view.State.ToString().ToLowerInvariant()));
            tags.Add(new("quality", suffix.StartsWith("physical_", StringComparison.Ordinal) ? "database_reported" : observation?.Quality.ToString().ToLowerInvariant() ?? "estimated"));
            yield return new(value.Value, tags);
        }
    }
}
