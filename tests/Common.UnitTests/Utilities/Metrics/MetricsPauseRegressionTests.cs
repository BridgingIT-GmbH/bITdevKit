// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities;

using System.Diagnostics.Metrics;

/// <summary>Checks measurement admission across collection pauses.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~MetricsPauseRegressionTests</code></example>
public sealed class MetricsPauseRegressionTests
{
    /// <summary>Rejects starts during a pause and durations that span an epoch change.</summary>
    /// <example><code>tests.Duration_AcrossPause_DropsOldEpochOnly();</code></example>
    [Fact]
    public void Duration_AcrossPause_DropsOldEpochOnly()
    {
        var name = "bdk_orders_duration_" + Guid.NewGuid().ToString("N");
        var count = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) => { if (instrument.Name == name) owner.EnableMeasurementEvents(instrument); };

        listener.SetMeasurementEventCallback<double>((_, _, _, _) => Interlocked.Increment(ref count));
        listener.Start();
        using var sut = new MetricsService();
        var before = sut.StartTimestamp();
        MetricsTimestamp paused;
        using (sut.Suspend(MetricsActivity.Collection)) paused = sut.StartTimestamp();
        sut.RecordHistogramDuration(name, before);
        sut.RecordHistogramDuration(name, paused);
        count.ShouldBe(0);
        sut.RecordHistogramDuration(name, sut.StartTimestamp());
        count.ShouldBe(1);
    }

    /// <summary>Retains the newest gauge value while its observation is disabled.</summary>
    /// <example><code>tests.Gauge_UpdatedDuringPause_ExportsLatestAfterResume();</code></example>
    [Fact]
    public void Gauge_UpdatedDuringPause_ExportsLatestAfterResume()
    {
        var name = "bdk_orders_gauge_" + Guid.NewGuid().ToString("N");
        long observed = -1;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) => { if (instrument.Name == name) owner.EnableMeasurementEvents(instrument); };

        listener.SetMeasurementEventCallback<long>((_, value, _, _) => observed = value);
        listener.Start();
        using var sut = new MetricsService();
        sut.SetGauge(name, 10);
        listener.RecordObservableInstruments();
        observed.ShouldBe(10);
        using (sut.Suspend(MetricsActivity.Collection))
        {
            sut.SetGauge(name, 20);
            listener.RecordObservableInstruments();
            observed.ShouldBe(10);
        }

        listener.RecordObservableInstruments();
        observed.ShouldBe(20);
    }
}
