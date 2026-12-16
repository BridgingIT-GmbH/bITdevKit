// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities;

using System.Diagnostics.Metrics;
using BridgingIT.DevKit.Tests.Metrics;

/// <summary>Verifies feature-level recording activity without changing instrument semantics.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~MetricsRecordingHealthTests</code></example>
public sealed class MetricsRecordingHealthTests
{
    /// <summary>Dashboard aliases remain stable while unknown series stay outside the dashboard groups.</summary>
    /// <example><code>tests.Resolve_UsesExistingDashboardKeys("bdk_messages_send", "messaging");</code></example>
    [Theory]
    [InlineData("bdk_messages_send", "messaging")]
    [InlineData("bdk_messaging_receive", "messaging")]
    [InlineData("bdk_domainevents_handle", "domain")]
    [InlineData("bdk_metrics_internal", "metrics")]
    [InlineData("bdk_jobscheduling_execute", "jobscheduling")]
    [InlineData("bdk_jobs_execute", "jobs")]
    [InlineData("bdk_jobs", null)]
    [InlineData("bdk_http_custom", null)]
    [InlineData("bdk_other_custom", null)]
    public void Resolve_UsesExistingDashboardKeys(string name, string expected)
    {
        MetricsFeatureNames.Resolve(name).ShouldBe(expected);
    }

    /// <summary>Concurrent recording preserves counter totals, duration counts and conflict history through recovery and idle periods.</summary>
    /// <example><code>tests.Record_ConcurrentCalls_RecoverWithoutLosingHistory();</code></example>
    [Fact]
    public void Record_ConcurrentCalls_RecoverWithoutLosingHistory()
    {
        var clock = new MetricsTestTimeProvider();
        var control = new MetricsControl(new(), new(), clock);
        var health = new MetricsHealthRegistry(control, new(), new(), clock);
        using var measurements = new MetricsRecorder();
        using var sut = new MetricsService(control: control, health: health);
        var name = Unique("jobs");

        Parallel.For(0, 100, i =>
        {
            using var scope = sut.Track(name);
            sut.RecordHistogram(name + "_items", (long)i);
            sut.SetGauge(name + "_depth", i);
        });

        measurements.CounterSum(name).ShouldBe(100);
        measurements.CounterSum(Metrics.CurrentSeries(name)).ShouldBe(0);
        measurements.HistogramCount(Metrics.DurationSeries(name)).ShouldBe(100);
        measurements.HistogramCount(name + "_items").ShouldBe(100);
        var lastGood = clock.GetUtcNow();
        clock.Advance(TimeSpan.FromSeconds(1));
        var errorAt = clock.GetUtcNow();
        Parallel.For(0, 100, _ => sut.RecordHistogram(name, 3.5));
        var failure = health.Snapshot().Recordings.Single();
        failure.FailureCount.ShouldBe(100);
        failure.Feature.ShouldBe("jobs");
        failure.Failure.ShouldBe("definition-conflict");
        failure.LastSuccessAtUtc.ShouldBe(lastGood);

        clock.Advance(TimeSpan.FromSeconds(1));
        measurements.CollectObservableInstruments();
        health.Snapshot().Recordings.Single().ShouldBe(failure);
        sut.AddCounter(name);
        measurements.CounterSum(name).ShouldBe(101);
        var recovered = health.Snapshot().Recordings.Single();
        recovered.Failure.ShouldBeNull();
        recovered.LastFailureAtUtc.ShouldBe(errorAt);
        recovered.LastFailureReason.ShouldBe("definition-conflict");
        recovered.FailureCount.ShouldBe(100);
        recovered.LastSuccessAtUtc.ShouldBe(clock.GetUtcNow());

        clock.Advance(TimeSpan.FromDays(1));
        health.Snapshot().Recordings.Single().ShouldBe(recovered);
    }

    /// <summary>Listener exceptions are isolated and only a bounded reason survives.</summary>
    /// <example><code>tests.AddCounter_ThrowingListener_IsolatesOneFailure();</code></example>
    [Fact]
    public void AddCounter_ThrowingListener_IsolatesOneFailure()
    {
        var control = new MetricsControl(new(), new());
        var health = new MetricsHealthRegistry(control, new(), new());
        using var sut = new MetricsService(control: control, health: health);
        var name = Unique("requester");
        using (var listener = new MeterListener())
        {
            listener.InstrumentPublished = (instrument, owner) =>
            {
                if (instrument.Name == name) owner.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<long>((_, _, _, _) => throw new InvalidOperationException("private detail"));
            listener.Start();

            sut.AddCounter(name);
        }

        var failure = health.Snapshot().Recordings.Single();
        failure.LastSuccessAtUtc.ShouldBeNull();
        failure.Failure.ShouldBe("recording-failed");
        failure.LastFailureReason.ShouldBe("recording-failed");
        failure.FailureCount.ShouldBe(1);
        sut.AddCounter(name);
        health.Snapshot().Recordings.Single().Failure.ShouldBeNull();
    }

    /// <summary>A clear during instrument dispatch fences the completion from the new recording period.</summary>
    /// <example><code>tests.AddCounter_ClearDuringDispatch_DiscardsTheOldReceipt();</code></example>
    [Fact]
    public void AddCounter_ClearDuringDispatch_DiscardsTheOldReceipt()
    {
        var control = new MetricsControl(new(), new());
        var health = new MetricsHealthRegistry(control, new(), new());
        using var sut = new MetricsService(control: control, health: health);
        var name = Unique("jobs");
        sut.AddCounter(name);
        health.Snapshot().Recordings.Single().Feature.ShouldBe("jobs");
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Name == name) owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            control.AdvanceCollectionVersion();
            health.Reset();
        });
        listener.Start();

        sut.AddCounter(name);

        health.Snapshot().Recordings.ShouldBeEmpty();
    }

    /// <summary>Cleanup releases current work without claiming activity across collection version changes.</summary>
    /// <example><code>tests.Track_AcrossCollectionBoundary_OnlyBalancesCurrent(true);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Track_AcrossCollectionBoundary_OnlyBalancesCurrent(bool pause)
    {
        var clock = new MetricsTestTimeProvider();
        var control = new MetricsControl(new(), new(), clock);
        var health = new MetricsHealthRegistry(control, new(), new(), clock);
        using var measurements = new MetricsRecorder();
        using var sut = new MetricsService(control: control, health: health);
        var name = Unique("jobs");
        var scope = sut.Track(name);
        var recorded = health.Snapshot().Recordings.Single();
        clock.Advance(TimeSpan.FromSeconds(2));
        if (pause)
        {
            using var suspension = control.Suspend(MetricsActivity.Collection);
            sut.AddCounter(name);
            sut.SetGauge(Unique("notifier"), 1);
            sut.AddUpDownCounter(Unique("requester"), 1);
        }
        else
        {
            control.AdvanceCollectionVersion();
        }

        scope.Dispose();

        measurements.CounterSum(Metrics.CurrentSeries(name)).ShouldBe(0);
        measurements.CounterSum(name).ShouldBe(1);
        measurements.HistogramCount(Metrics.DurationSeries(name)).ShouldBe(0);
        health.Snapshot().Recordings.Single().ShouldBe(recorded);
    }

    /// <summary>Only fixed feature slots can be occupied, regardless of tag or instrument cardinality.</summary>
    /// <example><code>tests.Record_DistinctTagsAndInternalDiagnostics_RemainBounded();</code></example>
    [Fact]
    public void Record_DistinctTagsAndInternalDiagnostics_RemainBounded()
    {
        var control = new MetricsControl(new(), new());
        var health = new MetricsHealthRegistry(control, new(), new());
        using var sut = new MetricsService(control: control, health: health);
        using var suspension = control.Suspend(MetricsActivity.Storage);
        var names = new[]
        {
            Unique("messages"), Unique("messaging"), Unique("filestorage"), Unique("other"), Unique("http"),
            Unique("secrets"), Unique("certificates"), Unique("access_tokens"), Unique("httpclients")
        };
        var diagnostic = Unique("metrics");
        sut.AddCounter(diagnostic);
        sut.RecordHistogram(diagnostic, 4L);

        for (var i = 0; i < 100_000; i++)
        {
            sut.AddCounter(names[i % names.Length], tags: [new("id", i)]);
        }

        sut.Dispose();
        sut.AddCounter(Unique("notifier"));
        MetricsFeatureNames.RecordingFeatures.Count.ShouldBe(22);
        var recordings = health.Snapshot().Recordings;
        recordings.Select(r => r.Feature).Order().ShouldBe(["access_tokens", "certificates", "custom", "filestorage", "httpclients", "messaging", "secrets"]);
        recordings.All(r => r.LastSuccessAtUtc.HasValue && r.FailureCount == 0).ShouldBeTrue();
    }

    private static string Unique(string family) => $"bdk_{family}_health_{Guid.NewGuid():N}";
}
