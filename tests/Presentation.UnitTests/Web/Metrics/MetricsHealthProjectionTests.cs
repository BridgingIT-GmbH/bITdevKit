// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Metrics;

using System.Text.Json;
using BridgingIT.DevKit.Presentation.Web;
using Microsoft.Extensions.Time.Testing;

/// <summary>Verifies evidence age, partial coverage and the timestamps actually visible on the dashboard.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~MetricsHealthProjectionTests</code></example>
public sealed class MetricsHealthProjectionTests
{
    /// <summary>Fresh owner reports, delayed delivery and degraded collection are three independent signals.</summary>
    /// <example><code>tests.Project_SeparatesScheduleFromDelivery();</code></example>
    [Fact]
    public void Project_SeparatesScheduleFromDelivery()
    {
        var clock = new FakeTimeProvider();
        var now = clock.GetUtcNow();
        var shared = MetricsStorageIdentity.Hash("sample");
        var report = Resource(shared, now);
        var page = new MetricsHealthView(1, [new(report.NodeId, report.RunId, shared, "database", 4, true, report)], true, false, null);
        var sut = MetricsHealthDashboardQueryService.Project(page, [], now, TimeSpan.FromSeconds(1));
        sut.NeedsAttention.ShouldBeFalse();
        sut.IsStale(null, shared, "rates", now.AddSeconds(-72)).ShouldBe(true);
        sut.IsStale(null, shared, "sizes", now.AddSeconds(-72)).ShouldBe(false);
        sut.IsStale(null, shared, "rates", null).ShouldBeNull();

        clock.Advance(TimeSpan.FromSeconds(12));
        MetricsHealthDashboardQueryService.Project(page, [], clock.GetUtcNow(), TimeSpan.FromSeconds(1)).Complete.ShouldBeTrue();
        clock.Advance(TimeSpan.FromTicks(1));
        var delayed = MetricsHealthDashboardQueryService.Project(page, [], clock.GetUtcNow(), TimeSpan.FromSeconds(1));
        delayed.Owners.Single().Unknown.ShouldBeTrue();
        delayed.NeedsAttention.ShouldBeTrue();
        delayed.IsStale(null, shared, "rates", now).ShouldBeNull();

        var failed = report with { Groups = [report.Groups.First() with { State = MetricsHealthState.Degraded, Reason = "timeout" }] };
        var local = MetricsHealthDashboardQueryService.Project(page, [failed], now, TimeSpan.FromSeconds(1));
        local.Owners.ShouldHaveSingleItem();
        local.NeedsAttention.ShouldBeTrue();
        local.IsStale(null, shared, "rates", now).ShouldBe(false);
    }

    /// <summary>Unknown evidence stays unknown, and an unrelated local pause cannot overwrite a verified remote owner.</summary>
    /// <example><code>tests.Project_RejectsWrongFenceAndStaleCache();</code></example>
    [Fact]
    public void Project_RejectsWrongFenceAndStaleCache()
    {
        var now = new FakeTimeProvider().GetUtcNow();
        var shared = MetricsStorageIdentity.Hash("sample");
        var report = Resource(shared, now);
        var owner = new MetricsHealthEntry(report.NodeId, report.RunId, shared, "database", 4, true, report);
        var page = new MetricsHealthView(1, [owner], true, false, null);
        var old = report with { NodeId = "other", RunId = Guid.NewGuid(), Fence = 3, CollectionEnabled = false };
        var sut = MetricsHealthDashboardQueryService.Project(page, [old], now, TimeSpan.Zero);
        sut.Owners.Single().Report.ShouldBe(report);
        var cached = MetricsHealthDashboardQueryService.Project(page with { Stale = true }, [], now, TimeSpan.Zero);
        cached.Owners.Single().Unknown.ShouldBeTrue();
        cached.Owners.Single().Report.ReportedAtUtc.ShouldBe(now);
        var mismatch = MetricsHealthDashboardQueryService.Project(page with { Owners = [owner with { Fence = 5 }] }, [], now, TimeSpan.Zero);
        mismatch.Owners.Single().Report.ShouldBeNull();
        mismatch.Complete.ShouldBeFalse();
        var historical = MetricsHealthDashboardQueryService.Project(page with { Owners = [owner with { Active = false }] }, [], now, TimeSpan.Zero);
        historical.Owners.Single().Historical.ShouldBeTrue();
        historical.NeedsAttention.ShouldBeFalse();
    }

    /// <summary>Later writes cannot refresh an older component or fill an absent timestamp from an unrelated field.</summary>
    /// <example><code>await tests.Read_ProjectsOnlySourceTimestamps();</code></example>
    [Fact]
    public async Task Read_ProjectsOnlySourceTimestamps()
    {
        var now = new FakeTimeProvider().GetUtcNow();
        var run = Guid.NewGuid();
        var resource = MetricsStorageIdentity.Hash("sample");
        MetricsStorageRecord Sample(string source, string name, object payload) => new()
        {
            RunId = run, Feature = "filestorage", ResourceId = resource, NodeId = "ledger", SourceKey = source,
            ObservedAt = now.ToUnixTimeMilliseconds(), MetricName = name, PayloadJson = JsonSerializer.Serialize(payload)
        };
        var provider = Substitute.For<IMetricsStorageQueryService>();
        var usage = Sample("storage_usage", "usage_source", new
        {
            Totals = new { ItemCount = new { Value = 4, CapturedAt = now.AddMinutes(-4) } },
            PhysicalSize = new
            {
                DataBytes = 1, DimensionsBytes = 2, DirectoriesBytes = 3, TotalBytes = 6, CapturedAt = now.AddMinutes(-3),
                DataCapturedAt = now.AddMinutes(-1), DimensionsCapturedAt = now.AddMinutes(-3)
            }
        });
        var runtime = Sample("system_metrics", "runtime_snapshot", new { CapturedAtUtc = now.AddSeconds(-13) });
        var http = Sample("http_metrics", "requests", new { Snapshot = new { CapturedAtUtc = now.AddSeconds(-3) } });
        provider.ReadAsync(Arg.Any<MetricsStorageReadQuery>(), Arg.Any<CancellationToken>()).Returns(
            Result<MetricsStorageReadResult>.Success(new(1, now, [usage, runtime, http], [], true, true, false, "ready", null)));
        var sut = new MetricsDashboardQueryService(provider);

        var result = (await sut.ReadAsync(new(AllNodes: true))).Value.Freshness.ToDictionary(x => x.Name, x => x.ObservedAtUtc);

        result["bdk_filestorage_usage_items"].ShouldBe(now.AddMinutes(-4));
        result["bdk_filestorage_usage_physical_data_bytes"].ShouldBe(now.AddMinutes(-1));
        result["bdk_filestorage_usage_physical_dimensions_bytes"].ShouldBe(now.AddMinutes(-3));
        result["bdk_filestorage_usage_physical_directories_bytes"].ShouldBeNull();
        result["bdk_filestorage_usage_physical_total_bytes"].ShouldBe(now.AddMinutes(-3));
        result["runtime_snapshot"].ShouldBe(now.AddSeconds(-13));
        result["http_snapshot"].ShouldBe(now.AddSeconds(-3));
    }

    private static MetricsHealthReport Resource(string id, DateTimeOffset now)
    {
        MetricsGroupHealth Group(string name, int seconds) => new(new("database", name, id), "Ledger", TimeSpan.FromSeconds(seconds),
            now, now, now, now.AddSeconds(seconds), MetricsHealthState.Healthy, null);
        return new("ledger", Guid.NewGuid(), 1, id, 4, now, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10),
            2, true, true, 1, 1, [Group("rates", 30), Group("sizes", 300)], []);
    }
}
