// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Dashboard;

using System.Net;
using BridgingIT.DevKit.Application.Utilities;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation;
using BridgingIT.DevKit.Presentation.Web;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using BridgingIT.DevKit.Presentation.Web.Logging.Dashboard;
using BridgingIT.DevKit.Presentation.Web.Profiling.Dashboard;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Events;

/// <summary>Checks exact incident links across independently filtered dashboard pages.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~DashboardIncidentLinkTests</code></example>
[UnitTest("Presentation")]
public sealed class DashboardIncidentLinkTests
{
    private const string Bounds = "fromUtc=2026-12-10T09:30:45.123Z&toUtc=2026-12-10T09:30:45.124Z";
    private const string Owner = "nodeId=worker_a&runId=0123456789abcdef0123456789abcdef";

    /// <summary>Checks that list, detail, related log, statistics and export queries all use the enriched run and exact bounds.</summary>
    /// <example><code>await suite.Incident_QueriesMatchSerilogProperties();</code></example>
    [Fact]
    public async Task Incident_QueriesMatchSerilogProperties()
    {
        var start = DateTimeOffset.Parse("2026-12-10T09:30:45.123Z", System.Globalization.CultureInfo.InvariantCulture);
        var identity = new NodeIdentityProvider().GetCurrent() with { NodeId = "worker_a", RunId = Guid.ParseExact("0123456789abcdef0123456789abcdef", "N") };
        var provider = Substitute.For<INodeIdentityProvider>();
        provider.GetCurrent().Returns(identity);
        var entry = new LogEvent(start, LogEventLevel.Error, null, MessageTemplate.Empty, []);
        new NodeIdentityEnricher(provider).Enrich(entry, null);
        var node = (string)((ScalarValue)entry.Properties["NodeId"]).Value;
        var run = (string)((ScalarValue)entry.Properties["RunId"]).Value;
        var suffix = "?incident=true&" + Bounds.Replace("Utc=", "=") + "&nodeId=" + node + "&runId=" + run;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var logs = Substitute.For<ILogEntryService, ILogEntryIncidentQueries>();
        logs.QueryAsync(Arg.Any<LogEntryQueryRequest>(), Arg.Any<CancellationToken>()).Returns(new LogEntryQueryResponse
        {
            Items = [new LogEntryModel { Id = 7, Message = "incident-match", TimeStamp = start, Level = "Error", CorrelationId = "sample-request" }]
        });
        var incidents = (ILogEntryIncidentQueries)logs;
        incidents.GetCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(true);
        incidents.GetIncidentStatisticsAsync(Arg.Any<LogEntryQueryRequest>(), Arg.Any<CancellationToken>()).Returns(new LogEntryStatisticsModel());
        builder.Services.AddSingleton(logs);
        builder.Services.AddDashboard(options => options.AllowAnonymous().WithGroupPath("/ops"));
        await using var app = builder.Build();
        app.MapEndpoints();
        await app.StartAsync();
        using var sut = app.GetTestClient();
        foreach (var path in new[] { "errors", "errors/content", "logentries", "logentries/rows", "logentries/content", "logentries/export" })
        {
            var text = await sut.GetStringAsync("/ops/" + path + suffix);
            text.Contains("incident-match", StringComparison.Ordinal).ShouldBeTrue(path);
        }

        var requests = logs.ReceivedCalls().SelectMany(call => call.GetArguments()).OfType<LogEntryQueryRequest>().ToList();
        requests.Count.ShouldBeGreaterThan(6);
        requests.ShouldContain(r => r.CorrelationId == "sample-request");
        requests.ShouldAllBe(r => r.NodeId == node && r.RunId == identity.RunId && r.StartTime == start &&
            r.EndTime == start.AddMilliseconds(1) && r.EndTimeExclusive);
        await incidents.Received().GetIncidentStatisticsAsync(Arg.Any<LogEntryQueryRequest>(), Arg.Any<CancellationToken>());
        await logs.DidNotReceive().GetStatisticsAsync(Arg.Any<DateTimeOffset?>(), Arg.Any<DateTimeOffset?>(), null, Arg.Any<CancellationToken>());
    }

    /// <summary>Checks every log read path before the legacy service receives a potentially unfiltered query.</summary>
    /// <example><code>await suite.Incident_RequiresLogCapability(false);</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Incident_RequiresLogCapability(bool capabilityOnly)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var logs = capabilityOnly ? Substitute.For<ILogEntryService, ILogEntryIncidentQueries>() : Substitute.For<ILogEntryService>();
        logs.QueryAsync(Arg.Any<LogEntryQueryRequest>(), Arg.Any<CancellationToken>()).Returns(new LogEntryQueryResponse());
        logs.GetStatisticsAsync(Arg.Any<DateTimeOffset?>(), Arg.Any<DateTimeOffset?>(), null, Arg.Any<CancellationToken>()).Returns(new LogEntryStatisticsModel());
        builder.Services.AddSingleton(logs);
        builder.Services.AddDashboard(options => options.AllowAnonymous().WithGroupPath("/ops"));
        await using var app = builder.Build();
        app.MapEndpoints();
        await app.StartAsync();
        using var sut = app.GetTestClient();
        var suffix = "?incident=true&" + Bounds.Replace("Utc=", "=") + "&" + Owner;
        foreach (var path in new[] { "errors", "errors/content", "logentries", "logentries/rows", "logentries/content", "logentries/export" })
        {
            using var unavailable = await sut.GetAsync("/ops/" + path + suffix);
            unavailable.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable, path);
            using var invalid = await sut.GetAsync("/ops/" + path + suffix + "&nodeId=other");
            invalid.StatusCode.ShouldBe(HttpStatusCode.BadRequest, path);
        }

        await logs.DidNotReceive().QueryAsync(Arg.Any<LogEntryQueryRequest>(), Arg.Any<CancellationToken>());
        using var ordinary = await sut.GetAsync("/ops/logentries/content");
        ordinary.StatusCode.ShouldBe(HttpStatusCode.OK);
        await logs.Received(1).QueryAsync(Arg.Is<LogEntryQueryRequest>(r => r.NodeId == null && !r.EndTimeExclusive), Arg.Any<CancellationToken>());
    }

    /// <summary>Confines routes to the dashboard host and applies the base path once.</summary>
    /// <example><code>suite.Paths_AreLocal();</code></example>
    [Fact]
    public void Paths_AreLocal()
    {
        var context = new DefaultHttpContext();
        context.Request.PathBase = "/ops";
        DashboardIncidentLinks.BuildTarget(context, "/observe/metrics").ShouldBe("/ops/observe/metrics");
        foreach (var url in new[] { "//foreign", "https://foreign", "/../admin", "/\\foreign", "javascript:alert()", "/root?redirect=x" })
            DashboardIncidentLinks.BuildTarget(context, url).ShouldBeNull();
        DashboardIncidentLinks.BuildReturn(context, "https://foreign").ShouldBeNull();
        DashboardIncidentLinks.BuildReturn(context, "app", "usage").ShouldBeNull();
    }

    /// <summary>Preserves the identity and exact millisecond through Logs paging and back navigation.</summary>
    /// <example><code>suite.Logs_PagingPreservesSelection();</code></example>
    [Fact]
    public void Logs_PagingPreservesSelection()
    {
        var dates = Bounds.Replace("Utc=", "=");
        var context = Context("?incident=true&level=All&" + dates + "&" + Owner + "&origin_scope=Docs%26More&returnUrl=evil");
        var sut = LogEntriesDashboard.CreateFilter(context);
        var next = LogEntriesDashboard.CreateFilter(Context(LogEntriesDashboard.BuildQuery(sut)));
        var request = LogEntriesDashboard.CreateRequest(next);
        request.NodeId.ShouldBe("worker_a");
        request.RunId.ShouldBe(Guid.Parse("0123456789abcdef0123456789abcdef"));
        request.EndTimeExclusive.ShouldBeTrue();
        request.Level.ShouldBeNull();
        (request.EndTime - request.StartTime).ShouldBe(TimeSpan.FromMilliseconds(1));
        DashboardIncidentLinks.ReturnQuery(context.Request.Query).ShouldBe(Bounds + "&" + Owner + "&scope=Docs%26More");
    }

    /// <summary>Rejects ambiguous incident identities before dispatching log or operation requests.</summary>
    /// <example><code>suite.InvalidOwner_DoesNotBroaden("nodeId=A");</code></example>
    [Theory]
    [InlineData("nodeId=A")]
    [InlineData("nodeId=worker_a&nodeId=worker_b")]
    [InlineData("runId=0123456789abcdef0123456789abcdef")]
    [InlineData("nodeId=worker_a&runId=bad")]
    public void InvalidOwner_DoesNotBroaden(string owner)
    {
        var context = Context("?incident=true&" + Bounds + "&" + owner);
        OperationProfilingDashboardQuery.Read(context.Request.Query).IsFailure.ShouldBeTrue();
        context.Request.QueryString = new QueryString(context.Request.QueryString.Value.Replace("Utc=", "="));
        Should.Throw<ArgumentException>(() => LogEntriesDashboard.CreateFilter(context));
    }

    /// <summary>Retains the HTTP route template, owner and exact overlap bounds.</summary>
    /// <example><code>suite.Requests_UseOverlap();</code></example>
    [Fact]
    public void Requests_UseOverlap()
    {
        var context = Context("?incident=true&" + Bounds + "&" + Owner + "&method=GET&route=%2Forders%2F%7Bid%7D");
        var sut = OperationProfilingDashboardQuery.Read(context.Request.Query, true).Value;
        sut.IntervalOverlap.ShouldBeTrue();
        sut.Route.ShouldBe("/orders/{id}");
        sut.HttpMethod.ShouldBe("GET");
        sut.Kind.ShouldBe("HttpRequest");
        sut.NodeId.ShouldBe("worker_a");
        (sut.ToUtc - sut.FromUtc).ShouldBe(TimeSpan.FromMilliseconds(1));
    }

    /// <summary>Keeps only overlapping sessions and actual in-window observations.</summary>
    /// <example><code>suite.Runtime_ClipsSamples();</code></example>
    [Fact]
    public void Runtime_ClipsSamples()
    {
        var sut = ProfilingIncident.Read(Context("?incident=true&" + Bounds + "&" + Owner).Request.Query);
        sut.Overlaps(new() { StartedUtc = sut.To, EndsUtc = sut.To.AddHours(1) }).ShouldBeFalse();
        sut.Overlaps(new() { StartedUtc = sut.From.AddHours(-1), CompletedUtc = sut.From }).ShouldBeFalse();
        sut.Overlaps(new() { StartedUtc = sut.From.AddHours(-1), EndsUtc = sut.To }).ShouldBeTrue();
        var data = new RuntimeProfilingNodeSessionData
        {
            Snapshots = [new() { TimestampUtc = sut.From }, new() { TimestampUtc = sut.To }],
            MetricObservations = [new() { TimestampUtc = sut.From.AddTicks(-1) }, new() { TimestampUtc = sut.From }],
            Segments = [new() { StartedUtc = sut.From.AddMinutes(-1) }, new() { StartedUtc = sut.To }]
        };
        var clipped = sut.Clip(data);
        clipped.Snapshots.Single().TimestampUtc.ShouldBe(sut.From);
        clipped.LatestSnapshot.TimestampUtc.ShouldBe(sut.From);
        clipped.MetricObservations.Single().TimestampUtc.ShouldBe(sut.From);
        clipped.Segments.Single().StartedUtc.ShouldBe(sut.From.AddMinutes(-1));
        sut.Clip(data with { Snapshots = [] }).LatestSnapshot.ShouldBeNull();
    }

    private static DefaultHttpContext Context(string query)
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString(query);
        return context;
    }
}
