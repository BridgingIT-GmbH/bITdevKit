// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web;

using BridgingIT.DevKit.Application.Storage;
using BridgingIT.DevKit.Common;
using System.Text.Json;

/// <summary>Supplies fictional usage observations without persistence for rendering and browser verification.</summary>
/// <example><code>var snapshot = StorageUsageDashboardFixture.Snapshot(StorageUsageFeature.Blobs, "stale");</code></example>
public static class StorageUsageDashboardFixture
{
    /// <summary>Builds a durable read result for the real typed projection without invoking the collector cache.</summary>
    /// <example><code>queries.ReadAsync(query).Returns(Result.Success(StorageUsageDashboardFixture.Durable(snapshot, history)));</code></example>
    public static MetricsStorageReadResult Durable(StorageUsageSnapshot snapshot, IReadOnlyList<StorageUsageScopeSnapshot> history = null)
    {
        var store = snapshot.PhysicalStoreKey ?? "fixture_store";
        snapshot = snapshot with { PhysicalStoreKey = store };

        var feature = snapshot.Feature == StorageUsageFeature.Documents ? "documentstorage" : snapshot.Feature == StorageUsageFeature.Blobs ? "blobstorage" : "filestorage";
        var resource = MetricsStorageIdentity.Hash(feature, store);
        var checkpoints = new List<MetricsStorageRecord>(); var points = new List<MetricsStorageRecord>();
        MetricsStorageRecord Record(string stream, string metric, DateTimeOffset at, object payload, MetricsStorageRecordKind kind) => new()
        {
            Id = MetricsStorageIdentity.Hash(stream, at.ToString("O")), Generation = 1, SourceKey = "storage_usage", StreamKey = MetricsStorageIdentity.Hash(stream), Feature = feature,
            MetricName = metric, Kind = kind, ObservedAt = at.ToUnixTimeMilliseconds(), ExpiresAt = at.AddDays(7).ToUnixTimeMilliseconds(),
            OwnershipKind = MetricsOwnershipKind.SharedResource, OwnerKey = MetricsOwner.ForResource(resource).Key, ResourceId = resource, PayloadJson = JsonSerializer.Serialize(payload)
        };

        checkpoints.Add(Record("metadata", "usage_source", snapshot.CompletedAt, snapshot with { Scopes = [], Sources = [] }, MetricsStorageRecordKind.Checkpoint));
        foreach (var scope in snapshot.Scopes.Prepend(snapshot.Totals))
        {
            var name = ReferenceEquals(scope, snapshot.Totals) ? "" : scope.Scope;
            checkpoints.Add(Record(name, "usage_scope", snapshot.CompletedAt, new { Feature = snapshot.Feature, Store = store, Scope = name, Point = scope }, MetricsStorageRecordKind.Checkpoint));
        }

        foreach (var point in history ?? []) points.Add(Record("history", "usage_scope", point.RecordedAt, new { Feature = snapshot.Feature, Store = store, Scope = "", Point = point }, MetricsStorageRecordKind.History));
        return new(1, DateTimeOffset.UtcNow, checkpoints, points, true, true, false, "ready", new Dictionary<string, string>());
    }

    /// <summary>Creates explicit lifecycle and measurement states, including long labels.</summary>
    /// <example><code>var snapshot = StorageUsageDashboardFixture.Snapshot(StorageUsageFeature.Documents, "populated");</code></example>
    public static StorageUsageSnapshot Snapshot(StorageUsageFeature feature, string state, string clientId = null, string scope = null)
    {
        var known = state is "populated" or "stale" or "partial" or "long";
        var captured = DateTimeOffset.UtcNow.AddMinutes(state == "stale" ? -30 : -1);
        var availability = state switch { "stale" => StorageUsageState.Stale, "partial" => StorageUsageState.Partial, "unsupported" => StorageUsageState.Unsupported, "disabled" => StorageUsageState.Disabled, "empty" => StorageUsageState.Pending, _ => StorageUsageState.Available };

        StorageUsageObservation Value(double value) => known ? new() { Value = value, CapturedAt = captured, Quality = StorageUsageQuality.Estimated, IsStale = state == "stale" } : new();
        var label = state == "long" ? new string('a', 256) : feature != StorageUsageFeature.Documents ? "invoices" : "Archive.Invoice";
        var point = new StorageUsageScopeSnapshot { Scope = scope ?? label, ScopeKind = feature == StorageUsageFeature.Files ? StorageUsageScopeKind.Location : feature == StorageUsageFeature.Blobs ? StorageUsageScopeKind.Container : StorageUsageScopeKind.DocumentType, ItemCount = Value(1_000_000), OriginalBytes = feature == StorageUsageFeature.Files ? new() : Value(512_000_000), StoredBytes = feature == StorageUsageFeature.Files ? new() : Value(128_000_000), DirectoryCount = feature == StorageUsageFeature.Files ? Value(12000) : new(), PayloadBytes = feature == StorageUsageFeature.Files ? Value(128_000_000) : new(), SampleCount = known ? 64 : 0, State = availability };

        return new() { Feature = feature, CompletedAt = DateTimeOffset.UtcNow, LastSuccessfulCapture = known ? captured : null, Totals = point with { ScopeKind = StorageUsageScopeKind.Feature }, AvailableSubtotal = point, PhysicalSize = new() { DataBytes = known ? 256_000_000 : null, UsesDirectoryGroup = feature == StorageUsageFeature.Files, DirectoriesBytes = feature == StorageUsageFeature.Files && known ? 8_000_000 : null, DimensionsBytes = feature != StorageUsageFeature.Files && known ? 8_000_000 : null, CapturedAt = known ? captured : null, IsStale = state == "stale" }, Scopes = known ? [point] : [], Bindings = [new() { ClientId = "archive", ClientName = "Archive", LocationName = feature == StorageUsageFeature.Files ? label : null, DocumentType = feature == StorageUsageFeature.Documents ? label : null }, new() { ClientId = "archive-alias", ClientName = "Archive alias", LocationName = feature == StorageUsageFeature.Files ? label : null, DocumentType = feature == StorageUsageFeature.Documents ? label : null }], IsPartial = state == "partial", State = availability, Capabilities = state == "unsupported" ? StorageUsageCapabilities.Unsupported : new() { SupportsItemCount = true, SupportsPhysicalSize = true, SupportsSampling = true } };
    }

    /// <summary>Creates bounded history with fractional estimates for chart rendering.</summary>
    /// <example><code>var history = StorageUsageDashboardFixture.History(StorageUsageFeature.Blobs, "populated");</code></example>
    public static IReadOnlyList<StorageUsageScopeSnapshot> History(StorageUsageFeature feature, string state)
    {
        var current = Snapshot(feature, state);
        if (!current.Totals.ItemCount.Value.HasValue) return [];
        return Enumerable.Range(0, 24).Select(index => current.Totals with { RecordedAt = DateTimeOffset.UtcNow.AddHours(index - 24), DirectoryCount = current.Totals.DirectoryCount with { Value = feature == StorageUsageFeature.Files ? 1000 + index * 400 : null }, PayloadBytes = current.Totals.PayloadBytes with { Value = feature == StorageUsageFeature.Files ? 12800000 + index * 5000000 : null }, ItemCount = current.Totals.ItemCount with { Value = 100000 + index * 40000, CapturedAt = DateTimeOffset.UtcNow.AddHours(index - 24) }, OriginalBytes = current.Totals.OriginalBytes with { Value = 51200000 + index * 20000000, CapturedAt = DateTimeOffset.UtcNow.AddHours(index - 24) }, StoredBytes = current.Totals.StoredBytes with { Value = 12800000 + index * 5000000, CapturedAt = DateTimeOffset.UtcNow.AddHours(index - 24) } }).ToArray();
    }
}
