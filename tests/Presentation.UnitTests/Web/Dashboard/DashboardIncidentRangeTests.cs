// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Dashboard;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Http;

/// <summary>Exercises the public URL contract for shared chart and incident selection.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~DashboardIncidentRangeTests</code></example>
[UnitTest("Presentation")]
public sealed class DashboardIncidentRangeTests
{
    /// <summary>Checks the full escaped wire size and a well formed fallback without a partial trace.</summary>
    /// <example><code>suite.Payload_EnforcesUtf8Limit();</code></example>
    [Fact]
    public void Payload_EnforcesUtf8Limit()
    {
        var full = DashboardIncidentPayload.Serialize(new string('a', 4194302), () => throw new InvalidOperationException());
        full.Length.ShouldBe(4194304);
        var sut = DashboardIncidentPayload.Serialize(new { label = new string('<', 800000) }, () => new { Complete = false });
        System.Text.Encoding.UTF8.GetString(sut).ShouldBe("""{"complete":false}""");
    }

    /// <summary>Checks equivalent offset inputs and the exclusive edge of a one-millisecond zoom.</summary>
    /// <example><code>suite.Range_RoundTripsAtMillisecondPrecision();</code></example>
    [Fact]
    public void Range_RoundTripsAtMillisecondPrecision()
    {
        var sut = Read("fromUtc=2026-10-25T02:30:12.345%2B02:00&toUtc=2026-10-25T02:30:12.345%2B01:00&nodeId=worker_a&runId=00000000000000000000000000000001");
        (sut.Range.To - sut.Range.From).ShouldBe(3600000);
        Read(sut.ToRouteValues()).ShouldBe(sut);
        sut.Range.IntersectZoom(sut.Range.From - 1, sut.Range.From + 0.1).WriteQuery()
            .ShouldBe("fromUtc=2026-10-25T00:30:12.345Z&toUtc=2026-10-25T00:30:12.346Z");
        Read("fromUtc=2026-12-01T00:00&toUtc=2026-12-08T00:00").Range.Preset.ShouldBeNull();
        Should.Throw<ArgumentException>(() => sut.Range.IntersectZoom(double.NaN, 1));
    }

    /// <summary>Rolling selections advance independently from a frozen investigation.</summary>
    /// <example><code>suite.Preset_AdvancesUntilFrozen("15m", 15);</code></example>
    [Theory]
    [InlineData("15m", 15)]
    [InlineData("1h", 60)]
    [InlineData("6h", 360)]
    [InlineData("24h", 1440)]
    [InlineData("7d", 10080)]
    public void Preset_AdvancesUntilFrozen(string preset, int minutes)
    {
        var clock = new Clock();
        var sut = Read("range=" + preset + "&allNodes=true", clock);
        var pinned = sut.Freeze();
        (sut.Range.To - sut.Range.From).ShouldBe(minutes * 60000L);
        clock.Advance();
        Read(sut.ToRouteValues(), clock).Range.To.ShouldBe(sut.Range.To + 90000);
        Read(pinned.ToRouteValues(), clock).ShouldBe(pinned);
    }

    /// <summary>Rejects confusing or untrusted filters before any repository access.</summary>
    /// <example><code>suite.Selection_RejectsAmbiguousOwnersAndOrigins("range=2m");</code></example>
    [Theory]
    [InlineData("origin=https://example.invalid")]
    [InlineData("origin=jobs&origin=jobs")]
    [InlineData("runId=00000000000000000000000000000001")]
    [InlineData("nodeId=a&runId=00000000000000000000000000000000")]
    [InlineData("nodeId=a&allNodes=true")]
    [InlineData("range=14d")]
    [InlineData("range=15m&range=15m")]
    [InlineData("range=15m&fromUtc=2026-12-01T00:00")]
    [InlineData("toUtc=2026-12-01T00:00")]
    [InlineData("fromUtc=2026-12-01T00:00&toUtc=2026-12-01T00:00")]
    [InlineData("fromUtc=2026-12-02T00:00&toUtc=2026-12-01T00:00")]
    [InlineData("fromUtc=2026-12-01T00:00&toUtc=2026-12-08T00:00:00.001")]
    [InlineData("fromUtc=NaN&toUtc=Infinity")]
    public void Selection_RejectsAmbiguousOwnersAndOrigins(string query) => Should.Throw<ArgumentException>(() => Read(query));

    private static DashboardIncidentSelection Read(string query, TimeProvider clock = null)
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new("?" + query);
        return DashboardIncidentSelection.Read(context, new NodeIdentityProvider(new() { NodeId = "worker_a" }), clock ?? new Clock());
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => this.now;

        public void Advance() => this.now = this.now.AddSeconds(90);
    }
}
