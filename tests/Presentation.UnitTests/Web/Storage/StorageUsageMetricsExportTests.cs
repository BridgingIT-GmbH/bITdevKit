// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web;

using System.Diagnostics.Metrics;

/// <summary>Verifies that external telemetry keeps feature and registered-client summaries distinct.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~StorageUsageMetricsExportTests</code></example>
[Collection(ProcessWideStateTestCollection.Name)]
public sealed class StorageUsageMetricsExportTests
{
    /// <summary>Exports separate feature and client readings without replacing either value.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Export_RegisteredSummaries_KeepFeatureAndClientValuesDistinct</code></example>
    [Theory]
    [InlineData("bdk_blobstorage_usage_items")]
    [InlineData("bdk_documentstorage_usage_items")]
    [InlineData("bdk_filestorage_usage_items")]
    public void Export_RegisteredSummaries_KeepFeatureAndClientValuesDistinct(string metric)
    {
        using var service = new MetricsService();
        using var sut = new MeterListener();
        sut.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == BridgingIT.DevKit.Common.Metrics.MeterName && instrument.Name == metric)
                listener.EnableMeasurementEvents(instrument);
        };
        var feature = 0d;
        var client = 0d;
        sut.SetMeasurementEventCallback<double>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key != "scope_kind") continue;
                if (tag.Value is "feature") feature = value;
                if (tag.Value is "client") client = value;
            }
        });
        using var gauge = service.RegisterObservableGauge(metric, () => [new(100, [new("scope_kind", "feature")]), new(80, [new("scope_kind", "client"), new("client", "archive")])], "{item}");
        sut.Start();
        sut.RecordObservableInstruments();
        feature.ShouldBe(100);
        client.ShouldBe(80);
    }
}
