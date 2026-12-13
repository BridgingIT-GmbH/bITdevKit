// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Metrics;

using BridgingIT.DevKit.Presentation.Web;
using System.Diagnostics.Metrics;

/// <summary>Verifies canonical feature classification, histogram units, and current gauge observations.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~MetricsSnapshotServiceTests</code></example>
public class MetricsSnapshotServiceTests
{
    /// <summary>Usage callbacks run only for external listeners; the dashboard persists typed usage snapshots separately.</summary>
    /// <example><code>snapshotService.GetSnapshot();</code></example>
    [Theory]
    [InlineData("blobstorage")]
    [InlineData("documentstorage")]
    [InlineData("filestorage")]
    public void GetSnapshot_UsageGauge_DoesNotPollDuplicateSource(string feature)
    {
        using var sut = new MetricsSnapshotService();
        using var meter = new Meter(BridgingIT.DevKit.Common.Metrics.MeterName);
        var calls = 0;
        var name = $"bdk_{feature}_usage_test_{Guid.NewGuid():N}";
        var gauge = meter.CreateObservableGauge(name, () => { calls++; return 42L; });

        sut.GetSnapshot();
        sut.Capture(DateTimeOffset.UtcNow);

        calls.ShouldBe(0);
        using var external = new MeterListener();
        external.InstrumentPublished = (instrument, listener) =>
        {
            if (ReferenceEquals(instrument, gauge)) listener.EnableMeasurementEvents(instrument);
        };
        var observed = 0L;
        external.SetMeasurementEventCallback<long>((_, value, _, _) => observed = value);
        external.Start();
        external.RecordObservableInstruments();
        calls.ShouldBe(1);
        observed.ShouldBe(42);
    }

    /// <summary>Clearing drops cached readings from observers that no longer publish current values.</summary>
    /// <example><code>registration.Dispose(); snapshotService.Clear();</code></example>
    [Fact]
    public void Clear_DisposedGauge_RemovesRetiredReading()
    {
        var name = "bdk_blobstorage_gauge_" + Guid.NewGuid().ToString("N");
        using var sut = new MetricsSnapshotService();
        using var metrics = new MetricsService();
        var registration = metrics.RegisterObservableGauge(name, () => [new(42)]);
        sut.GetSnapshot().Features["blobstorage"].Current[name].ShouldBe(42);
        registration.Dispose();

        sut.Clear();

        sut.GetSnapshot().AvailableMetrics.ShouldNotContain(metric => metric.Name == name);
    }

    /// <summary>Clearing retained values keeps active work accurate and allows existing instruments to record fresh values.</summary>
    /// <example><code>snapshotService.Clear();</code></example>
    [Fact]
    public void Clear_ExistingInstruments_ResetAggregatesAndPreserveCurrentValues()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var total = "bdk_blobstorage_reset_" + suffix;
        var duration = total + "_duration";
        var current = total + "_active";
        var gauge = total + "_gauge";
        using var sut = new MetricsSnapshotService();
        using var metrics = new MetricsService();
        metrics.AddCounter(total, 10);
        metrics.RecordHistogram(duration, 25, "ms");
        metrics.AddUpDownCounter(current, 1);
        metrics.SetGauge(gauge, 42);

        sut.Clear();
        var cleared = sut.GetSnapshot().Features["blobstorage"];

        cleared.Counters.ShouldNotContainKey(total);
        cleared.Durations.ShouldNotContainKey(duration);
        cleared.Current[current].ShouldBe(1);
        cleared.Current[gauge].ShouldBe(42);
        metrics.AddCounter(total, 2);
        metrics.RecordHistogram(duration, 5, "ms");
        metrics.AddUpDownCounter(current, -1);
        var resumed = sut.GetSnapshot().Features["blobstorage"];
        resumed.Counters[total].ShouldBe(2);
        resumed.Durations[duration].Count.ShouldBe(1);
        resumed.Durations[duration].Average.ShouldBe(5);
        resumed.Durations[duration].Unit.ShouldBe("ms");
        resumed.Current[current].ShouldBe(0);
    }

    /// <summary>Concurrent recording and clearing leave a fresh accumulator usable after reset.</summary>
    /// <example><code>await Task.WhenAll(record, clear);</code></example>
    [Fact]
    public async Task Clear_ConcurrentRecording_ContinuesAfterReset()
    {
        var name = "bdk_blobstorage_reset_" + Guid.NewGuid().ToString("N");
        using var sut = new MetricsSnapshotService();
        using var metrics = new MetricsService();
        await Task.WhenAll(
            Task.Run(() => Parallel.For(0, 1000, _ => metrics.AddCounter(name))),
            Task.Run(() => Parallel.For(0, 100, _ => sut.Clear())));

        sut.Clear();
        metrics.AddCounter(name, 3);

        sut.GetSnapshot().Features["blobstorage"].Counters[name].ShouldBe(3);
    }

    [Theory]
    [InlineData("s", 2, 2000)]
    [InlineData("ms", 2, 2)]
    [InlineData("us", 2000, 2)]
    [InlineData("ns", 2000000, 2)]
    public void GetSnapshot_MixedHistogramUnits_NormalizesOnlyDurations(string unit, double value, double expected)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var duration = $"bdk_blobstorage_duration_{suffix}";
        var rate = $"bdk_blobstorage_rate_{suffix}";
        using var sut = new MetricsSnapshotService();
        using var metrics = new MetricsService();
        metrics.RecordHistogram(duration, value, unit);
        metrics.RecordHistogram(rate, 128, "By/s");

        var snapshot = sut.GetSnapshot();

        var feature = snapshot.Features["blobstorage"];
        feature.Durations[duration].Average.ShouldBe(expected);
        feature.Durations[duration].Unit.ShouldBe("ms");
        feature.Durations.ShouldNotContainKey(rate);
        feature.Histograms[rate].Average.ShouldBe(128);
        feature.Histograms[rate].Unit.ShouldBe("By/s");
        feature.LatencyHighlights.ShouldNotContain(metric => metric.Name == rate);
        snapshot.AvailableMetrics.ShouldContain(metric => metric.Name == rate && metric.Kind == "histogram" && metric.Unit == "By/s");
    }

    [Fact]
    public void GetSnapshot_WithBroadcastingMetrics_ClassifiesBroadcastingFamily()
    {
        // Arrange
        var suffix = Guid.NewGuid().ToString("N");
        var publishedName = $"bdk_broadcasting_publish_snapshot_{suffix}";
        var acceptedName = $"bdk_broadcasting_receiver_snapshot_{suffix}_accepted";
        var durationName = $"bdk_broadcasting_delivery_duration_snapshot_{suffix}_accepted";
        using var snapshotService = new MetricsSnapshotService();
        using var metricsService = new MetricsService();

        // Act
        metricsService.AddCounter(publishedName, 2);
        metricsService.AddCounter(acceptedName, 3);
        metricsService.RecordHistogram(durationName, 4, "ms");
        var snapshot = snapshotService.GetSnapshot();

        // Assert
        var feature = snapshot.Features["broadcasting"];
        feature.Counters[publishedName].ShouldBe(2);
        feature.Counters[acceptedName].ShouldBe(3);
        feature.Durations[durationName].Count.ShouldBe(1);
        feature.Durations[durationName].Average.ShouldBe(4);
    }

    [Fact]
    public void GetSnapshot_WithStorageAndCompositionMetrics_ClassifiesAllFamilies()
    {
        // Arrange
        var suffix = Guid.NewGuid().ToString("N");
        var blobName = $"bdk_blobstorage_snapshot_{suffix}";
        var fileName = $"bdk_filestorage_snapshot_{suffix}";
        var documentName = $"bdk_documentstorage_snapshot_{suffix}";
        var permalinkName = $"bdk_storagepermalinks_snapshot_{suffix}";
        var compositionName = $"bdk_composition_snapshot_{suffix}";
        using var snapshotService = new MetricsSnapshotService();
        using var metricsService = new MetricsService();

        // Act
        metricsService.AddCounter(blobName, 2);
        metricsService.AddCounter(fileName, 3);
        metricsService.AddCounter(documentName, 4);
        metricsService.AddCounter(permalinkName, 5);
        metricsService.AddCounter(compositionName, 6);
        var snapshot = snapshotService.GetSnapshot();

        // Assert
        snapshot.Features["blobstorage"].Counters[blobName].ShouldBe(2);
        snapshot.Features["filestorage"].Counters[fileName].ShouldBe(3);
        snapshot.Features["documentstorage"].Counters[documentName].ShouldBe(4);
        snapshot.Features["storagepermalinks"].Counters[permalinkName].ShouldBe(5);
        snapshot.Features["composition"].Counters[compositionName].ShouldBe(6);
    }

    [Fact]
    public void GetSnapshot_WhenGaugeChanges_ReportsLatestValueWithoutAccumulating()
    {
        // Arrange
        var gaugeName = $"bdk_storagepermalinks_sync_queue_depth_{Guid.NewGuid():N}";
        using var snapshotService = new MetricsSnapshotService();
        using var metricsService = new MetricsService();

        // Act
        metricsService.SetGauge(gaugeName, 4);
        var first = snapshotService.GetSnapshot();
        metricsService.SetGauge(gaugeName, 7);
        var second = snapshotService.GetSnapshot();

        // Assert
        first.Features["storagepermalinks"].Current[gaugeName].ShouldBe(4);
        second.Features["storagepermalinks"].Current[gaugeName].ShouldBe(7);
    }

    [Fact]
    public void GetSnapshot_WithStorageSummarySeries_ComputesFeatureTotals()
    {
        // Arrange
        using var snapshotService = new MetricsSnapshotService();
        using var metricsService = new MetricsService();

        // Act
        metricsService.AddCounter("bdk_blobstorage_operations", 2);
        metricsService.AddCounter("bdk_blobstorage_operation_failures");
        metricsService.AddUpDownCounter("bdk_blobstorage_uploads_active", 3);
        var snapshot = snapshotService.GetSnapshot();

        // Assert
        var feature = snapshot.Features["blobstorage"];
        feature.SuccessTotal.ShouldBe(2);
        feature.FailureTotal.ShouldBe(1);
        feature.CurrentTotal.ShouldBe(3);
        feature.TopFailures.ShouldContain(metric =>
            metric.Name == "bdk_blobstorage_operation_failures" && metric.Value == 1);
    }
}
