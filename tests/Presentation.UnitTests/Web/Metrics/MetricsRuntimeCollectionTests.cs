// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Metrics;

using System.Text.Json;
using BridgingIT.DevKit.Presentation.Web;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Time.Testing;

/// <summary>Verifies paused listeners, chart gaps, and request boundaries.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~MetricsRuntimeCollectionTests</code></example>
public sealed class MetricsRuntimeCollectionTests
{
    /// <summary>Paused measurements cannot enter retained app aggregates.</summary>
    /// <example><code>tests.Disable_Collection_FreezesAppAggregates();</code></example>
    [Fact]
    public void Disable_Collection_FreezesAppAggregates()
    {
        var control = new MetricsControl(new(), new());
        using var sut = new MetricsSnapshotService(control);
        using var service = new MetricsService(control: control);
        var name = "bdk_jobs_runtime_" + Guid.NewGuid().ToString("N");
        service.AddCounter(name, 2);
        control.Disable(MetricsActivity.Collection);
        service.AddCounter(name, 20);
        sut.GetSnapshot().Features["jobs"].Counters[name].ShouldBe(2);
        control.Enable(MetricsActivity.Collection);
        service.AddCounter(name, 3);
        sut.GetSnapshot().Features["jobs"].Counters[name].ShouldBe(5);
    }

    /// <summary>Paused chart intervals are absent and resume without fabricated zero observations.</summary>
    /// <example><code>tests.Suspend_ChartIntervals_ResumesWithGap();</code></example>
    [Fact]
    public void Suspend_ChartIntervals_ResumesWithGap()
    {
        var clock = new FakeTimeProvider();
        var start = clock.GetUtcNow();
        var control = new MetricsControl(new(), new(), clock);
        var name = "bdk_jobs_runtime_history_" + Guid.NewGuid().ToString("N");
        using var service = new MetricsService(control: control);
        using var sut = new DashboardMetricsHistory([new(name, "Items")], clock, "jobs", control);
        service.AddCounter(name);
        clock.Advance(TimeSpan.FromSeconds(1));
        using (control.Suspend(MetricsActivity.Collection))
        {
            service.AddCounter(name, 99);
            clock.Advance(TimeSpan.FromSeconds(4));
        }

        service.AddCounter(name, 2);
        clock.Advance(TimeSpan.FromSeconds(1));
        var samples = JsonSerializer.SerializeToElement(sut.Snapshot()).GetProperty("samples").EnumerateArray().ToArray();
        samples.Any(point => point.TryGetProperty("__gap", out _)).ShouldBeTrue();
        var actual = samples.Where(point => !point.TryGetProperty("__gap", out _)).ToArray();
        actual.Select(point => point.GetProperty("at").GetDateTimeOffset()).ShouldBe([start.AddSeconds(1), start.AddSeconds(6)]);
        actual[^1].GetProperty("values").GetProperty(name).GetDouble().ShouldBe(2);
    }

    /// <summary>A request crossing a pause releases concurrency without recording a misleading duration.</summary>
    /// <example><code>tests.CompleteRequest_AcrossPause_BalancesConcurrency();</code></example>
    [Fact]
    public void CompleteRequest_AcrossPause_BalancesConcurrency()
    {
        var clock = new FakeTimeProvider();
        var control = new MetricsControl(new(), new(), clock);
        var health = new MetricsHealthRegistry(control, new(), new(), clock);
        using var sut = new AspNetMetricsTracker(control, health);
        sut.TryBeginRequest(out var version).ShouldBeTrue();
        clock.Advance(TimeSpan.FromSeconds(2));
        using (control.Suspend())
        {
            sut.TryBeginRequest(out _).ShouldBeFalse();
            clock.Advance(TimeSpan.FromSeconds(10));
        }

        sut.CompleteRequest("GET", "/invoices", 200, 12000, DateTimeOffset.UtcNow, version);
        var snapshot = sut.CreateSnapshot(DateTimeOffset.UtcNow.AddMinutes(-1));
        snapshot.ActiveRequests.ShouldBe(0);
        snapshot.TotalLatencyMs.ShouldBe(0);
        snapshot.MeasurementSeconds.ShouldBe(2);
        sut.CreateRouteSnapshot(DateTimeOffset.UtcNow).Routes.ShouldBeEmpty();
        health.Snapshot().Recordings.ShouldBeEmpty();
    }

    /// <summary>Recorded failures describe the operation while the recording itself succeeds once.</summary>
    /// <example><code>tests.CompleteRequest_Http500AndBusinessFailure_RecordSuccessfulActivity();</code></example>
    [Fact]
    public void CompleteRequest_Http500AndBusinessFailure_RecordSuccessfulActivity()
    {
        var clock = new FakeTimeProvider();
        var control = new MetricsControl(new(), new(), clock);
        var health = new MetricsHealthRegistry(control, new(), new(), clock);
        using var sut = new AspNetMetricsTracker(control, health);
        using var service = new MetricsService(control: control, health: health);
        var started = clock.GetUtcNow();
        var receipt = sut.BeginRequest();
        service.IncrementFailure("jobs_execute");
        sut.CompleteRequest("GET", "/invoices", 500, 33, started, receipt);
        sut.CompleteRequest("GET", "/orders", 200, 8, started, sut.BeginRequest());

        clock.Advance(TimeSpan.FromHours(1));
        sut.CompleteRequest("GET", "/duplicate", 500, 4, clock.GetUtcNow(), receipt);
        sut.CreateSnapshot(started).FailedRequests.ShouldBe(1);
        sut.CreateRouteSnapshot(started).Routes.Count.ShouldBe(2);

        var recordings = health.Snapshot().Recordings;
        recordings.Select(x => x.Feature).Order().ShouldBe(["http", "jobs"]);
        recordings.All(x => x.FailureCount == 0 && x.LastSuccessAtUtc == started).ShouldBeTrue();
    }

    /// <summary>A tracker exception propagates unchanged and consumes the receipt exactly once.</summary>
    /// <example><code>tests.CompleteRequest_TrackingFailure_PropagatesOnce();</code></example>
    [Fact]
    public void CompleteRequest_TrackingFailure_PropagatesOnce()
    {
        var control = new MetricsControl(new(), new());
        var health = new MetricsHealthRegistry(control, new(), new());
        var trackerControl = Substitute.For<IMetricsControl>();
        trackerControl.GetState().Returns(control.GetState());
        using var sut = new AspNetMetricsTracker(trackerControl, health);
        var receipt = sut.BeginRequest();
        var error = new InvalidOperationException("private detail");
        trackerControl.GetState().Returns(_ => throw error);

        Should.Throw<InvalidOperationException>(() =>
            sut.CompleteRequest("GET", "/invoices", 404, 5, DateTimeOffset.UtcNow, receipt)).ShouldBeSameAs(error);
        sut.CompleteRequest("GET", "/invoices", 404, 5, DateTimeOffset.UtcNow, receipt);

        var activity = health.Snapshot().Recordings.Single();
        activity.Feature.ShouldBe("http");
        activity.LastFailureReason.ShouldBe("recording-failed");
        activity.FailureCount.ShouldBe(1);
    }

    /// <summary>Custom dashboard reads keep their HTTP totals but cannot signal fresh application activity.</summary>
    /// <example><code>await tests.Invoke_DashboardRequest_PreservesOnlyRequestTotals();</code></example>
    [Fact]
    public async Task Invoke_DashboardRequest_PreservesOnlyRequestTotals()
    {
        var control = new MetricsControl(new(), new());
        var health = new MetricsHealthRegistry(control, new(), new());
        using var tracker = new AspNetMetricsTracker(control, health);
        var dashboard = new DashboardEndpointsOptions { GroupPath = "/custom" };
        var sut = new RequestMetricsMiddleware(_ => Task.CompletedTask, tracker, new(), dashboard);
        var context = new DefaultHttpContext();
        context.Request.Path = "/custom/metrics/health";

        await sut.Invoke(context);

        tracker.CreateSnapshot(DateTimeOffset.UtcNow).TotalRequests.ShouldBe(1);
        health.Snapshot().Recordings.ShouldBeEmpty();
        context.Request.Path = "/custom-orders";
        await sut.Invoke(context);
        health.Snapshot().Recordings.Single().Feature.ShouldBe("http");
    }
}
