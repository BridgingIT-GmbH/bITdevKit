// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.UnitTests.Storage;

using System.Diagnostics.Metrics;
using Application.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Verifies File Storage estimates, independent observations, aliases, configuration, and bounded export.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~FileStorageUsageTests</code></example>
[Collection(ProcessWideStateTestCollection.Name)]
public sealed class FileStorageUsageTests
{
    /// <summary>Keeps file bytes separate from compression provenance and deduplicates location aliases.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Estimate_Files_UsesIndependentDirectorySampleAndAliasHistory</code></example>
    [Fact]
    public void Estimate_Files_UsesIndependentDirectorySampleAndAliasHistory()
    {
        var clock = new FakeTimeProvider();
        var collection = new ServiceCollection();
        collection.AddSingleton<TimeProvider>(clock);
        collection.AddFileStorage(factory => factory.RegisterProvider("archive", provider => provider.UseInMemory("invoices"))).WithUsageCollection(options => options.MinimumScopeSampleCount(4));
        using var services = collection.BuildServiceProvider();
        var sut = services.GetRequiredService<StorageUsageSnapshotService>();
        var options = services.GetRequiredService<FileStorageOptions>().UsageCollection;
        var capture = Capture(clock.GetUtcNow());
        sut.Publish(StorageUsageEstimator.Estimate(capture, options));

        var total = sut.GetSnapshot(StorageUsageFeature.Files);
        total.Totals.ItemCount.Value.ShouldBe(100);
        total.Totals.DirectoryCount.Value.ShouldBe(20);
        total.Totals.PayloadBytes.Value.ShouldBe(1000);
        total.Totals.OriginalBytes.Value.ShouldBeNull();
        total.Totals.CompressionRatio.ShouldBeNull();
        total.PhysicalSize.DimensionsBytes.ShouldBeNull();
        total.PhysicalSize.DirectoriesBytes.ShouldBe(4096);
        total.PhysicalSize.TotalBytes.ShouldBe(12288);
        sut.GetSnapshot(StorageUsageFeature.Files, "archive").Totals.ItemCount.Value.ShouldBe(50);
        sut.GetSnapshot(StorageUsageFeature.Files, "alias").Totals.ItemCount.Value.ShouldBe(50);
        sut.GetSnapshot(StorageUsageFeature.Files, "archive").Totals.DirectoryCount.Value.ShouldBe(10);
        sut.GetHistory(new() { Feature = StorageUsageFeature.Files, ClientId = "alias" }).ShouldHaveSingleItem().DirectoryCount.Value.ShouldBe(10);
        total.Scopes.Select(scope => scope.ScopeKind).ShouldAllBe(kind => kind == StorageUsageScopeKind.Location);
    }

    /// <summary>Retains old payload and directory observations independently of fresh catalog file counts.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Publish_FilesPartial_RetainsPerFieldTimesAndDirectoryAllocation</code></example>
    [Fact]
    public void Publish_FilesPartial_RetainsPerFieldTimesAndDirectoryAllocation()
    {
        var clock = new FakeTimeProvider();
        var collection = new ServiceCollection();
        collection.AddSingleton<TimeProvider>(clock);
        collection.AddFileStorage();
        using var services = collection.BuildServiceProvider();
        var sut = services.GetRequiredService<StorageUsageSnapshotService>();
        var first = clock.GetUtcNow();
        sut.Publish(StorageUsageEstimator.Estimate(Capture(first), new() { MinimumScopeSampleCount = 4 }));
        clock.Advance(TimeSpan.FromMinutes(5));
        var partial = Capture(clock.GetUtcNow()) with { ItemCount = new() { Value = 120, CapturedAt = clock.GetUtcNow() }, DirectoryCount = new(), Sample = [], DirectorySample = [], SampleComplete = false, DirectorySampleComplete = false, PhysicalSize = new() { UsesDirectoryGroup = true, DataBytes = 16384, DataCapturedAt = clock.GetUtcNow() } };

        sut.Publish(StorageUsageEstimator.Estimate(partial, new()));

        var result = sut.GetSnapshot(StorageUsageFeature.Files);
        result.Totals.ItemCount.Value.ShouldBe(120);
        result.Totals.DirectoryCount.Value.ShouldBe(20);
        result.Totals.DirectoryCount.IsStale.ShouldBeTrue();
        result.Totals.PayloadBytes.CapturedAt.ShouldBe(first);
        result.Totals.PayloadBytes.IsStale.ShouldBeTrue();
        result.PhysicalSize.DirectoriesCapturedAt.ShouldBe(first);
        result.PhysicalSize.DirectoriesIsStale.ShouldBeTrue();
        result.State.ShouldBe(StorageUsageState.Stale);
    }

    /// <summary>Applies appsettings before fluent overrides and leaves ordinary unsupported providers unknown.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Registration_Files_BindsIndependentOptionsWithoutResolvingItems</code></example>
    [Fact]
    public void Registration_Files_BindsIndependentOptionsWithoutResolvingItems()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["FileStorage:UsageCollection:Enabled"] = "false", ["FileStorage:UsageCollection:Interval"] = "00:02:00" }).Build();
        var collection = new ServiceCollection();
        collection.AddFileStorage(factory => factory.RegisterProvider("local", provider => provider.ProviderFactory = _ => throw new InvalidOperationException("Usage must not construct an item provider.")), configuration)
            .WithUsageCollection(usage => usage.Interval(TimeSpan.FromMinutes(3)));
        using var services = collection.BuildServiceProvider();
        services.GetRequiredService<FileStorageOptions>().UsageCollection.Enabled.ShouldBeFalse();
        services.GetRequiredService<FileStorageOptions>().UsageCollection.Interval.ShouldBe(TimeSpan.FromMinutes(3));
        services.GetRequiredService<IStorageUsageSnapshotService>().GetSnapshot(StorageUsageFeature.Files).State.ShouldBe(StorageUsageState.Disabled);
        services.GetServices<IStorageUsageProviderSource>().Single().GetProviders().ShouldBeEmpty();
    }

    /// <summary>Exports only fixed file families and registered provider/location identities, without compression or path tags.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Observe_Files_UsesCachedInventoryAndRegisteredTags</code></example>
    [Fact]
    public async Task Observe_Files_UsesCachedInventoryAndRegisteredTags()
    {
        using var metrics = new MetricsService();
        var clock = new FakeTimeProvider();
        var collection = new ServiceCollection();
        collection.AddSingleton<IMetricsService>(metrics);
        collection.AddSingleton<TimeProvider>(clock);
        collection.AddFileStorage(factory => factory.RegisterProvider("archive", provider => provider.UseInMemory("invoices")));
        collection.AddMetricsStorage();
        using var services = collection.BuildServiceProvider();
        var snapshots = services.GetRequiredService<StorageUsageSnapshotService>();
        var snapshot = StorageUsageEstimator.Estimate(Capture(clock.GetUtcNow()), new() { MinimumScopeSampleCount = 4 });
        var authority = await services.GetRequiredService<MetricsResourceCoordinator>().AcquireAsync(MetricsStorageIdentity.Hash("filestorage", snapshot.PhysicalStoreKey), "filestorage");
        authority.ShouldNotBeNull(); snapshots.Publish(snapshot, authority);
        using var sut = services.GetRequiredService<StorageUsageMetricsPublisher>();
        using var listener = new MeterListener();
        var instruments = new List<string>();
        var rows = new List<(string Name, double Value, KeyValuePair<string, object>[] Tags)>();
        listener.InstrumentPublished = (instrument, meter) => { if (instrument.Name.StartsWith("bdk_filestorage_usage_", StringComparison.Ordinal)) { instruments.Add(instrument.Name); meter.EnableMeasurementEvents(instrument); } };

        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => rows.Add((instrument.Name, value, tags.ToArray())));
        listener.Start();
        listener.RecordObservableInstruments();

        instruments.Count.ShouldBe(7);
        instruments.ShouldNotContain(name => name.Contains("compression", StringComparison.Ordinal));
        rows.Single(row => row.Name == "bdk_filestorage_usage_payload_bytes" && row.Tags.Any(tag => tag.Key == "scope_kind" && Equals(tag.Value, "feature"))).Value.ShouldBe(1000);
        rows.ShouldContain(row => row.Name == "bdk_filestorage_usage_directories");
        rows.SelectMany(row => row.Tags).ShouldNotContain(tag => tag.Key.Contains("path", StringComparison.Ordinal));
        rows.Where(row => row.Name.Contains("physical_", StringComparison.Ordinal)).ShouldAllBe(row => row.Tags.Any(tag => tag.Key == "scope_kind" && Equals(tag.Value, "feature")));
    }

    /// <summary>Keeps independent directory scopes available when the file sample is rejected.</summary>
    /// <example><code>suite.Estimate_RejectedFileSample_RetainsDirectoryOnlyCoverage();</code></example>
    [Fact]
    public void Estimate_RejectedFileSample_RetainsDirectoryOnlyCoverage()
    {
        var capture = Capture(DateTimeOffset.UtcNow) with { SampleComplete = false, Sample = [new() { Scope = "rejected-file-scope", OriginalBytes = 10, StoredBytes = 10 }] };

        var sut = StorageUsageEstimator.Estimate(capture, new() { MinimumScopeSampleCount = 4 });

        sut.Totals.ItemCount.Value.ShouldBe(100);
        sut.Totals.PayloadBytes.Value.ShouldBeNull();
        sut.Totals.DirectoryCount.Value.ShouldBe(20);
        sut.Scopes.Single(scope => scope.Scope == "invoices").DirectoryCount.Value.ShouldBe(10);
        sut.Scopes.Single(scope => scope.Scope == "rejected-file-scope").SampleCount.ShouldBe(0);
        sut.Scopes.Single(scope => scope.Scope == "rejected-file-scope").ItemCount.Value.ShouldBeNull();
        sut.IsPartial.ShouldBeTrue();
    }

    /// <summary>Keeps unknown contributions from other physical stores when selecting a location.</summary>
    /// <example><code>suite.Snapshot_LocationMissingFromAnotherStore_RemainsPartial();</code></example>
    [Fact]
    public void Snapshot_LocationMissingFromAnotherStore_RemainsPartial()
    {
        var collection = new ServiceCollection();
        collection.AddFileStorage();
        using var services = collection.BuildServiceProvider();
        var sut = services.GetRequiredService<StorageUsageSnapshotService>();
        var capture = Capture(DateTimeOffset.UtcNow);
        sut.Publish(StorageUsageEstimator.Estimate(capture, new() { MinimumScopeSampleCount = 4 }));
        sut.Publish(StorageUsageEstimator.Estimate(capture with { Descriptor = capture.Descriptor with { PhysicalStoreKey = "another-store", Bindings = [] }, Sample = [], DirectorySample = [] }, new()));

        var location = sut.GetSnapshot(StorageUsageFeature.Files, scope: "invoices");
        location.Totals.ItemCount.Value.ShouldBeNull();
        location.Totals.DirectoryCount.Value.ShouldBeNull();
        location.AvailableSubtotal.ItemCount.Value.ShouldBe(50);
        sut.GetSnapshot(StorageUsageFeature.Files).Scopes.Single(scope => scope.Scope == "invoices").ItemCount.Value.ShouldBeNull();
        sut.GetSnapshot(StorageUsageFeature.Files, "archive").Totals.ItemCount.Value.ShouldBe(50);
    }

    /// <summary>Removes an old diagnostics adapter when configuration replaces the item provider.</summary>
    /// <example><code>suite.Registration_ReplacedProvider_DropsPreviousUsageAdapter();</code></example>
    [Fact]
    public void Registration_ReplacedProvider_DropsPreviousUsageAdapter()
    {
        var collection = new ServiceCollection();
        collection.AddFileStorage(factory => factory.RegisterProvider("archive", provider =>
        {
            provider.UsageProviderFactory = _ => throw new InvalidOperationException("Replaced diagnostics must not be constructed.");
            provider.UsageLocationName = "old-location";
            provider.UseInMemory("new-location");
        }));
        using var services = collection.BuildServiceProvider();

        services.GetServices<IStorageUsageProviderSource>().Single().GetProviders().ShouldBeEmpty();
        services.GetRequiredService<IStorageUsageSnapshotService>().GetSnapshot(StorageUsageFeature.Files).Bindings.Single().LocationName.ShouldBe("new-location");
    }

    /// <summary>Shares a database gate between a deferred file source and an ordinary document adapter.</summary>
    /// <example><code>await suite.Collect_DeferredFileSource_SharesDocumentDatabaseGate();</code></example>
    [Fact]
    public async Task Collect_DeferredFileSource_SharesDocumentDatabaseGate()
    {
        var collection = new ServiceCollection();
        collection.AddDocumentStorage();
        collection.AddFileStorage();
        using var services = collection.BuildServiceProvider();
        var documents = Substitute.For<IStorageUsageProvider>();
        var files = Substitute.For<IStorageUsageProvider>();
        var source = Substitute.For<IStorageUsageProviderSource>();
        source.GetProviders().Returns(new[] { files });
        var descriptor = new StorageUsageProviderDescriptor { Feature = StorageUsageFeature.Documents, DatabaseKey = "shared-database", PhysicalStoreKey = "documents", Capabilities = new() { SupportsItemCount = true } };

        documents.DescribeAsync(Arg.Any<CancellationToken>()).Returns(Result<StorageUsageProviderDescriptor>.Success(descriptor));
        files.DescribeAsync(Arg.Any<CancellationToken>()).Returns(Result<StorageUsageProviderDescriptor>.Success(descriptor with { Feature = StorageUsageFeature.Files, PhysicalStoreKey = "files" }));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        documents.CaptureAsync(Arg.Any<StorageUsageCollectionOptions>(), Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            entered.TrySetResult();
            await release.Task;
            return Result<StorageUsageCapture>.Success(new() { Descriptor = descriptor });
        });
        var snapshots = services.GetRequiredService<StorageUsageSnapshotService>();
        var sut = new StorageUsageCollectionCoordinator([documents], snapshots, TimeProvider.System, NullLogger<StorageUsageCollectionCoordinator>.Instance, services.GetRequiredService<StorageUsageMetricsPublisher>(), [source]);
        var running = sut.CollectAsync(StorageUsageFeature.Documents, new());
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await sut.CollectAsync(StorageUsageFeature.Files, new());
            await files.DidNotReceive().CaptureAsync(Arg.Any<StorageUsageCollectionOptions>(), Arg.Any<CancellationToken>());
            snapshots.GetSnapshot(StorageUsageFeature.Files).ReasonCode.ShouldBe("database-busy");
        }
        finally
        {
            release.TrySetResult();
            await running;
        }
    }

    /// <summary>Recognizes an independent successful directory allocation even when inventory estimates are unknown.</summary>
    /// <example><code>suite.Estimate_DirectoryAllocationOnly_RecordsSuccessfulObservation();</code></example>
    [Fact]
    public void Estimate_DirectoryAllocationOnly_RecordsSuccessfulObservation()
    {
        var now = DateTimeOffset.UtcNow;
        var capture = Capture(now) with
        {
            ItemCount = new(), DirectoryCount = new(), Sample = [], DirectorySample = [], SampleComplete = false, DirectorySampleComplete = false,
            PhysicalSize = new() { UsesDirectoryGroup = true, DirectoriesBytes = 4096, DirectoriesCapturedAt = now }, State = StorageUsageState.Partial
        };

        var sut = StorageUsageEstimator.Estimate(capture, new());

        sut.LastSuccessfulCapture.ShouldBe(now);
        sut.Totals.ItemCount.Value.ShouldBeNull();
        sut.Totals.DirectoryCount.Value.ShouldBeNull();
        sut.PhysicalSize.DirectoriesBytes.ShouldBe(4096);
        sut.PhysicalSize.DataBytes.ShouldBeNull();
        sut.IsPartial.ShouldBeTrue();
    }

    private static StorageUsageCapture Capture(DateTimeOffset now) => new()
    {
        Descriptor = new() { Feature = StorageUsageFeature.Files, PhysicalStoreKey = "files", DatabaseKey = "database", Capabilities = new() { SupportsItemCount = true, SupportsPhysicalSize = true, SupportsSampling = true }, Bindings = [new() { ClientId = "archive", ClientName = "archive", LocationName = "invoices" }, new() { ClientId = "alias", ClientName = "alias", LocationName = "invoices" }] },
        StartedAt = now, CompletedAt = now,
        ItemCount = new() { Value = 100, CapturedAt = now, Quality = StorageUsageQuality.Estimated }, DirectoryCount = new() { Value = 20, CapturedAt = now, Quality = StorageUsageQuality.Estimated },
        Sample = Enumerable.Range(0, 8).Select(index => new StorageUsageSample { Scope = index < 4 ? "invoices" : "unregistered", OriginalBytes = 10, StoredBytes = 10 }).ToArray(), SampleComplete = true,
        DirectorySample = Enumerable.Range(0, 8).Select(index => new StorageUsageSample { Scope = index < 4 ? "invoices" : "unregistered" }).ToArray(), DirectorySampleComplete = true,
        PhysicalSize = new() { UsesDirectoryGroup = true, DataBytes = 8192, DirectoriesBytes = 4096, DataCapturedAt = now, DirectoriesCapturedAt = now }, State = StorageUsageState.Available
    };
}
