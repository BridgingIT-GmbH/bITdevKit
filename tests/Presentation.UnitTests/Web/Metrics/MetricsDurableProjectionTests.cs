// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Metrics;

using System.Text;
using System.Text.Json;
using BridgingIT.DevKit.Presentation.Web;

/// <summary>Checks aggregation across retained runs without importing their state into the current process.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~MetricsDurableProjectionTests</code></example>
public sealed class MetricsDurableProjectionTests
{
    /// <summary>Counters combine once, duration means use weights, and current work stays separate by run.</summary>
    /// <example><code>tests.Project_TwoRuns_CombinesWeightsAndSeparatesCurrentWork();</code></example>
    [Fact]
    public void Project_TwoRuns_CombinesWeightsAndSeparatesCurrentWork()
    {
        var first = Guid.NewGuid(); var second = Guid.NewGuid();
        var sut = MetricsSnapshotService.Project([
            Point(first, "read", 0, "", 0, 10, 0), Point(second, "read", 0, "", 0, 20, 0),
            Point(first, "duration", 2, "ms", 1, 100, 100), Point(second, "duration", 2, "ms", 3, 900, 600),
            Point(first, "current", 1, "", 0, 5, 0), Point(second, "current", 1, "", 0, 7, 0)]);
        var feature = sut.Features["inventory"];
        feature.Counters["bdk_inventory_read"].ShouldBe(30);
        feature.Durations["bdk_inventory_duration"].Count.ShouldBe(4);
        feature.Durations["bdk_inventory_duration"].Average.ShouldBe(250);
        feature.Durations["bdk_inventory_duration"].Max.ShouldBe(600);
        feature.CurrentTotal.ShouldBeNull();
        feature.Current.Values.Order().ShouldBe([5d, 7d]);
        feature.Current.Keys.ShouldContain(key => key.Contains(first.ToString("N"), StringComparison.Ordinal));
        feature.Current.Keys.ShouldContain(key => key.Contains(second.ToString("N"), StringComparison.Ordinal));
        MetricsDashboardQueryService.BuildOverview(sut).SummaryCards.ShouldNotContainKey("totalCurrent");
    }

    /// <summary>A negative-valued custom histogram retains its actual maximum and weighted mean.</summary>
    /// <example><code>tests.Project_NegativeHistogram_DoesNotInventZeroMaximum();</code></example>
    [Fact]
    public void Project_NegativeHistogram_DoesNotInventZeroMaximum()
    {
        var sut = MetricsSnapshotService.Project([Point(Guid.NewGuid(), "temperature", 2, "Cel", 2, -20, -3), Point(Guid.NewGuid(), "temperature", 2, "Cel", 3, -12, -2)]);
        var histogram = sut.Features["inventory"].Histograms["bdk_inventory_temperature"];
        histogram.Max.ShouldBe(-2); histogram.Sum.ShouldBe(-32); histogram.Count.ShouldBe(5); histogram.Average.ShouldBe(-6.4);
    }

    private static MetricsStorageRecord Point(Guid run, string suffix, int kind, string unit, long count, double sum, double max)
    {
        var node = new NodeIdentityProvider().GetCurrent() with { NodeId = "worker_a", RunId = run };

        var owner = MetricsOwner.ForRun(node); var name = "bdk_inventory_" + suffix;
        var stream = MetricsStorageIdentity.OwnedStream(MetricsStorageIdentity.Hash(name), owner);
        var json = JsonSerializer.Serialize(new { Name = name, Kind = kind, Unit = unit, Count = count, Sum = sum, Max = max });
        var at = DateTimeOffset.UtcNow;
        return new() { Id = MetricsStorageIdentity.CheckpointId(1, stream), Generation = 1, Kind = MetricsStorageRecordKind.Checkpoint, SourceKey = "app_metrics",
            StreamKey = stream, Feature = "inventory", MetricName = name, NodeId = node.NodeId, NodeKey = MetricsStorageIdentity.Hash("node", node.NodeId), RunId = run,
            OwnerKey = owner.Key, WriterRunId = run, CollectedByNodeId = node.NodeId, CollectedByRunId = run, ObservedAt = at.ToUnixTimeMilliseconds(),
            ExpiresAt = at.AddDays(7).ToUnixTimeMilliseconds(), PayloadJson = json, PayloadBytes = Encoding.UTF8.GetByteCount(json) };
    }
}
