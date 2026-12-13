// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Metrics;

using System.Text.Json;
using BridgingIT.DevKit.Presentation.Web;
using BridgingIT.DevKit.Presentation.Web.Dashboard;

/// <summary>Checks request pairing and missing single-second history points.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~MetricsAdmissionRegressionTests</code></example>
public sealed class MetricsAdmissionRegressionTests
{
    /// <summary>A rejected or duplicate completion cannot consume another request's reservation.</summary>
    /// <example><code>tests.CompleteRequest_RejectedOrDuplicate_PreservesOtherReservations();</code></example>
    [Fact]
    public void CompleteRequest_RejectedOrDuplicate_PreservesOtherReservations()
    {
        var control = new MetricsControl(new(), new());
        using var sut = new AspNetMetricsTracker(control);
        AspNetRequestAdmission rejected;
        using (control.Suspend(MetricsActivity.Collection)) rejected = sut.BeginRequest();
        var accepted = sut.BeginRequest();
        sut.CompleteRequest("GET", "/orders", 200, 1, DateTimeOffset.UtcNow, rejected);
        sut.CreateSnapshot(DateTimeOffset.UtcNow.AddMinutes(-1)).ActiveRequests.ShouldBe(1);
        sut.CompleteRequest("GET", "/orders", 200, 10, DateTimeOffset.UtcNow, accepted);
        sut.CompleteRequest("GET", "/orders", 500, 100, DateTimeOffset.UtcNow, accepted);
        var snapshot = sut.CreateSnapshot(DateTimeOffset.UtcNow.AddMinutes(-1));
        snapshot.ActiveRequests.ShouldBe(0);
        snapshot.TotalRequests.ShouldBe(1);
        snapshot.Status2xx.ShouldBe(1);
        snapshot.FailedRequests.ShouldBe(0);
    }

    /// <summary>A single missing one-second observation breaks the rendered chart line.</summary>
    /// <example><code>tests.WithGaps_OneMissingSecond_InsertsNullMarker();</code></example>
    [Fact]
    public void WithGaps_OneMissingSecond_InsertsNullMarker()
    {
        var at = DateTimeOffset.UtcNow;
        var samples = MetricsStorageHistory.WithGaps(new[] { new { At = at, Value = 1 }, new { At = at.AddSeconds(2), Value = 2 } });
        samples.Length.ShouldBe(3);
        samples[1].GetProperty("__gap").GetBoolean().ShouldBeTrue();
        samples[1].GetProperty("value").ValueKind.ShouldBe(JsonValueKind.Null);
    }
}
