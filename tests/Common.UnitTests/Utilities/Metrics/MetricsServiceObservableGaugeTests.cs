// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities;

using System.Diagnostics.Metrics;

/// <summary>Verifies observable gauge precision, observer disposal, and fault isolation.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~MetricsServiceObservableGaugeTests</code></example>
[Collection(ProcessWideStateTestCollection.Name)]
public sealed class MetricsServiceObservableGaugeTests
{
    /// <summary>Does not let repeated disposal of an old registration remove a replacement using the same delegate.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Dispose_ReusedCallback_PreservesReplacement</code></example>
    [Fact]
    public void Dispose_ReusedCallback_PreservesReplacement()
    {
        using var sut = new MetricsService();
        using var listener = new MeterListener();
        var measurements = new List<double>();
        listener.InstrumentPublished = (instrument, meter) => { if (instrument.Name == "bdk_usage_test_reused") meter.EnableMeasurementEvents(instrument); };

        listener.SetMeasurementEventCallback<double>((_, value, _, _) => measurements.Add(value));
        listener.Start();
        Func<IEnumerable<MetricGaugeMeasurement>> callback = () => [new(42)];
        using var original = sut.RegisterObservableGauge("bdk_usage_test_reused", callback);
        original.Dispose();
        using var replacement = sut.RegisterObservableGauge("bdk_usage_test_reused", callback);

        original.Dispose();
        listener.RecordObservableInstruments();

        measurements.ShouldBe([42d]);
    }

    /// <summary>Verifies observe tags fractions disposal and failures are isolated.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Observe_TagsFractionsDisposalAndFailures_AreIsolated</code></example>
    [Fact]
    public void Observe_TagsFractionsDisposalAndFailures_AreIsolated()
    {
        using var sut = new MetricsService();
        using var listener = new MeterListener();
        var measurements = new List<(string Name, double Value, KeyValuePair<string, object>[] Tags)>();
        var names = new List<string>();
        listener.InstrumentPublished = (instrument, meter) => { if (instrument.Meter.Name == Metrics.MeterName) { meter.EnableMeasurementEvents(instrument); names.Add(instrument.Name); } };

        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => measurements.Add((instrument.Name, value, tags.ToArray())));
        listener.Start();
        MetricTag[] input = [new("scope_kind", "feature")];
        var observation = new MetricGaugeMeasurement(0.125, input);
        input[0] = new("container", "never-export");
        using var registration = sut.RegisterObservableGauge("bdk_usage_test_ratio", () => [observation]);
        using var broken = sut.RegisterObservableGauge("bdk_usage_test_broken", () => throw new InvalidOperationException());
        listener.RecordObservableInstruments();
        measurements.Single().Value.ShouldBe(0.125);
        measurements.Single().Tags.Single(tag => tag.Key == "scope_kind").Value.ShouldBe("feature");
        measurements.Single().Tags.ShouldContain(tag => tag.Key == "node_id");
        measurements.Single().Tags.ShouldContain(tag => tag.Key == "run_id");
        registration.Dispose();
        measurements.Clear();
        listener.RecordObservableInstruments();
        measurements.ShouldBeEmpty();
        using var renewed = sut.RegisterObservableGauge("bdk_usage_test_ratio", () => [new(0.5)]);
        listener.RecordObservableInstruments();
        measurements.Single().Value.ShouldBe(0.5);
        names.Count(name => name == "bdk_usage_test_ratio").ShouldBe(1);
    }

    /// <summary>Verifies register conflicting definition preserves long gauge precision.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Register_ConflictingDefinition_PreservesLongGaugePrecision</code></example>
    [Fact]
    public void Register_ConflictingDefinition_PreservesLongGaugePrecision()
    {
        using var sut = new MetricsService();
        using var listener = new MeterListener();
        var value = 0L;
        listener.InstrumentPublished = (instrument, meter) => { if (instrument.Name == "bdk_usage_test_long") meter.EnableMeasurementEvents(instrument); };

        listener.SetMeasurementEventCallback<long>((_, measurement, _, _) => value = measurement);
        listener.Start();
        sut.SetGauge("bdk_usage_test_long", long.MaxValue);
        using var conflict = sut.RegisterObservableGauge("bdk_usage_test_long", () => [new(1.25)], "By");
        listener.RecordObservableInstruments();
        value.ShouldBe(long.MaxValue);
    }
}
