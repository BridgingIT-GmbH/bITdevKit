// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Metrics;

using System.Diagnostics.Metrics;
using System.Text;
using System.Text.Json;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation.Web;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using BridgingIT.DevKit.Presentation.Web.Storage;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Verifies durable state merges in the actual native collectors.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~MetricsStorageRestartTests</code></example>
[Collection(ProcessWideStateTestCollection.Name)]
public sealed class MetricsStorageRestartTests
{
    /// <summary>Preserves counter and weighted histogram state while active work stays current.</summary>
    /// <example><code>await tests.App_QueriesPriorRunsWithoutHydratingCurrentCounters();</code></example>
    [Fact]
    public async Task App_QueriesPriorRunsWithoutHydratingCurrentCounters()
    {
        var store = new InMemoryMetricsStorageProvider(new());
        using var meter = new Meter(BridgingIT.DevKit.Common.Metrics.MeterName);
        var name = "bdk_documentstorage_persistence_" + Guid.NewGuid().ToString("N");
        var counter = meter.CreateCounter<long>(name);
        var duration = meter.CreateHistogram<double>(name + "_duration", "s");
        var active = meter.CreateUpDownCounter<long>(name + "_current");
        await using (var old = Host(store))
        {
            old.GetRequiredService<IMetricsSnapshotService>();
            counter.Add(7); duration.Record(1); active.Add(4);
            var coordinator = old.GetRequiredService<MetricsStorageCoordinator>();
            await coordinator.CaptureAsync(); await coordinator.FlushAsync();
        }

        await using var current = Host(store);
        var snapshots = current.GetRequiredService<IMetricsSnapshotService>();
        counter.Add(3); duration.Record(3); active.Add(1);
        var sut = current.GetRequiredService<MetricsStorageCoordinator>();
        await sut.CaptureAsync(); await sut.FlushAsync();
        snapshots.GetSnapshot().Features["documentstorage"].Counters[name].ShouldBe(3);
        var query = await current.GetRequiredService<MetricsDashboardQueryService>().ReadAsync(new(sut.Node.NodeId));
        query.IsSuccess.ShouldBeTrue();
        var feature = query.Value.App.Features["documentstorage"];
        feature.Counters[name].ShouldBe(10);
        feature.Durations[name + "_duration"].Count.ShouldBe(2);
        feature.Durations[name + "_duration"].Sum.ShouldBe(4000);
        feature.Durations[name + "_duration"].Average.ShouldBe(2000);
        feature.Current.Where(pair => pair.Key.StartsWith(name + "_current", StringComparison.Ordinal)).Select(pair => pair.Value).Order().ShouldBe([1d, 4d]);
        active.Add(-1);
        snapshots.GetSnapshot().Features["documentstorage"].Current[name + "_current"].ShouldBe(0);
    }

    /// <summary>Merges HTTP and route checkpoints without restoring obsolete active requests.</summary>
    /// <example><code>await tests.Http_QueriesPriorRunsWithoutPhantomRequests();</code></example>
    [Fact]
    public async Task Http_QueriesPriorRunsWithoutPhantomRequests()
    {
        var store = new InMemoryMetricsStorageProvider(new());
        await using (var old = Host(store))
        {
            var tracker = old.GetRequiredService<AspNetMetricsTracker>();
            var receipt = tracker.BeginRequest(); tracker.CompleteRequest("GET", "/invoices/{id}", 200, 15, DateTimeOffset.UtcNow, receipt);
            tracker.BeginRequest();
            var coordinator = old.GetRequiredService<MetricsStorageCoordinator>();
            await coordinator.CaptureAsync(); await coordinator.FlushAsync();
        }

        await using var current = Host(store);
        var active = current.GetRequiredService<AspNetMetricsTracker>(); var currentReceipt = active.BeginRequest();
        var sut = current.GetRequiredService<MetricsStorageCoordinator>();
        await sut.CaptureAsync(); await sut.FlushAsync();
        var snapshots = current.GetRequiredService<IAspNetMetricsSnapshotService>();
        snapshots.GetSnapshot().TotalRequests.ShouldBe(1);
        var queries = current.GetRequiredService<MetricsDashboardQueryService>();
        var combined = (await queries.ReadAsync(new(sut.Node.NodeId))).Value;
        combined.Http.TotalRequests.ShouldBe(3); combined.Http.TotalLatencyMs.ShouldBe(15);
        combined.Requests.Count.ShouldBe(2); combined.Routes.Routes.Single().RequestCount.ShouldBe(1);
        snapshots.GetSnapshot().ActiveRequests.ShouldBe(1);
        snapshots.GetSnapshot().TotalLatencyMs.ShouldBe(0);
        snapshots.GetRouteSnapshot().Routes.ShouldBeEmpty();
        active.CompleteRequest("GET", "/invoices/{id}", 201, 25, DateTimeOffset.UtcNow, currentReceipt);
        snapshots.GetSnapshot().ActiveRequests.ShouldBe(0);
        snapshots.GetSnapshot().AverageLatencyMs.ShouldBe(25);
        await sut.CaptureAsync(); await sut.FlushAsync(); current.GetRequiredService<IMetricsStorageQueryService>().Invalidate();
        combined = (await queries.ReadAsync(new(sut.Node.NodeId))).Value;
        combined.Http.AverageLatencyMs.ShouldBe(20); combined.Routes.Routes.Single().TotalLatencyMs.ShouldBe(40);
    }

    /// <summary>Restores an old completed rate without replaying it as a new counter event.</summary>
    /// <example><code>tests.Workload_RestoresOldPointsAndRendersDowntimeGap("jobs");</code></example>
    [Theory]
    [InlineData("jobs")]
    [InlineData("messaging")]
    [InlineData("queueing")]
    [InlineData("orchestrations")]
    public void Workload_RestoresOldPointsAndRendersDowntimeGap(string feature)
    {
        var clock = new Clock();
        using var meter = new Meter(BridgingIT.DevKit.Common.Metrics.MeterName);
        var name = "bdk_" + feature + "_storage_restart_" + Guid.NewGuid().ToString("N");
        var series = new[] { new DashboardWorkloadSeries(name, "Completed") };

        var counter = meter.CreateCounter<long>(name);
        using var old = new DashboardMetricsHistory(series, clock, feature);
        counter.Add(5); clock.Advance(TimeSpan.FromSeconds(1));
        var records = Records(old.Capture(clock.GetUtcNow()), old.SourceKey);
        clock.Advance(TimeSpan.FromHours(3));
        using var sut = new DashboardMetricsHistory(series, clock, feature);
        sut.Restore(records);
        var before = JsonSerializer.SerializeToElement(sut.Snapshot()).GetProperty("samples");
        before.GetArrayLength().ShouldBe(1);
        before[0].GetProperty("values").GetProperty(name).GetDouble().ShouldBe(5);
        clock.Advance(TimeSpan.FromSeconds(1));
        var samples = JsonSerializer.SerializeToElement(sut.Snapshot()).GetProperty("samples");
        samples.GetArrayLength().ShouldBe(3);
        samples[1].GetProperty("__gap").GetBoolean().ShouldBeTrue();
        samples[1].GetProperty("values").GetProperty(name).ValueKind.ShouldBe(JsonValueKind.Null);
        sut.Capture(clock.GetUtcNow()).Where(point => point.Kind == MetricsStorageRecordKind.History).Count().ShouldBe(1);
        sut.Clear();
        JsonSerializer.SerializeToElement(sut.Snapshot()).GetProperty("samples").GetArrayLength().ShouldBe(0);
    }

    /// <summary>Restores transfer values at their original timestamps for every storage feature without replaying traffic.</summary>
    /// <example><code>tests.Transfers_RestoreValuesAndClearAllRetainedPoints("blobs", "blobstorage");</code></example>
    [Theory]
    [InlineData("blobs", "blobstorage")]
    [InlineData("documents", "documentstorage")]
    [InlineData("files", "filestorage")]
    public void Transfers_RestoreValuesAndClearAllRetainedPoints(string feature, string metricFeature)
    {
        var clock = new Clock();
        using var meter = new Meter(BridgingIT.DevKit.Common.Metrics.MeterName);
        var bytes = meter.CreateCounter<long>("bdk_" + metricFeature + "_bytes");
        var items = meter.CreateCounter<long>("bdk_" + metricFeature + "_items");
        var speed = meter.CreateHistogram<double>("bdk_" + metricFeature + "_bytes_per_second", "bytes/s");
        using var old = new StorageDashboardMetrics(feature, clock);
        var operation = new KeyValuePair<string, object>("operation", feature switch { "blobs" => "upload", "documents" => "upsert", _ => "write" });
        bytes.Add(1048576, operation); items.Add(1, operation);
        speed.Record(1048576, operation); speed.Record(3145728, operation);
        clock.Advance(TimeSpan.FromSeconds(1));
        var records = Records(old.Capture(clock.GetUtcNow()), old.SourceKey);
        old.Dispose();
        clock.Advance(TimeSpan.FromHours(3));
        using var sut = new StorageDashboardMetrics(feature, clock);
        sut.SourceKey.ShouldBe("transfers_" + metricFeature);
        sut.Restore(records); sut.Restore(records);
        var restored = JsonSerializer.SerializeToElement(sut.Snapshot()).GetProperty("samples");
        restored.GetArrayLength().ShouldBe(1);
        restored[0].GetProperty("writeMiBPerSecond").GetDouble().ShouldBe(1);
        restored[0].GetProperty("writeItems").GetInt64().ShouldBe(1);
        restored[0].GetProperty("writeSpeedMiBPerSecond").GetDouble().ShouldBe(2);
        clock.Advance(TimeSpan.FromSeconds(1));
        var resumed = JsonSerializer.SerializeToElement(sut.Snapshot()).GetProperty("samples");
        resumed.GetArrayLength().ShouldBe(3);
        resumed[1].GetProperty("__gap").GetBoolean().ShouldBeTrue();
        resumed[2].GetProperty("writeItems").GetInt64().ShouldBe(0);
        sut.Reset();
        JsonSerializer.SerializeToElement(sut.Snapshot()).GetProperty("samples").GetArrayLength().ShouldBe(0);
    }

    /// <summary>Reports a custom read facade without a storage adapter while retaining other available sources.</summary>
    /// <example><code>await tests.CustomSnapshot_WithoutStorageAdapter_ReportsPartialCoverage();</code></example>
    [Fact]
    public async Task CustomSnapshot_WithoutStorageAdapter_ReportsPartialCoverage()
    {
        var services = new ServiceCollection();
        services.AddSingleton<INodeIdentityProvider>(new TestNodeIdentityProvider());
        MetricsServiceCollectionExtensions.AddMetrics(services);
        services.AddSingleton(Substitute.For<IMetricsSnapshotService>());
        await using var host = services.BuildServiceProvider();
        var sut = host.GetRequiredService<MetricsStorageCoordinator>();
        await sut.CaptureAsync();
        sut.GetStatus().Restoration.ShouldBe("partial");
        host.GetRequiredService<MetricsStorageSourceRegistry>().Snapshot().Select(source => source.SourceKey).ShouldContain("http_metrics");
    }

    private static ServiceProvider Host(IMetricsStorageProvider provider)
    {
        var services = new ServiceCollection();
        services.AddSingleton<INodeIdentityProvider>(new TestNodeIdentityProvider());
        MetricsServiceCollectionExtensions.AddMetrics(services, options => options.Enabled(true));
        services.AddMetricsStorage().WithProvider(_ => provider);
        return services.BuildServiceProvider();
    }

    private static IReadOnlyList<MetricsStorageRecord> Records(IReadOnlyList<MetricsStorageObservation> observations, string source) =>
        observations.Select((point, index) => new MetricsStorageRecord
        {
            Id = MetricsStorageIdentity.Hash(source, index.ToString()), Generation = 1, SourceKey = source, StreamKey = point.StreamKey,
            Feature = point.Feature, Kind = point.Kind, WriterRunId = Guid.NewGuid(), CaptureSequence = index,
            ObservedAt = point.ObservedAtUtc.ToUnixTimeMilliseconds(), ExpiresAt = point.ObservedAtUtc.AddDays(7).ToUnixTimeMilliseconds(),
            PayloadJson = point.PayloadJson, PayloadBytes = Encoding.UTF8.GetByteCount(point.PayloadJson)
        }).ToArray();

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => this.now;
        public void Advance(TimeSpan duration) => this.now += duration;
    }
}
