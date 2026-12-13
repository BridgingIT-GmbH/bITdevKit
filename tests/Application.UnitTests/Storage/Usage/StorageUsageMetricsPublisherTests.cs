// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.UnitTests.Storage;

using System.Diagnostics.Metrics;
using Application.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

/// <summary>Verifies bounded metric families and registered inventory summaries.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~StorageUsageMetricsPublisherTests</code></example>
[Collection(ProcessWideStateTestCollection.Name)]
public sealed class StorageUsageMetricsPublisherTests
{
    /// <summary>Reacquiring a lease cannot relabel a sample captured under the previous fence.</summary>
    /// <example><code>await tests.Observe_ReacquiredLease_RequiresANewMeasurement();</code></example>
    [Fact]
    public async Task Observe_ReacquiredLease_RequiresANewMeasurement()
    {
        using var metrics = new MetricsService();
        var collection = new ServiceCollection();
        collection.AddSingleton<IMetricsService>(metrics);
        collection.AddMetricsStorage();
        collection.AddBlobStorage().WithClient("archive", _ => new InMemoryBlobStoreProvider());
        using var services = collection.BuildServiceProvider();
        var cache = services.GetRequiredService<StorageUsageSnapshotService>();
        var resources = services.GetRequiredService<MetricsResourceCoordinator>();
        var snapshot = StorageUsageSnapshotServiceTests.Snapshot(DateTimeOffset.UtcNow, "container", 100, StorageUsageFeature.Blobs);
        Publish(services, cache, snapshot);
        var resource = MetricsStorageIdentity.Hash("blobstorage", snapshot.PhysicalStoreKey);
        var old = resources.GetAuthority(resource);
        using var publisher = services.GetRequiredService<StorageUsageMetricsPublisher>();
        using var listener = new MeterListener();
        var rows = new List<double>();
        listener.InstrumentPublished = (instrument, meter) => { if (instrument.Name == "bdk_blobstorage_usage_items") meter.EnableMeasurementEvents(instrument); };

        listener.SetMeasurementEventCallback<double>((_, value, _, _) => rows.Add(value));
        listener.Start();
        listener.RecordObservableInstruments();
        rows.ShouldNotBeEmpty();
        rows.Clear();

        await resources.ReleaseAsync();
        var successor = await resources.AcquireAsync(resource, "blobstorage");
        successor.Fence.ShouldBeGreaterThan(old.Fence);
        listener.RecordObservableInstruments();
        rows.ShouldBeEmpty();
        cache.Publish(snapshot with { CompletedAt = snapshot.CompletedAt.AddSeconds(1) }, successor);
        listener.RecordObservableInstruments();
        rows.ShouldNotBeEmpty();
    }

    /// <summary>Resolves metadata capability factories before the first observable callback, including factories that create scopes.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Observe_FirstCollection_DoesNotResolveCapabilityScopes</code></example>
    [Fact]
    public void Observe_FirstCollection_DoesNotResolveCapabilityScopes()
    {
        using var metrics = new MetricsService();
        var metadataScopes = 0;
        var collection = new ServiceCollection();
        collection.AddSingleton<IMetricsService>(metrics);
        collection.AddDocumentStorage().RegisterProvider<Invoice>(_ => throw new InvalidOperationException("Observation must not resolve an item provider."), "Entity Framework", capabilitiesFactory: provider =>
        {
            using var scope = provider.CreateScope();
            metadataScopes++;
            return new();
        });
        collection.AddBlobStorage().RegisterClient("archive", _ => throw new InvalidOperationException(), providerName: "Entity Framework", capabilitiesFactory: provider =>
        {
            using var scope = provider.CreateScope();
            metadataScopes++;
            return new();
        });
        using var services = collection.BuildServiceProvider();
        using var sut = services.GetRequiredService<StorageUsageMetricsPublisher>();
        metadataScopes.ShouldBe(2);
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meter) => { if (instrument.Name.StartsWith("bdk_documentstorage_usage_", StringComparison.Ordinal) || instrument.Name.StartsWith("bdk_blobstorage_usage_", StringComparison.Ordinal)) meter.EnableMeasurementEvents(instrument); };

        listener.SetMeasurementEventCallback<double>((_, _, _, _) => { });
        listener.Start();

        listener.RecordObservableInstruments();

        metadataScopes.ShouldBe(2);
    }

    /// <summary>Verifies observe container churn uses fixed registered summaries and no provider work.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Observe_ContainerChurn_UsesFixedRegisteredSummariesAndNoProviderWork</code></example>
    [Fact]
    public void Observe_ContainerChurn_UsesFixedRegisteredSummariesAndNoProviderWork()
    {
        using var metrics = new MetricsService();
        var clock = new FakeTimeProvider();
        var collection = new ServiceCollection();
        collection.AddSingleton<IMetricsService>(metrics);
        collection.AddSingleton<TimeProvider>(clock);
        collection.AddMetricsStorage();
        collection.AddBlobStorage().WithClient("archive", _ => new InMemoryBlobStoreProvider()).WithClient("alias", _ => new InMemoryBlobStoreProvider());
        using var services = collection.BuildServiceProvider();
        var cache = services.GetRequiredService<StorageUsageSnapshotService>();
        using var publisher = services.GetRequiredService<StorageUsageMetricsPublisher>();
        using var listener = new MeterListener();
        var instruments = new HashSet<string>();
        var units = new Dictionary<string, string>();
        var observations = new List<(string Name, double Value, KeyValuePair<string, object>[] Tags)>();
        listener.InstrumentPublished = (instrument, meter) => { if (instrument.Name.StartsWith("bdk_blobstorage_usage_", StringComparison.Ordinal)) { instruments.Add(instrument.Name); units[instrument.Name] = instrument.Unit; meter.EnableMeasurementEvents(instrument); } };

        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => observations.Add((instrument.Name, value, tags.ToArray())));
        listener.Start();
        for (var index = 0; index < 20; index++)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            Publish(services, cache, StorageUsageSnapshotServiceTests.Snapshot(clock.GetUtcNow(), "container-" + index, 100, StorageUsageFeature.Blobs) with { Bindings = [new() { ClientId = "archive", ClientName = "archive" }, new() { ClientId = "alias", ClientName = "alias" }] });
            listener.RecordObservableInstruments();
        }

        instruments.Count.ShouldBe(9);
        units["bdk_blobstorage_usage_bytes_saved"].ShouldBe("By");
        units["bdk_blobstorage_usage_items"].ShouldBe("{item}");
        units["bdk_blobstorage_usage_snapshot_age_seconds"].ShouldBe("s");
        observations.Where(value => value.Name.EndsWith("compression_ratio", StringComparison.Ordinal)).ShouldAllBe(value => value.Value == 0.25);
        observations.SelectMany(value => value.Tags).ShouldNotContain(tag => tag.Key.Contains("container", StringComparison.Ordinal));
        observations.SelectMany(value => value.Tags).ShouldNotContain(tag => (tag.Value as string ?? string.Empty).StartsWith("container-", StringComparison.Ordinal));
        observations.Where(value => value.Name.EndsWith("physical_total_bytes", StringComparison.Ordinal)).ShouldAllBe(value => value.Tags.Any(tag => tag.Key == "scope_kind" && string.Equals(tag.Value as string, "feature")));
        observations.Where(value => value.Name.EndsWith("items", StringComparison.Ordinal)).Select(value => value.Tags.First(tag => tag.Key == "scope_kind").Value).Distinct().Count().ShouldBe(2);
    }

    /// <summary>Verifies observe multiple features and document types deduplicates aliases and publishes independent summaries.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Observe_MultipleFeaturesAndDocumentTypes_DeduplicatesAliasesAndPublishesIndependentSummaries</code></example>
    [Fact]
    public void Observe_MultipleFeaturesAndDocumentTypes_DeduplicatesAliasesAndPublishesIndependentSummaries()
    {
        using var metrics = new MetricsService();
        var clock = new FakeTimeProvider();
        var collection = new ServiceCollection();
        collection.AddSingleton<IMetricsService>(metrics);
        collection.AddSingleton<TimeProvider>(clock);
        collection.AddMetricsStorage();
        collection.AddDocumentStorage().WithProvider<Invoice>(_ => throw new InvalidOperationException("Metric observation must not resolve an item provider."), name: "one")
            .WithProvider<Invoice>(_ => throw new InvalidOperationException(), name: "alias", isDefault: false)
            .WithProvider<Receipt>(_ => throw new InvalidOperationException(), name: "receipts");
        collection.AddBlobStorage().WithClient("archive", _ => throw new InvalidOperationException());
        using var services = collection.BuildServiceProvider();
        var cache = services.GetRequiredService<StorageUsageSnapshotService>();
        var descriptors = services.GetServices<DocumentStoreClientDescriptor>().ToArray();
        var invoice = DocumentTypeIdentity.For<Invoice>().Value;
        var receipt = DocumentTypeIdentity.For<Receipt>().Value;
        Publish(services, cache, StorageUsageSnapshotServiceTests.Snapshot(clock.GetUtcNow(), invoice, 100) with { Bindings = descriptors.Where(value => value.DocumentType == typeof(Invoice)).Select(value => new StorageUsageClientBinding { ClientId = value.ClientId, DocumentType = invoice }).ToArray() });
        Publish(services, cache, StorageUsageSnapshotServiceTests.Snapshot(clock.GetUtcNow(), receipt, 200) with { PhysicalStoreKey = "second-store", Bindings = descriptors.Where(value => value.DocumentType == typeof(Receipt)).Select(value => new StorageUsageClientBinding { ClientId = value.ClientId, DocumentType = receipt }).ToArray() });
        Publish(services, cache, StorageUsageSnapshotServiceTests.Snapshot(clock.GetUtcNow(), "invoices", 500, StorageUsageFeature.Blobs) with { Bindings = [new() { ClientId = "archive" }] });
        using var publisher = services.GetRequiredService<StorageUsageMetricsPublisher>();
        using var listener = new MeterListener();
        var rows = new List<(string Name, double Value, Dictionary<string, object> Tags)>();
        listener.InstrumentPublished = (instrument, meter) => { if (instrument.Name is "bdk_documentstorage_usage_items" or "bdk_blobstorage_usage_items") meter.EnableMeasurementEvents(instrument); };

        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => rows.Add((instrument.Name, value, tags.ToArray().ToDictionary(tag => tag.Key, tag => tag.Value))));
        listener.Start();
        listener.RecordObservableInstruments();
        rows.Where(row => row.Name == "bdk_documentstorage_usage_items" && Equals(row.Tags["scope_kind"], "feature")).Sum(row => row.Value).ShouldBe(300);
        rows.Where(row => row.Name == "bdk_documentstorage_usage_items" && Equals(row.Tags["scope_kind"], "feature")).Select(row => row.Tags["resource_id"]).Distinct().Count().ShouldBe(2);
        rows.Single(row => row.Name == "bdk_blobstorage_usage_items" && Equals(row.Tags["scope_kind"], "feature")).Value.ShouldBe(500);
        rows.Where(row => Equals(row.Tags["scope_kind"], "document_type")).Select(row => row.Value).Order().ShouldBe([100d, 200d]);
        rows.Count(row => row.Name == "bdk_documentstorage_usage_items" && Equals(row.Tags["scope_kind"], "client")).ShouldBe(3);
    }

    private static void Publish(IServiceProvider services, StorageUsageSnapshotService snapshots, StorageUsageSnapshot snapshot)
    {
        var feature = snapshot.Feature == StorageUsageFeature.Documents ? "documentstorage" : "blobstorage";
        var resource = MetricsStorageIdentity.Hash(feature, snapshot.PhysicalStoreKey);
        var authority = services.GetRequiredService<MetricsResourceCoordinator>().AcquireAsync(resource, feature).GetAwaiter().GetResult();
        authority.ShouldNotBeNull();
        snapshots.Publish(snapshot, authority);
    }

    /// <summary>Defines a fixed registered invoice type for metric cardinality checks.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Invoice</code></example>
    public sealed class Invoice;

    /// <summary>Defines a second registered document type for aggregate metric checks.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Receipt</code></example>
    public sealed class Receipt;
}
