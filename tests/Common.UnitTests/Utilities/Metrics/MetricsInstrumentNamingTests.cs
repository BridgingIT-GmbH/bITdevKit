// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities;

/// <summary>Verifies canonical instrument names across the shared naming and recording APIs.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~MetricsInstrumentNamingTests</code></example>
[Collection(ProcessWideStateTestCollection.Name)]
public sealed class MetricsInstrumentNamingTests
{
    /// <summary>Applies one DevKit prefix and replaces name separators with underscores.</summary>
    /// <example><code>Metrics.NormalizeName("documentstorage.bytes_per_second");</code></example>
    [Theory]
    [InlineData("documentstorage.bytes_per_second", "bdk_documentstorage_bytes_per_second")]
    [InlineData("bdk_documentstorage_bytes_per_second", "bdk_documentstorage_bytes_per_second")]
    [InlineData("BDK.DocumentStorage.Bytes_Per_Second", "bdk_documentstorage_bytes_per_second")]
    [InlineData(" documentstorage--bytes__per_second ", "bdk_documentstorage_bytes_per_second")]
    [InlineData("bdk.storagepermalinks.operations", "bdk_storagepermalinks_operations")]
    [InlineData("jobs executions", "bdk_jobs_executions")]
    public void NormalizeName_WithMixedSeparators_ReturnsCanonicalName(string name, string expected)
    {
        var result = Metrics.NormalizeName(name);

        result.ShouldBe(expected);
        Metrics.NormalizeName(result).ShouldBe(result);
    }

    /// <summary>Retains the original canonical string to avoid allocations on repeated recording.</summary>
    /// <example><code>var name = Metrics.NormalizeName("bdk_jobs_executions");</code></example>
    [Fact]
    public void NormalizeName_WithCanonicalName_ReusesInput()
    {
        var name = "bdk_documentstorage_bytes_per_second";

        var result = Metrics.NormalizeName(name);

        ReferenceEquals(result, name).ShouldBeTrue();
    }

    /// <summary>Keeps composed series and suffix helpers in the same instrument namespace.</summary>
    /// <example><code>Metrics.Series("bdk_documentstorage", "bytes_per_second");</code></example>
    [Fact]
    public void Series_WithPartsAndSuffixes_UsesOnePrefix()
    {
        Metrics.Series("documentstorage", "bytes_per_second").ShouldBe("bdk_documentstorage_bytes_per_second");
        Metrics.Series("bdk_documentstorage", "bytes_per_second").ShouldBe("bdk_documentstorage_bytes_per_second");
        Metrics.FailureSeries("jobs.execute").ShouldBe("bdk_jobs_execute_failure");
        Metrics.CurrentSeries("jobs.execute").ShouldBe("bdk_jobs_execute_current");
        Metrics.DurationSeries("jobs.execute").ShouldBe("bdk_jobs_execute_duration");
    }

    /// <summary>Normalizes every direct recording API before it publishes an instrument.</summary>
    /// <example><code>suite.RecordingApi_WithMixedName_PublishesCanonicalInstrument("counter");</code></example>
    [Theory]
    [InlineData("counter")]
    [InlineData("current")]
    [InlineData("long_histogram")]
    [InlineData("double_histogram")]
    [InlineData("duration")]
    [InlineData("gauge")]
    [InlineData("observable_gauge")]
    [InlineData("scope")]
    public void RecordingApi_WithMixedName_PublishesCanonicalInstrument(string api)
    {
        using var recorder = new MetricsRecorder();
        using var sut = new MetricsService();
        const string Input = " Naming.Feature-Measurement ";
        const string Expected = "bdk_naming_feature_measurement";
        using var registration = api == "observable_gauge" ? sut.RegisterObservableGauge(Input, () => [new(2)]) : null;

        switch (api)
        {
            case "counter": sut.AddCounter(Input); break;
            case "current": sut.AddUpDownCounter(Input, 1); break;
            case "long_histogram": sut.RecordHistogram(Input, 1L); break;
            case "double_histogram": sut.RecordHistogram(Input, 1d); break;
            case "duration": sut.RecordHistogramDuration(Input, sut.StartTimestamp()); break;
            case "gauge": sut.SetGauge(Input, 1); break;
            case "scope": sut.Track(Input).Dispose(); break;
        }

        recorder.CollectObservableInstruments();
        recorder.PublicationCount(Expected).ShouldBe(1);
        recorder.PublicationCount(Input).ShouldBe(0);
    }

    /// <summary>Shares the same instrument definition for equivalent raw and canonical names.</summary>
    /// <example><code>sut.AddCounter("DocumentStorage.Bytes_Per_Second");</code></example>
    [Fact]
    public void AddCounter_WithEquivalentNames_ReusesCanonicalInstrument()
    {
        using var recorder = new MetricsRecorder();
        using var sut = new MetricsService();

        sut.AddCounter("DocumentStorage.Bytes_Per_Second", 2);
        sut.AddCounter("bdk_documentstorage_bytes_per_second", 3);

        recorder.CounterSum("bdk_documentstorage_bytes_per_second").ShouldBe(5);
        recorder.PublicationCount("bdk_documentstorage_bytes_per_second").ShouldBe(1);
        recorder.PublicationCount("DocumentStorage.Bytes_Per_Second").ShouldBe(0);
    }
}
