// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.UnitTests.Storage;

using System.Text;
using System.Text.Json;
using BridgingIT.DevKit.Application.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

/// <summary>Preserves typed usage measurements and replaces obsolete backing-store bindings after recovery.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~StorageUsagePersistenceTests</code></example>
public sealed class StorageUsagePersistenceTests
{
    /// <summary>Retained scope values keep their observation time while fresh headers and history preserve their respective authorities.</summary>
    /// <example><code>tests.Capture_UnchangedScope_PreservesValuesTimesAndHistoryAuthority(StorageUsageFeature.Documents);</code></example>
    [Theory]
    [InlineData(StorageUsageFeature.Documents)]
    [InlineData(StorageUsageFeature.Blobs)]
    [InlineData(StorageUsageFeature.Files)]
    public void Capture_UnchangedScope_PreservesValuesTimesAndHistoryAuthority(StorageUsageFeature feature)
    {
        var clock = new FakeTimeProvider();
        using var host = Services(clock);
        var sut = host.GetRequiredService<StorageUsageSnapshotService>();
        var authority = Authority(feature, "store", clock);
        var originalAt = clock.GetUtcNow();
        sut.Publish(Snapshot(feature, originalAt, "store", 10), authority);
        var original = sut.Capture(originalAt).Single(point => point.Kind == MetricsStorageRecordKind.Checkpoint && point.ScopeKind != MetricsStorageScopeKind.Feature);
        clock.Advance(TimeSpan.FromSeconds(1));
        var successor = authority with { Token = Guid.NewGuid(), Fence = 2 };

        sut.Publish(Snapshot(feature, clock.GetUtcNow(), "store", 20) with { Scopes = [] }, successor);
        var pending = sut.Capture(clock.GetUtcNow());
        var retained = pending.Single(point => point.Kind == MetricsStorageRecordKind.Checkpoint && point.ScopeKind != MetricsStorageScopeKind.Feature);

        using var originalPayload = JsonDocument.Parse(original.PayloadJson);
        originalPayload.RootElement.GetProperty("Point").GetProperty("ItemCount").GetProperty("IsStale").GetBoolean().ShouldBeFalse();
        using var retainedPayload = JsonDocument.Parse(retained.PayloadJson);
        var retainedCount = retainedPayload.RootElement.GetProperty("Point").GetProperty("ItemCount");
        retainedCount.GetProperty("Value").GetDouble().ShouldBe(10);
        retainedCount.GetProperty("CapturedAt").GetDateTimeOffset().ShouldBe(originalAt);
        retainedCount.GetProperty("IsStale").GetBoolean().ShouldBeTrue();
        retained.ObservedAtUtc.ShouldBe(originalAt);
        retained.ResourceLeaseToken.ShouldBe(successor.Token);
        retained.ResourceLeaseFence.ShouldBe(2);
        pending.Single(point => point.Kind == MetricsStorageRecordKind.History && point.ScopeKind != MetricsStorageScopeKind.Feature && point.ObservedAtUtc == originalAt)
            .ResourceLeaseToken.ShouldBe(authority.Token);
        clock.Advance(TimeSpan.FromSeconds(1));

        sut.Publish(Snapshot(feature, clock.GetUtcNow(), "store", 25) with { Scopes = [] }, successor);
        var repeated = sut.Capture(clock.GetUtcNow());
        var unchanged = repeated.Single(point => point.Kind == MetricsStorageRecordKind.Checkpoint && point.ScopeKind != MetricsStorageScopeKind.Feature);
        unchanged.PayloadJson.ShouldBe(retained.PayloadJson);
        unchanged.ObservedAtUtc.ShouldBe(originalAt);
        unchanged.ResourceLeaseToken.ShouldBe(successor.Token);
        sut.CompleteCapture(repeated);
        clock.Advance(TimeSpan.FromSeconds(1));

        sut.Publish(Snapshot(feature, clock.GetUtcNow(), "store", 30), successor);
        var changed = sut.Capture(clock.GetUtcNow()).Single(point => point.Kind == MetricsStorageRecordKind.Checkpoint && point.ScopeKind != MetricsStorageScopeKind.Feature);
        using var payload = JsonDocument.Parse(changed.PayloadJson);
        payload.RootElement.GetProperty("Point").GetProperty("ItemCount").GetProperty("Value").GetDouble().ShouldBe(30);
        changed.ObservedAtUtc.ShouldBe(clock.GetUtcNow());
        changed.ResourceLeaseToken.ShouldBe(successor.Token);
    }

    /// <summary>Acknowledged history is excluded before serializing subsequent captures, independently for each physical store.</summary>
    /// <example><code>tests.Capture_NewRevision_ExportsOnlyNewHistory(StorageUsageFeature.Documents);</code></example>
    [Theory]
    [InlineData(StorageUsageFeature.Documents)]
    [InlineData(StorageUsageFeature.Blobs)]
    [InlineData(StorageUsageFeature.Files)]
    public void Capture_NewRevision_ExportsOnlyNewHistory(StorageUsageFeature feature)
    {
        var clock = new FakeTimeProvider();
        using var host = Services(clock);
        var sut = host.GetRequiredService<StorageUsageSnapshotService>();
        var first = Authority(feature, "first", clock);
        var second = Authority(feature, "second", clock);
        sut.Publish(Snapshot(feature, clock.GetUtcNow(), "first", 10), first);
        sut.Publish(Snapshot(feature, clock.GetUtcNow(), "second", 20), second);
        sut.CompleteCapture(sut.Capture(clock.GetUtcNow()));
        clock.Advance(TimeSpan.FromSeconds(30));

        sut.Publish(Snapshot(feature, clock.GetUtcNow(), "first", 30), first);
        var history = sut.Capture(clock.GetUtcNow()).Where(point => point.Kind == MetricsStorageRecordKind.History).ToArray();
        history.Length.ShouldBe(2);
        history.ShouldAllBe(point => point.ObservedAtUtc == clock.GetUtcNow() && point.Owner.ResourceId == first.ResourceId);
        sut.CompleteCapture(sut.Capture(clock.GetUtcNow()));
        sut.Capture(clock.GetUtcNow()).ShouldBeEmpty();
    }

    /// <summary>Historical samples retain the authority captured before collector takeover.</summary>
    /// <example><code>tests.Capture_CollectorChanges_DoesNotUpgradeHistoricalAuthority(StorageUsageFeature.Documents);</code></example>
    [Theory]
    [InlineData(StorageUsageFeature.Documents)]
    [InlineData(StorageUsageFeature.Blobs)]
    [InlineData(StorageUsageFeature.Files)]
    public void Capture_CollectorChanges_DoesNotUpgradeHistoricalAuthority(StorageUsageFeature feature)
    {
        var clock = new FakeTimeProvider();
        using var host = Services(clock);
        var sut = host.GetRequiredService<StorageUsageSnapshotService>();
        var first = Authority(feature, "store", clock);
        sut.Publish(Snapshot(feature, clock.GetUtcNow(), "store", 10), first);
        clock.Advance(TimeSpan.FromSeconds(1));
        var successor = first with { Token = Guid.NewGuid(), Fence = 2 };

        sut.Publish(Snapshot(feature, clock.GetUtcNow(), "store", 20), successor);
        var history = sut.Capture(clock.GetUtcNow()).Where(point => point.Kind == MetricsStorageRecordKind.History && point.ScopeKind == MetricsStorageScopeKind.Feature).OrderBy(point => point.ObservedAtUtc).ToArray();
        history.Length.ShouldBe(2);
        history[0].ResourceLeaseToken.ShouldBe(first.Token); history[0].ResourceLeaseFence.ShouldBe(1);
        history[1].ResourceLeaseToken.ShouldBe(successor.Token); history[1].ResourceLeaseFence.ShouldBe(2);
        history.Select(point => point.Owner.Key).Distinct().ShouldHaveSingleItem();
        sut.Reset(); sut.Capture(clock.GetUtcNow()).ShouldBeEmpty();
    }

    /// <summary>Restores typed values with their original quality, timestamps, history, and physical bindings.</summary>
    /// <example><code>tests.Restore_PreservesTypedHistoryQualityAndFreshBindings(StorageUsageFeature.Documents);</code></example>
    [Theory]
    [InlineData(StorageUsageFeature.Documents)]
    [InlineData(StorageUsageFeature.Blobs)]
    [InlineData(StorageUsageFeature.Files)]
    public void Restore_PreservesTypedHistoryQualityAndFreshBindings(StorageUsageFeature feature)
    {
        var clock = new FakeTimeProvider();
        using var oldHost = Services(clock);
        var old = oldHost.GetRequiredService<StorageUsageSnapshotService>();
        old.Publish(Snapshot(feature, clock.GetUtcNow(), "original", 10), Authority(feature, "original", clock));
        var observations = old.Capture(clock.GetUtcNow());
        old.CompleteCapture(observations);
        old.Capture(clock.GetUtcNow()).ShouldBeEmpty();
        var records = observations.Select((point, index) => new MetricsStorageRecord
        {
            Id = MetricsStorageIdentity.Hash(index.ToString()), Generation = 1, SourceKey = old.SourceKey,
            StreamKey = point.StreamKey, Feature = point.Feature, Kind = point.Kind, MetricName = point.MetricName,
            PhysicalSourceKey = point.PhysicalSourceKey, ScopeKind = point.ScopeKind, ScopeKey = point.ScopeKey,
            WriterRunId = Guid.NewGuid(), CaptureSequence = index, ObservedAt = point.ObservedAtUtc.ToUnixTimeMilliseconds(),
            ExpiresAt = point.ObservedAtUtc.AddDays(7).ToUnixTimeMilliseconds(), PayloadJson = point.PayloadJson, PayloadBytes = Encoding.UTF8.GetByteCount(point.PayloadJson)
        }).ToArray();
        clock.Advance(TimeSpan.FromDays(2));
        using var current = Services(clock);
        var sut = current.GetRequiredService<StorageUsageSnapshotService>();
        sut.Restore(records); sut.Restore(records);
        var snapshot = sut.GetSnapshot(feature, "main");
        snapshot.State.ShouldBe(StorageUsageState.Available);
        (clock.GetUtcNow() - snapshot.LastSuccessfulCapture.Value).ShouldBe(TimeSpan.FromDays(2));
        snapshot.Totals.ItemCount.Value.ShouldBe(10);
        snapshot.Totals.OriginalBytes.Value.ShouldBe(1000);
        snapshot.Totals.StoredBytes.Value.ShouldBe(600);
        snapshot.PhysicalSize.AvailableSubtotal.ShouldBe(6789);
        snapshot.LastSuccessfulCapture.ShouldBe(observations.First().ObservedAtUtc);
        var history = sut.GetHistory(new() { Feature = feature, ClientId = "main" });
        history.ShouldHaveSingleItem();
        history[0].ItemCount.Value.ShouldBe(10);
        history[0].State.ShouldBe(StorageUsageState.Available);
        history[0].RecordedAt.ShouldBe(observations.First().ObservedAtUtc);
        clock.Advance(TimeSpan.FromSeconds(1));
        sut.Publish(Snapshot(feature, clock.GetUtcNow(), "original", 11), Authority(feature, "original", clock));
        var resumedHistory = sut.GetHistory(new() { Feature = feature, ClientId = "main" });
        resumedHistory.Count.ShouldBe(2);
        resumedHistory.Select(point => point.ItemCount.Value).ShouldBe([10L, 11L]);
        clock.Advance(TimeSpan.FromSeconds(1));
        sut.Publish(Snapshot(feature, clock.GetUtcNow(), "replacement", 20), Authority(feature, "replacement", clock));
        sut.GetSnapshot(feature, "main").Totals.ItemCount.Value.ShouldBe(20);
        sut.GetSnapshot(feature).Totals.ItemCount.Value.ShouldBe(20);
        sut.Reset();
        sut.GetSnapshot(feature).Totals.ItemCount.Value.ShouldBeNull();
        sut.GetHistory(new() { Feature = feature }).ShouldBeEmpty();
    }

    private static MetricsResourceAuthority Authority(StorageUsageFeature feature, string store, FakeTimeProvider clock) =>
        new(MetricsStorageIdentity.Hash(feature.ToString(), store), 1, Guid.NewGuid(), 1, clock.GetTimestamp(), TimeSpan.FromSeconds(30), null);

    private static ServiceProvider Services(FakeTimeProvider clock)
    {
        var services = new ServiceCollection(); services.AddSingleton<TimeProvider>(clock);
        services.AddDocumentStorage(); services.AddBlobStorage(); services.AddFileStorage();
        return services.BuildServiceProvider();
    }

    private static StorageUsageSnapshot Snapshot(StorageUsageFeature feature, DateTimeOffset at, string store, long count)
    {
        var scope = feature == StorageUsageFeature.Files ? "uploads" : "invoices";
        StorageUsageObservation Value(long value) => new() { Value = value, CapturedAt = at, Quality = StorageUsageQuality.Estimated };

        var totals = new StorageUsageScopeSnapshot
        {
            Scope = store, ScopeKind = StorageUsageScopeKind.Feature, RecordedAt = at, State = StorageUsageState.Available, SampleCount = 2,
            ItemCount = Value(count), OriginalBytes = Value(count * 100), StoredBytes = Value(count * 60), PayloadBytes = Value(count * 77), DirectoryCount = Value(3)
        };

        return new()
        {
            Feature = feature, PhysicalStoreKey = store, StartedAt = at, CompletedAt = at, LastSuccessfulCapture = at, SampledRecords = 2,
            State = StorageUsageState.Available, Totals = totals,
            Scopes = [totals with { Scope = scope, ScopeKind = feature == StorageUsageFeature.Documents ? StorageUsageScopeKind.DocumentType : feature == StorageUsageFeature.Files ? StorageUsageScopeKind.Location : StorageUsageScopeKind.Container }],
            Bindings = [new() { ClientId = "main", ClientName = "main", DocumentType = feature == StorageUsageFeature.Documents ? scope : null, LocationName = feature == StorageUsageFeature.Files ? scope : null }],
            PhysicalSize = new() { DataBytes = 6789, CapturedAt = at },
            Capabilities = new() { SupportsItemCount = true, SupportsSampling = true, SupportsPhysicalSize = true }
        };
    }
}
