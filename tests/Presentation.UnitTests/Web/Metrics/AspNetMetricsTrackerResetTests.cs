// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Metrics;

using BridgingIT.DevKit.Presentation.Web;

/// <summary>Verifies HTTP metric resets retain in-flight request accounting and release route history.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~AspNetMetricsTrackerResetTests</code></example>
public class AspNetMetricsTrackerResetTests
{
    /// <summary>A request that completes after a reset has a matching started count and cannot make active work negative.</summary>
    /// <example><code>tracker.Clear(); tracker.CompleteRequest("GET", "/orders", 200, 40, DateTimeOffset.UtcNow, inFlight);</code></example>
    [Fact]
    public void Clear_InFlightRequest_PreservesCurrentWorkAndResetsCompletedTotals()
    {
        using var sut = new AspNetMetricsTracker();
        var started = DateTimeOffset.UtcNow.AddHours(-1);
        var old = sut.BeginRequest();
        sut.CompleteRequest("GET", "/old", 500, 100, DateTimeOffset.UtcNow, old);
        var inFlight = sut.BeginRequest();

        sut.Clear();
        var cleared = sut.CreateSnapshot(started);

        cleared.TotalRequests.ShouldBe(1);
        cleared.ActiveRequests.ShouldBe(1);
        cleared.MaxObservedConcurrentRequests.ShouldBe(1);
        cleared.FailedRequests.ShouldBe(0);
        cleared.TotalLatencyMs.ShouldBe(0);
        cleared.Status5xx.ShouldBe(0);
        cleared.LastRequestAtUtc.ShouldBeNull();
        sut.CreateRouteSnapshot(started).Routes.ShouldBeEmpty();
        sut.CompleteRequest("GET", "/orders", 200, 40, DateTimeOffset.UtcNow, inFlight);
        var resumed = sut.CreateSnapshot(started);
        resumed.TotalRequests.ShouldBe(1);
        resumed.ActiveRequests.ShouldBe(0);
        resumed.Status2xx.ShouldBe(1);
        resumed.AverageLatencyMs.ShouldBe(40);
        resumed.RequestsPerMinute.ShouldBeGreaterThan(1);
        sut.CreateRouteSnapshot(started).Routes.Single().Route.ShouldBe("/orders");
    }

    /// <summary>Resets can run alongside concurrent request recording without losing active-work balance.</summary>
    /// <example><code>await Task.WhenAll(requests, resets);</code></example>
    [Fact]
    public async Task Clear_ConcurrentRequests_KeepsTrackingBalanced()
    {
        using var sut = new AspNetMetricsTracker();
        var started = DateTimeOffset.UtcNow.AddMinutes(-1);
        await Task.WhenAll(
            Task.Run(() => Parallel.For(0, 1000, _ =>
            {
                var receipt = sut.BeginRequest();
                sut.CompleteRequest("GET", "/orders", 200, 1, DateTimeOffset.UtcNow, receipt);
            })),
            Task.Run(() => Parallel.For(0, 100, _ => sut.Clear())));

        sut.CreateSnapshot(started).ActiveRequests.ShouldBe(0);
        sut.Clear();
        var cleared = sut.CreateSnapshot(started);
        cleared.TotalRequests.ShouldBe(0);
        cleared.TrackedRouteCount.ShouldBe(0);
        var current = sut.BeginRequest();
        sut.CompleteRequest("GET", "/new", 200, 2, DateTimeOffset.UtcNow, current);
        var resumed = sut.CreateSnapshot(started);
        resumed.TotalRequests.ShouldBe(1);
        resumed.Status2xx.ShouldBe(1);
        resumed.ActiveRequests.ShouldBe(0);
    }
}
