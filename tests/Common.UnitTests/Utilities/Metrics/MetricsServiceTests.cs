namespace BridgingIT.DevKit.Common.UnitTests.Utilities;

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Verifies recording instruments and optional metrics registration.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~MetricsServiceTests</code></example>
[Collection(ProcessWideStateTestCollection.Name)]
public class MetricsServiceTests
{
    [Fact]
    public void Track_WhenDisposed_EmitsTotalCurrentAndDurationMetrics()
    {
        using var meterFactory = new TestMeterFactory();
        using var recorder = new MetricsRecorder();
        var sut = new MetricsService(meterFactory);

        using (sut.Track("bdk_inventory_refresh", "warehouse_a"))
        {
            recorder.CounterSum("bdk_inventory_refresh_warehouse_a").ShouldBe(1);
            recorder.CounterSum("bdk_inventory_refresh_warehouse_a_current").ShouldBe(1);
        }

        recorder.CounterSum("bdk_inventory_refresh_warehouse_a_current").ShouldBe(0);
        recorder.HistogramCount("bdk_inventory_refresh_warehouse_a_duration").ShouldBe(1);
    }

    [Fact]
    public void IncrementFailure_WhenCalled_EmitsFailureMetric()
    {
        using var meterFactory = new TestMeterFactory();
        using var recorder = new MetricsRecorder();
        var sut = new MetricsService(meterFactory);

        sut.IncrementFailure("bdk_inventory_refresh", "warehouse_a");

        recorder.CounterSum("bdk_inventory_refresh_warehouse_a_failure").ShouldBe(1);
    }

    [Fact]
    public void AddCounter_WithValueAndTags_EmitsTaggedLongCounter()
    {
        using var meterFactory = new TestMeterFactory();
        using var recorder = new MetricsRecorder();
        var sut = new MetricsService(meterFactory);
        MetricTag[] tags =
        [
            new("storage.operation", "upload"),
            new("storage.outcome", "success"),
        ];

        sut.AddCounter("bdk_storage_operations", 7, tags);

        recorder.CounterSum("bdk_storage_operations").ShouldBe(7);
        recorder.LastTags("bdk_storage_operations")["storage.operation"].ShouldBe("upload");
        recorder.LastTags("bdk_storage_operations")["storage.outcome"].ShouldBe("success");
    }

    [Fact]
    public void AddUpDownCounter_WithPositiveAndNegativeValues_ReturnsToZero()
    {
        using var meterFactory = new TestMeterFactory();
        using var recorder = new MetricsRecorder();
        var sut = new MetricsService(meterFactory);

        sut.AddUpDownCounter("bdk_operations_current", 3);
        sut.AddUpDownCounter("bdk_operations_current", -3);

        recorder.CounterSum("bdk_operations_current").ShouldBe(0);
        recorder.PublicationCount("bdk_operations_current").ShouldBe(1);
    }

    [Fact]
    public void RecordHistogram_WithLongValue_PreservesValueUnitAndTags()
    {
        using var meterFactory = new TestMeterFactory();
        using var recorder = new MetricsRecorder();
        var sut = new MetricsService(meterFactory);
        MetricTag[] tags = [new("store", "reports")];

        sut.RecordHistogram("bdk_storage_bytes", 4096L, "By", tags);

        recorder.LongHistogramValues("bdk_storage_bytes").ShouldBe([4096L]);
        recorder.Unit("bdk_storage_bytes").ShouldBe("By");
        recorder.LastTags("bdk_storage_bytes")["store"].ShouldBe("reports");
    }

    [Fact]
    public void RecordHistogram_WithDoubleValue_PreservesValueAndUnit()
    {
        using var meterFactory = new TestMeterFactory();
        using var recorder = new MetricsRecorder();
        var sut = new MetricsService(meterFactory);

        sut.RecordHistogram("bdk_operation_duration", 12.5D, "ms");

        recorder.DoubleHistogramValues("bdk_operation_duration").ShouldBe([12.5D]);
        recorder.Unit("bdk_operation_duration").ShouldBe("ms");
    }

    [Fact]
    public void RecordHistogramDuration_WithTimestamp_EmitsMilliseconds()
    {
        using var meterFactory = new TestMeterFactory();
        using var recorder = new MetricsRecorder();
        var sut = new MetricsService(meterFactory);
        var started = sut.StartTimestamp();

        sut.RecordHistogramDuration("bdk_operation_duration", started);

        recorder.HistogramCount("bdk_operation_duration").ShouldBe(1);
        recorder.DoubleHistogramValues("bdk_operation_duration").Single().ShouldBeGreaterThanOrEqualTo(0D);
        recorder.Unit("bdk_operation_duration").ShouldBe("ms");
    }

    [Fact]
    public void AddCounter_WhenCalledConcurrently_ReusesOneInstrument()
    {
        using var meterFactory = new TestMeterFactory();
        using var recorder = new MetricsRecorder();
        var sut = new MetricsService(meterFactory);

        Parallel.For(0, 1000, _ => sut.AddCounter("bdk_concurrent_operations"));

        recorder.CounterSum("bdk_concurrent_operations").ShouldBe(1000);
        recorder.PublicationCount("bdk_concurrent_operations").ShouldBe(1);
    }

    [Fact]
    public void RecordHistogram_WhenNameIsAlreadyCounter_IgnoresConflictingInstrument()
    {
        using var meterFactory = new TestMeterFactory();
        using var recorder = new MetricsRecorder();
        var sut = new MetricsService(meterFactory);

        sut.AddCounter("bdk_conflicting_series");
        sut.RecordHistogram("bdk_conflicting_series", 42D, "ms");

        recorder.CounterSum("bdk_conflicting_series").ShouldBe(1);
        recorder.HistogramCount("bdk_conflicting_series").ShouldBe(0);
        recorder.PublicationCount("bdk_conflicting_series").ShouldBe(1);
    }

    [Fact]
    public void AddCounter_WhenListenerThrows_DoesNotThrow()
    {
        using var meterFactory = new TestMeterFactory();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, currentListener) =>
        {
            if (instrument.Meter.Name == Metrics.MeterName)
            {
                currentListener.EnableMeasurementEvents(instrument);
            }
        };

        listener.SetMeasurementEventCallback<long>((_, _, _, _) => throw new InvalidOperationException("listener failure"));
        listener.Start();
        var sut = new MetricsService(meterFactory);

        var exception = Record.Exception(() => sut.AddCounter("bdk_listener_failure"));

        exception.ShouldBeNull();
    }

    [Fact]
    public void Constructor_WhenMeterFactoryThrows_CreatesNoOpService()
    {
        var sut = new MetricsService(new ThrowingMeterFactory());

        var exception = Record.Exception(() =>
        {
            sut.AddCounter("bdk_ignored");
            sut.AddUpDownCounter("bdk_ignored_current", 1);
            sut.RecordHistogram("bdk_ignored_duration", 1D, "ms");
        });

        exception.ShouldBeNull();
    }

    [Fact]
    public void Track_WhenDisposedTwice_EmitsCompletionOnce()
    {
        using var meterFactory = new TestMeterFactory();
        using var recorder = new MetricsRecorder();
        var sut = new MetricsService(meterFactory);
        var scope = sut.Track("bdk_idempotent_operation");

        scope.Dispose();
        scope.Dispose();

        recorder.CounterSum("bdk_idempotent_operation").ShouldBe(1);
        recorder.CounterSum("bdk_idempotent_operation_current").ShouldBe(0);
        recorder.HistogramCount("bdk_idempotent_operation_duration").ShouldBe(1);
    }

    [Fact]
    public void SetGauge_WhenValueChanges_ExposesLatestValueFromOneInstrument()
    {
        using var meterFactory = new TestMeterFactory();
        using var recorder = new MetricsRecorder();
        var sut = new MetricsService(meterFactory);

        sut.SetGauge("bdk_queue_depth", 1);
        sut.SetGauge("bdk_queue_depth", 4);
        recorder.CollectObservableInstruments();

        recorder.CounterValues("bdk_queue_depth").ShouldBe([4L]);
        recorder.PublicationCount("bdk_queue_depth").ShouldBe(1);
    }

    [Fact]
    public void AddCounter_WithBlankTagName_IgnoresInvalidTag()
    {
        using var meterFactory = new TestMeterFactory();
        using var recorder = new MetricsRecorder();
        var sut = new MetricsService(meterFactory);
        MetricTag[] tags = [new(" ", "bdk_ignored"), new("operation", "read")];

        sut.AddCounter("bdk_tag_validation", tags: tags);

        var recorded = recorder.LastTags("bdk_tag_validation");
        recorded["operation"].ShouldBe("read"); recorded.ContainsKey(" ").ShouldBeFalse();
        recorded["node_id"].ShouldBe(new NodeIdentityProvider().GetCurrent().NodeId); recorded["run_id"].ShouldBe(new NodeIdentityProvider().GetCurrent().RunId.ToString("N"));
    }

    [Fact]
    public void Dispose_WhenCalledRepeatedly_MakesOwnedServiceNoOp()
    {
        using var recorder = new MetricsRecorder();
        var sut = new MetricsService();

        sut.AddCounter("bdk_before_dispose");
        sut.Dispose();
        sut.Dispose();

        var exception = Record.Exception(() => sut.AddCounter("bdk_after_dispose"));

        exception.ShouldBeNull();
        recorder.CounterSum("bdk_before_dispose").ShouldBe(1);
        recorder.CounterSum("bdk_after_dispose").ShouldBe(0);
    }

    [Fact]
    public void AddMetrics_WhenEnabled_RegistersSingletonMetricsService()
    {
        var services = new ServiceCollection();
        services.AddMetrics(options => options.Enabled());
        using var provider = services.BuildServiceProvider();

        var first = provider.GetRequiredService<IMetricsService>();
        var second = provider.GetRequiredService<IMetricsService>();

        first.ShouldBeOfType<MetricsService>();
        second.ShouldBeSameAs(first);
    }

    /// <summary>Disabled startup keeps the shared service available for runtime activation.</summary>
    /// <example><code>tests.AddMetrics_WhenDisabled_RegistersPausedMetricsService();</code></example>
    [Fact]
    public void AddMetrics_WhenDisabled_RegistersPausedMetricsService()
    {
        var services = new ServiceCollection();
        services.AddMetrics(options => options.Enabled(false));
        using var provider = services.BuildServiceProvider();

        var sut = provider.GetRequiredService<IMetricsService>();
        sut.IsCollectionEnabled.ShouldBeFalse();
        sut.Enable(MetricsActivity.Collection);
        sut.IsCollectionEnabled.ShouldBeTrue();
    }

    private sealed class ThrowingMeterFactory : IMeterFactory
    {
        public Meter Create(MeterOptions options) => throw new InvalidOperationException("factory failure");

        public void Dispose()
        {
        }
    }
}
