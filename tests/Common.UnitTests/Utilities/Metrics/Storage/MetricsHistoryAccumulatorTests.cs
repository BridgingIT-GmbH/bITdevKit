// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities.MetricsStorage;

using System.Text.Json;
using BridgingIT.DevKit.Tests.Metrics;

/// <summary>Exercises the writer's raw-first admission and committed history projection.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~MetricsHistoryAccumulatorTests</code></example>
public sealed class MetricsHistoryAccumulatorTests
{
    /// <summary>Both widths retain a narrow peak at its actual instant and break across missing observations.</summary>
    /// <example><code>suite.Peak_And_Gaps_ArePreserved();</code></example>
    [Fact]
    public void Peak_And_Gaps_ArePreserved()
    {
        var sut = new MetricsHistoryAccumulator();
        var row = new MetricsStorageRecord { Generation = 1, Kind = MetricsStorageRecordKind.History, StreamKey = MetricsStorageIdentity.Hash("sample"), ExpiresAt = 9999999 };
        foreach (var (time, value) in new (int, double)[] { (0, 3), (1000, 99), (2000, 99), (3000, 0), (4000, 4), (8000, 12) })
            sut.Accumulate(row with { ObservedAt = time }, [new("cpu", time, value, 1000)]);

        sut.CloseBefore(59999).ShouldBeEmpty();
        var closed = sut.CloseBefore(900000).ToArray();
        closed.Length.ShouldBe(2);
        foreach (var result in closed)
        {
            var summary = JsonSerializer.Deserialize<MetricsHistorySummary>(result.PayloadJson);
            summary.Segments.Length.ShouldBe(2);
            summary.Segments[0].Points.Select(p => p.At).ShouldBe(new long[] { 0, 1000, 3000, 4000 });
            summary.Segments[1].Points.Single().Value.ShouldBe(12);
            result.ExpiresAt.ShouldBe(row.ExpiresAt);
            result.CollectionRequestId.ShouldBeNull();
        }

        sut.Accumulate(row, [new("cpu", 0, 9, 1000)]);
        sut.Omitted.ShouldBe(2);
        sut.Reset();
        sut.CloseBefore(1800000).ShouldBeEmpty();
    }

    /// <summary>Checks exact 64-bit extrema, collection epoch isolation and the earliest expiry.</summary>
    /// <example><code>suite.Extrema_DoNotRoundExactBytes();</code></example>
    [Fact]
    public void Extrema_DoNotRoundExactBytes()
    {
        const long large = 9007199254740992;
        var sut = new MetricsHistoryAccumulator();
        var raw = new MetricsStorageRecord
        {
            Generation = 1, Kind = MetricsStorageRecordKind.History, StreamKey = MetricsStorageIdentity.Hash("sample"),
            OwnerKey = "owner", ExpiresAt = 120000
        };
        foreach (var (time, bytes) in new (int, long)[] { (0, large), (1000, large + 1), (2000, large) })
        {
            sut.Accumulate(raw with { ObservedAt = time, ExpiresAt = 120000 - time }, [new("size", time, bytes, 1000, bytes)]);
        }

        sut.Accumulate(raw with { OwnerKey = "other", ObservedAt = 3000 }, [new("size", 3000, 0, 1000, 0)]);
        sut.Accumulate(raw with { CollectionVersion = 2, ObservedAt = 3000 }, [new("size", 3000, 2, 1000, 2)]);
        var minutes = sut.CloseBefore(60000).ToArray();
        minutes.Length.ShouldBe(2);
        var minute = minutes.Single(row => row.CollectionVersion == raw.CollectionVersion);
        minute.ExpiresAt.ShouldBe(118000);
        var summary = JsonSerializer.Deserialize<MetricsHistorySummary>(minute.PayloadJson);
        summary.Partial.ShouldBeTrue();
        summary.Segments.Single().Points[1].Bytes.ShouldBe(large + 1);
        sut.CloseBefore(900000).ShouldBeEmpty();
    }

    /// <summary>Preserves the real peak in a trace with more disjoint runs than the response can hold.</summary>
    /// <example><code>suite.VertexLimit_RetainsSpikeAndDoesNotBridgeBreaks();</code></example>
    [Fact]
    public void VertexLimit_RetainsSpikeAndDoesNotBridgeBreaks()
    {
        var rows = Enumerable.Range(0, 6200).Select(i => new MetricsStorageRecord { StreamKey = "stream", ObservedAt = i }).ToArray();
        var sut = new MetricsStorageReadResult(1, DateTimeOffset.UtcNow, [], rows, true, true, false, "ready", null);
        var trace = MetricsHistorySeries.MergeSlices(sut, row => [new("cpu", row.ObservedAt,
            row.ObservedAt % 2 == 0 ? null : row.ObservedAt == 3711 ? 99 : 1, 1)], out var partial).Single();

        partial.ShouldBeTrue();
        trace.Points.Count.ShouldBeLessThanOrEqualTo(4096);
        trace.Points.Single(p => p.Value == 99).At.ShouldBe(3711);
        trace.Points.Zip(trace.Points.Skip(1), (a, b) => a.At < b.At && (a.Value == null || b.Value == null)).ShouldAllBe(valid => valid);
    }

    /// <summary>Discards both open tiers on takeover before either can become a stale queued write.</summary>
    /// <example><code>suite.Takeover_DiscardsOldFenceBeforeSealing();</code></example>
    [Fact]
    public void Takeover_DiscardsOldFenceBeforeSealing()
    {
        var sut = new MetricsHistoryAccumulator();
        var raw = new MetricsStorageRecord
        {
            Generation = 1, Kind = MetricsStorageRecordKind.History, StreamKey = MetricsStorageIdentity.Hash("sample"),
            OwnershipKind = MetricsOwnershipKind.SharedResource, ResourceLeaseFence = 1, ExpiresAt = 9999999
        };
        sut.Accumulate(raw, [new("cpu", 0, 7, 1000)]);
        sut.CloseBefore(1000, record => record.ResourceLeaseFence == 2).ShouldBeEmpty();
        sut.Omitted.ShouldBe(2);
        sut.Accumulate(raw with { ObservedAt = 2000, ResourceLeaseFence = 2 }, [new("cpu", 2000, 2, 1000)]);
        var rows = sut.CloseBefore(900000, record => record.ResourceLeaseFence == 2).ToArray();
        rows.Length.ShouldBe(2);
        rows.ShouldAllBe(row => row.ResourceLeaseFence == 2 && !row.CollectionRequestId.HasValue);
    }

    /// <summary>Exercises the retained segment and byte ceilings and verifies recovery after closing a full interval.</summary>
    /// <example><code>suite.Accumulator_LimitsDoNotCarryAcrossIntervals();</code></example>
    [Fact]
    public void Accumulator_LimitsDoNotCarryAcrossIntervals()
    {
        var sut = new MetricsHistoryAccumulator();
        var raw = new MetricsStorageRecord { Generation = 1, Kind = MetricsStorageRecordKind.History, ExpiresAt = 9999999 };
        var streams = Enumerable.Range(0, 1025).Select(i =>
            raw with { StreamKey = MetricsStorageIdentity.Hash(i.ToString(System.Globalization.CultureInfo.InvariantCulture)) }).ToArray();

        // Even a field outside its bucket reserves the template until the watermark advances.
        foreach (var row in streams) sut.Accumulate(row, [new("cpu", -1, 1, 1000)]);
        var dropped = sut.Omitted;
        sut.Accumulate(streams[0], [new("cpu", 0, 1, 1000)]);
        sut.Accumulate(streams[^1], [new("cpu", 0, 2, 1000)]);
        sut.Omitted.ShouldBe(dropped + 2);
        sut.CloseBefore(900000).Count().ShouldBe(2);

        sut.Reset();
        foreach (var row in streams) sut.Accumulate(row, [new("cpu", 0, 1, 1000)]);
        var admitted = sut.CloseBefore(900000).Count();
        admitted.ShouldBe(16 * 1024 * 1024 / (MetricsStorageRecord.HeaderBytes + 2048 + 4096));
        sut.Omitted.ShouldBe(streams.Length * 2 - admitted);
        sut.Accumulate(streams[^1] with { ObservedAt = 900000 }, [new("cpu", 900000, 2, 1000)]);
        sut.CloseBefore(1800000).Count().ShouldBe(2);
    }

    /// <summary>Checks an unsupported reading, a slower gauge, reordered input and more gaps than a segment can hold.</summary>
    /// <example><code>suite.DisjointBursts_KeepExtremaAndBreaks();</code></example>
    [Fact]
    public void DisjointBursts_KeepExtremaAndBreaks()
    {
        var sut = new MetricsHistoryAccumulator();
        var row = new MetricsStorageRecord
        {
            Generation = 1, Kind = MetricsStorageRecordKind.History, StreamKey = MetricsStorageIdentity.Hash("sample"), ExpiresAt = 1000000
        };
        foreach (var time in new[] { 0, 4000, 8000, 12000, 16000, 2000 })
        {
            var fields = new List<MetricsHistoryField> { new("rate", time, time == 16000 ? 98 : 1, 1000), new("missing", time, null, 1000) };
            if (time % 8000 == 0) fields.Add(new("size", time, time, 8000));
            sut.Accumulate(row with { ObservedAt = time }, fields);
        }

        var buckets = sut.CloseBefore(900000).ToArray();
        buckets.Length.ShouldBe(2);
        foreach (var item in buckets)
        {
            var summary = JsonSerializer.Deserialize<MetricsHistorySummary>(item.PayloadJson);
            summary.Partial.ShouldBeTrue();
            summary.Segments.Count(s => s.Points[0].Name == "rate").ShouldBe(4);
            var result = new MetricsStorageReadResult(1, DateTimeOffset.UnixEpoch, [], [], true, false, false, "partial", null)
            {
                Summaries = [new(row.StreamKey, item, summary)]
            };
            var series = MetricsHistorySeries.MergeSlices(result, _ => [], out var partial);
            partial.ShouldBeTrue();
            var rate = series.Single(s => s.Name == "rate").Points;
            rate.Single(p => p.Value == 98).At.ShouldBe(16000);
            rate.Count(p => p.Value == null).ShouldBe(4);
            series.Single(s => s.Name == "size").Points.Where(p => p.Value.HasValue).Select(p => p.At)
                .ShouldBe(new long[] { 0, 16000 });
            series.Single(s => s.Name == "missing").Points.ShouldAllBe(p => !p.Value.HasValue);
        }
    }

    /// <summary>Admitting a raw row displaces derived work and never changes the active retry batch.</summary>
    /// <example><code>await suite.Queue_ProtectsRawWork();</code></example>
    [Fact]
    public async Task Queue_ProtectsRawWork()
    {
        var clock = new MetricsTestTimeProvider();
        var options = new MetricsStorageOptions { QueueCapacity = 2, BatchSize = 1 };
        var store = new InMemoryMetricsStorageProvider(options, clock);
        var node = new NodeIdentityProvider().GetCurrent();
        var state = (await store.OpenAsync(new(node.RunId, node, Guid.NewGuid()))).Value;
        var raw = MetricsStorageProviderContractTestsBase.Record(state, clock, MetricsStorageIdentity.Hash("sample"), 1, MetricsStorageRecordKind.History);
        var sut = new MetricsStorageQueue(options, clock);
        sut.TryAddSummary(raw with { SourceKey = MetricsHistorySummary.Source }).ShouldBeTrue();
        sut.TryAdd(raw).ShouldBeTrue();
        var batch = sut.SelectBatch();
        batch.Single().ShouldBe(raw);
        sut.TryAdd(raw with { Id = MetricsStorageIdentity.Hash("next") }).ShouldBeTrue();
        sut.SummaryLosses.ShouldBe(1);
        sut.SelectBatch().ShouldBeSameAs(batch);
        sut.CompleteBatch();
        sut.GetStatus().Count.ShouldBe(1);
    }
}
