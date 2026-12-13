// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.UnitTests.Storage;

using System.Text.Json;
using Application.Storage;
using BridgingIT.DevKit.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

/// <summary>Verifies immutable publication, stale values, aggregation, and bounded history.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~StorageUsageSnapshotServiceTests</code></example>
public sealed class StorageUsageSnapshotServiceTests
{
    /// <summary>Excludes unrelated document stores from a registered type's history.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GetHistory_DistinctDocumentStores_FiltersTypeSources</code></example>
    [Fact]
    public void GetHistory_DistinctDocumentStores_FiltersTypeSources()
    {
        var clock = new FakeTimeProvider();
        using var services = new ServiceCollection().AddSingleton<TimeProvider>(clock).AddDocumentStorage().Services.BuildServiceProvider();
        var sut = services.GetRequiredService<StorageUsageSnapshotService>();
        sut.Publish(Snapshot(clock.GetUtcNow(), "invoice", 100) with { PhysicalStoreKey = "invoices", Bindings = [new() { ClientId = "invoices", DocumentType = "invoice" }] });
        sut.Publish(Snapshot(clock.GetUtcNow(), "receipt", 200) with { PhysicalStoreKey = "receipts", Bindings = [new() { ClientId = "receipts", DocumentType = "receipt" }] });

        var history = sut.GetHistory(new() { Feature = StorageUsageFeature.Documents, Scope = "invoice" });

        history.ShouldHaveSingleItem().ItemCount.Value.ShouldBe(100);
        history[0].OriginalBytes.Value.ShouldBe(10000);
        history[0].ScopeKind.ShouldBe(StorageUsageScopeKind.DocumentType);
    }

    /// <summary>Verifies publish failed attempt retains value times and marks stale.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Publish_FailedAttempt_RetainsValueTimesAndMarksStale</code></example>
    [Fact]
    public void Publish_FailedAttempt_RetainsValueTimesAndMarksStale()
    {
        var clock = new FakeTimeProvider();
        using var services = new ServiceCollection().AddSingleton<TimeProvider>(clock).AddDocumentStorage().Services.BuildServiceProvider();
        var sut = services.GetRequiredService<StorageUsageSnapshotService>();
        var first = Snapshot(clock.GetUtcNow(), "a", 100);
        sut.Publish(first);
        clock.Advance(TimeSpan.FromMinutes(5));
        sut.Publish(first with { CompletedAt = clock.GetUtcNow(), Totals = new(), Scopes = [], PhysicalSize = new(), State = StorageUsageState.Failed, LastSuccessfulCapture = null });
        var result = sut.GetSnapshot(StorageUsageFeature.Documents);
        result.Totals.ItemCount.Value.ShouldBe(100);
        result.Totals.ItemCount.CapturedAt.ShouldBe(first.CompletedAt);
        result.Totals.ItemCount.IsStale.ShouldBeTrue();
        result.PhysicalSize.IsStale.ShouldBeTrue();
        result.State.ShouldBe(StorageUsageState.Stale);
        result.LastSuccessfulCapture.ShouldBe(first.CompletedAt);
    }

    /// <summary>Verifies publish scope churn evicts least observed and preserves totals.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Publish_ScopeChurn_EvictsLeastObservedAndPreservesTotals</code></example>
    [Fact]
    public void Publish_ScopeChurn_EvictsLeastObservedAndPreservesTotals()
    {
        var clock = new FakeTimeProvider();
        var collection = new ServiceCollection();
        collection.AddSingleton<TimeProvider>(clock);
        collection.AddDocumentStorage(options => { options.UsageCollection.MaxScopesPerFeature = 2; options.UsageCollection.MaxSamplesPerScope = 2; });
        using var services = collection.BuildServiceProvider();
        var sut = services.GetRequiredService<StorageUsageSnapshotService>();
        for (var index = 0; index < 5; index++)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            sut.Publish(Snapshot(clock.GetUtcNow(), index.ToString(), 100));
        }

        var view = sut.GetSnapshot(StorageUsageFeature.Documents);
        view.Scopes.Count.ShouldBe(2);
        view.Scopes.Select(value => value.Scope).ShouldBe(["3", "4"]);
        view.Totals.ItemCount.Value.ShouldBe(100);
        view.IsPartial.ShouldBeTrue();
        sut.GetHistory(new() { Feature = StorageUsageFeature.Documents }).Count.ShouldBe(2);
        sut.GetHistory(new() { Feature = StorageUsageFeature.Documents, Scope = "0" }).ShouldBeEmpty();
        clock.Advance(TimeSpan.FromDays(2));
        sut.GetHistory(new() { Feature = StorageUsageFeature.Documents }).ShouldBeEmpty();
    }

    /// <summary>Verifies publish aliases share one physical source and history.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Publish_Aliases_ShareOnePhysicalSourceAndHistory</code></example>
    [Fact]
    public void Publish_Aliases_ShareOnePhysicalSourceAndHistory()
    {
        var clock = new FakeTimeProvider();
        using var services = new ServiceCollection().AddSingleton<TimeProvider>(clock).AddDocumentStorage().Services.BuildServiceProvider();
        var sut = services.GetRequiredService<StorageUsageSnapshotService>();
        var snapshot = Snapshot(clock.GetUtcNow(), "invoice", 100) with { Bindings = [new() { ClientId = "one", DocumentType = "invoice" }, new() { ClientId = "two", DocumentType = "invoice" }] };
        sut.Publish(snapshot);
        sut.GetSnapshot(StorageUsageFeature.Documents).Totals.ItemCount.Value.ShouldBe(100);
        sut.GetSnapshot(StorageUsageFeature.Documents, "one").Totals.ItemCount.Value.ShouldBe(100);
        sut.GetSnapshot(StorageUsageFeature.Documents, "two").Totals.ItemCount.Value.ShouldBe(100);
        sut.GetHistory(new() { Feature = StorageUsageFeature.Documents, ClientId = "one" }).Count.ShouldBe(1);
        sut.GetHistory(new() { Feature = StorageUsageFeature.Documents, ClientId = "two" }).Count.ShouldBe(1);
    }

    /// <summary>Preserves the requested aggregation kind in cached history views.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GetHistory_Selectors_PreserveScopeKinds</code></example>
    [Theory]
    [InlineData(StorageUsageFeature.Documents, null, "invoice", StorageUsageScopeKind.DocumentType)]
    [InlineData(StorageUsageFeature.Blobs, null, "invoice", StorageUsageScopeKind.Container)]
    [InlineData(StorageUsageFeature.Documents, "one", null, StorageUsageScopeKind.Client)]
    [InlineData(StorageUsageFeature.Blobs, "one", null, StorageUsageScopeKind.Client)]
    public void GetHistory_Selectors_PreserveScopeKinds(StorageUsageFeature feature, string client, string scope, StorageUsageScopeKind expected)
    {
        var clock = new FakeTimeProvider();
        var collection = new ServiceCollection();
        collection.AddSingleton<TimeProvider>(clock);
        collection.AddDocumentStorage();
        collection.AddBlobStorage();
        using var services = collection.BuildServiceProvider();
        var sut = services.GetRequiredService<StorageUsageSnapshotService>();
        sut.Publish(Snapshot(clock.GetUtcNow(), "invoice", 100, feature) with { Bindings = [new() { ClientId = "one", DocumentType = feature == StorageUsageFeature.Documents ? "invoice" : null }] });

        var history = sut.GetHistory(new() { Feature = feature, ClientId = client, Scope = scope });

        history.ShouldHaveSingleItem().ScopeKind.ShouldBe(expected);
        history[0].Scope.ShouldBe(scope ?? client);
    }

    /// <summary>Verifies publish partial physical and missing source preserves independent fields and subtotals.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Publish_PartialPhysicalAndMissingSource_PreservesIndependentFieldsAndSubtotals</code></example>
    [Fact]
    public void Publish_PartialPhysicalAndMissingSource_PreservesIndependentFieldsAndSubtotals()
    {
        var clock = new FakeTimeProvider();
        using var services = new ServiceCollection().AddSingleton<TimeProvider>(clock).AddDocumentStorage().Services.BuildServiceProvider();
        var sut = services.GetRequiredService<StorageUsageSnapshotService>();
        var first = Snapshot(clock.GetUtcNow(), "invoice", 100);
        sut.Publish(first);
        clock.Advance(TimeSpan.FromMinutes(5));
        sut.Publish(first with { CompletedAt = clock.GetUtcNow(), PhysicalSize = new() { DataBytes = 16384, CapturedAt = clock.GetUtcNow() } });
        var physical = sut.GetSnapshot(StorageUsageFeature.Documents).PhysicalSize;
        physical.DataBytes.ShouldBe(16384);
        physical.DimensionsBytes.ShouldBe(4096);
        physical.DataCapturedAt.ShouldBe(clock.GetUtcNow());
        physical.DimensionsCapturedAt.ShouldBe(first.CompletedAt);
        physical.DimensionsIsStale.ShouldBeTrue();
        sut.Publish(new() { Feature = StorageUsageFeature.Documents, PhysicalStoreKey = "missing-store", State = StorageUsageState.Failed });
        var result = sut.GetSnapshot(StorageUsageFeature.Documents);
        result.Totals.ItemCount.Value.ShouldBeNull();
        result.AvailableSubtotal.ItemCount.Value.ShouldBe(100);
        result.PhysicalSize.TotalBytes.ShouldBeNull();
        result.PhysicalSize.AvailableSubtotal.ShouldBe(20480);
        result.IsPartial.ShouldBeTrue();
    }

    /// <summary>Projects a retained interval beyond the legacy chart tail and keeps identically named document types separate.</summary>
    /// <example><code>suite.HistoryWindow_ProjectsAllScopedObservations(StorageUsageFeature.Documents);</code></example>
    [Theory]
    [InlineData(StorageUsageFeature.Blobs)]
    [InlineData(StorageUsageFeature.Documents)]
    [InlineData(StorageUsageFeature.Files)]
    public void HistoryWindow_ProjectsAllScopedObservations(StorageUsageFeature feature)
    {
        var clock = new FakeTimeProvider();
        using var services = new ServiceCollection().AddSingleton<TimeProvider>(clock).AddDocumentStorage().Services.BuildServiceProvider();
        var sut = services.GetRequiredService<StorageUsageSnapshotService>();
        var now = clock.GetUtcNow();
        var scope = feature == StorageUsageFeature.Documents ? "Sales.Invoice, Sales" : "invoices";
        var sample = Snapshot(now, scope, 1, feature);
        var point = sample.Scopes.Single();
        sut.Publish(sample with
        {
            Scopes = feature == StorageUsageFeature.Documents ? [point, point with { Scope = "Billing.Invoice, Billing" }] : [point]
        });

        var history = Enumerable.Range(0, 513).Select(index =>
        {
            var time = now.AddSeconds(index);
            var payload = new { Feature = feature, Store = "store", Scope = scope, Point = Snapshot(time, scope, index + 1, feature).Scopes.Single() };
            return new MetricsStorageRecord
            {
                Kind = MetricsStorageRecordKind.History, StreamKey = MetricsStorageIdentity.Hash("store", scope),
                ObservedAt = time.ToUnixTimeMilliseconds(), PayloadJson = JsonSerializer.Serialize(payload)
            };
        }).ToArray();
        MetricsStorageRecord Header(string label)
        {
            var payload = new { Feature = feature, Store = "store", Scope = label, Point = point with { Scope = label } };
            return new()
            {
                SourceKey = "storage_usage", Kind = MetricsStorageRecordKind.Checkpoint, MetricName = "usage_scope",
                Feature = feature switch { StorageUsageFeature.Documents => "documentstorage", StorageUsageFeature.Blobs => "blobstorage", _ => "filestorage" },
                PhysicalSourceKey = MetricsStorageIdentity.Hash("store"), ScopeKey = MetricsStorageIdentity.Hash(label),
                StreamKey = MetricsStorageIdentity.Hash("store", label), ObservedAt = now.ToUnixTimeMilliseconds(), PayloadJson = JsonSerializer.Serialize(payload)
            };
        }

        var selector = new StorageUsageSnapshotService.HistorySelector(feature, null, scope, clock, services);
        selector.ResolveHistoryStreams([Header(scope), Header("Billing.Invoice, Billing")]).Single().ShouldBe(history[0].StreamKey);
        var request = new MetricsStorageReadResult(1, now, [], history, true, true, false, "ready", null)
        {
            Window = new(now.ToUnixTimeMilliseconds(), now.AddSeconds(513).ToUnixTimeMilliseconds())
        };
        var fields = sut.ProjectWindow(request, feature, null, scope, out _);
        fields["itemCount"].Length.ShouldBe(513);
        fields["itemCount"][0][1].ShouldBe(1);
        fields["itemCount"][^1][1].ShouldBe(513);
    }

    /// <summary>Combines only complete physical stores, preserving the original size as the ratio denominator.</summary>
    /// <example><code>suite.HistoryWindow_WeightsStoresAndPreservesMissingSamples();</code></example>
    [Fact]
    public void HistoryWindow_WeightsStoresAndPreservesMissingSamples()
    {
        var clock = new FakeTimeProvider();
        using var services = new ServiceCollection().AddSingleton<TimeProvider>(clock).AddDocumentStorage().Services.BuildServiceProvider();
        var sut = services.GetRequiredService<StorageUsageSnapshotService>();
        var now = clock.GetUtcNow();
        var start = now.ToUnixTimeMilliseconds();
        const string scope = "Orders.Invoice, Sales";
        var first = Snapshot(now, scope, 1) with
        {
            PhysicalStoreKey = "sales", Bindings = [new() { ClientId = "sales", DocumentType = scope }, new() { ClientId = "alias", DocumentType = scope }]
        };
        var second = Snapshot(now, scope, 3) with { PhysicalStoreKey = "archive", Bindings = [new() { ClientId = "archive", DocumentType = scope }] };
        sut.Publish(first);
        sut.Publish(second);

        MetricsStorageRecord Row(string store, int minutes, double count, double stored)
        {
            var at = now.AddMinutes(minutes);
            var point = Snapshot(at, scope, count).Scopes.Single();
            var payload = new { Feature = StorageUsageFeature.Documents, Store = store, Scope = scope,
                Point = point with { StoredBytes = point.StoredBytes with { Value = stored } } };
            return new MetricsStorageRecord
            {
                Kind = MetricsStorageRecordKind.History, StreamKey = MetricsStorageIdentity.Hash(store),
                ObservedAt = at.ToUnixTimeMilliseconds(), PayloadJson = JsonSerializer.Serialize(payload)
            };
        }

        var request = new MetricsStorageReadResult(1, now, [],
            [Row("sales", 0, 1, 25), Row("archive", 0, 3, 150), Row("sales", 1, 0, 0), Row("archive", 1, 0, 0), Row("sales", 2, 1, 25)],
            true, true, false, "ready", null) { Window = new(start, start + 180000) };
        var fields = sut.ProjectWindow(request, StorageUsageFeature.Documents, null, scope, out var partial);
        partial.ShouldBeTrue();
        fields["itemCount"].Select(p => p[1]).Where(p => p.HasValue).ShouldBe(new double?[] { 4, 0 });
        fields["compressionRatio"][0][1].ShouldBe(175d / 400);
        fields["compressionRatio"].Skip(1).All(p => p[1] == null).ShouldBeTrue();
    }

    /// <summary>Creates a deterministic physical-store observation for aggregation checks.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Snapshot</code></example>
    public static StorageUsageSnapshot Snapshot(DateTimeOffset now, string scope, double count, StorageUsageFeature feature = StorageUsageFeature.Documents)
    {
        var point = new StorageUsageScopeSnapshot { Scope = scope, ItemCount = new() { Value = count, CapturedAt = now, Quality = StorageUsageQuality.Estimated }, OriginalBytes = new() { Value = count * 100, CapturedAt = now, Quality = StorageUsageQuality.Estimated }, StoredBytes = new() { Value = count * 25, CapturedAt = now, Quality = StorageUsageQuality.Estimated }, SampleCount = 8, State = StorageUsageState.Available };
        return new() { Feature = feature, PhysicalStoreKey = "store", DatabaseKey = "database", StartedAt = now, CompletedAt = now, LastSuccessfulCapture = now, Totals = point with { ScopeKind = StorageUsageScopeKind.Feature }, Scopes = [point], SampledRecords = 8, PhysicalSize = new() { DataBytes = 8192, DimensionsBytes = 4096, CapturedAt = now }, State = StorageUsageState.Available, Capabilities = new() { SupportsItemCount = true, SupportsSampling = true, SupportsPhysicalSize = true } };
    }
}
