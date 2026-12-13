// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Metrics;

using System.Diagnostics.Metrics;
using BridgingIT.DevKit.Presentation.Web;

/// <summary>Checks that external database gauges have no second recording path through App metrics.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~DatabaseMetricsPublisherTests</code></example>
public sealed class DatabaseMetricsPublisherTests
{
    /// <summary>Only the external listener polls the supported database and instance instruments.</summary>
    /// <example><code>tests.Capture_DatabaseGauges_PollsOnlyFromExternalListener();</code></example>
    [Fact]
    public void Capture_DatabaseGauges_PollsOnlyFromExternalListener()
    {
        // Arrange
        using var meter = new Meter(BridgingIT.DevKit.Common.Metrics.MeterName);
        using var sut = new MetricsSnapshotService();
        var calls = 0;
        var gauges = (from provider in new[] { "sqlserver", "postgres", "sqlite" }
                      from scope in new[] { "database", "instance" }
                      from definition in DatabaseMetricCatalog.GetDefinitions(provider, scope)
                      select definition).DistinctBy(definition => definition.InstrumentName)
            .Select(definition => meter.CreateObservableGauge(definition.InstrumentName, () => { calls++; return 42d; }, definition.Unit))
            .ToArray();
        using var listener = new MeterListener();
        var observed = new List<string>();
        listener.InstrumentPublished = (instrument, external) =>
        {
            if (ReferenceEquals(instrument.Meter, meter)) external.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((instrument, _, _, _) => observed.Add(instrument.Name));
        listener.Start();

        // Act
        var snapshot = sut.GetSnapshot();
        var observations = sut.Capture(DateTimeOffset.UtcNow);

        // Assert
        calls.ShouldBe(0);
        snapshot.AvailableMetrics.ShouldNotContain(metric => DatabaseMetricCatalog.IsInstrument(metric.Name));
        observations.ShouldNotContain(item => DatabaseMetricCatalog.IsInstrument(item.MetricName));
        listener.RecordObservableInstruments();
        calls.ShouldBe(gauges.Length);
        observed.ShouldNotBeEmpty();
        observed.Order().ShouldBe(gauges.Select(gauge => gauge.Name).Order());
    }
}
