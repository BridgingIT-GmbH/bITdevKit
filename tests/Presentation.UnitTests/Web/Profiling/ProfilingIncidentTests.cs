// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Profiling;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation;
using BridgingIT.DevKit.Presentation.Web;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Exercises the runtime session chooser through the production dashboard fragment.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ProfilingIncidentTests</code></example>
[UnitTest("Presentation")]
public sealed class ProfilingIncidentTests
{
    /// <summary>Keeps unrelated runs out of the chooser, rejects stale choices and never starts a capture.</summary>
    /// <example><code>await suite.Runtime_RequiresOneOverlappingParticipation();</code></example>
    [Fact]
    public async Task Runtime_RequiresOneOverlappingParticipation()
    {
        var start = new DateTimeOffset(2026, 12, 10, 9, 30, 45, 123, TimeSpan.Zero);
        var run = ProfilingRunIdentity.FromId(Guid.NewGuid());
        var other = ProfilingRunIdentity.FromId(Guid.NewGuid());
        var first = new RuntimeProfilingSession
        {
            Identity = new(Guid.NewGuid(), "sess0001"), Name = "First", StartedUtc = start.AddSeconds(-1),
            EndsUtc = start.AddSeconds(5), Duration = TimeSpan.FromSeconds(6), SamplingInterval = TimeSpan.FromSeconds(1)
        };
        var second = first with { Identity = new(Guid.NewGuid(), "sess0002"), Name = "Second" };
        var later = first with { Identity = new(Guid.NewGuid(), "sess0003"), Name = "Later", StartedUtc = start.AddSeconds(1) };
        var sessions = new[] { first, second, later };
        var queries = Substitute.For<IRuntimeProfilingQueryService>();
        var control = Substitute.For<IRuntimeProfilingControlService>();
        control.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(Result<RuntimeProfilingStatus>.Success(new(true, true, later, [])));
        queries.ListSessionsAsync(Arg.Any<CancellationToken>()).Returns(Result<IReadOnlyList<RuntimeProfilingSession>>.Success(sessions));
        queries.GetSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var session = sessions.Single(s => s.Identity.Key == call.Arg<string>());
            return Result<RuntimeProfilingSessionData>.Success(new()
            {
                Session = session,
                Nodes = [new() { NodeId = "worker_a", Identity = run }, new() { NodeId = "worker_b", Identity = other }],
                Participations =
                [
                    new() { RunId = run.Id, RunKey = run.Key, JoinedUtc = start, SuccessfulCaptureCount = 12 },
                    new() { RunId = other.Id, RunKey = other.Key, JoinedUtc = start.AddMinutes(-1), CompletedUtc = start }
                ]
            });
        });
        queries.GetNodeSessionAsync(first.Identity.Key, run.Key, Arg.Any<CancellationToken>())
            .Returns(Result<RuntimeProfilingNodeSessionData>.Success(new()
            {
                Session = first, RunKey = run.Key, SamplingStatus = new(12, 0, 0, TimeSpan.FromMilliseconds(2), TimeSpan.Zero)
            }));

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddProfiling(o => o.Enabled()).WithRuntimeProfiling();
        builder.Services.AddSingleton(queries);
        builder.Services.AddSingleton(control);
        builder.Services.AddDashboard(options => options.AllowAnonymous().WithGroupPath("/ops"));
        await using var app = builder.Build();
        app.MapEndpoints();
        await app.StartAsync();
        using var sut = app.GetTestClient();
        const string url = "/ops/profiling/runtime/content?incident=true&fromUtc=2026-12-10T09:30:45.123Z&toUtc=2026-12-10T09:30:46.123Z";
        var selected = url + "&nodeId=worker_a&runId=" + run.Id.ToString("N");
        (await sut.GetStringAsync(url + "&nodeId=worker_b")).ShouldContain("No runtime capture for this selection.");
        (await sut.GetStringAsync(selected)).ShouldContain("Choose an overlapping profiling session.");
        (await sut.GetStringAsync(selected + "&session=sess0003")).ShouldContain("No runtime capture for this selection.");
        (await sut.GetStringAsync(selected + "&session=sess0001&run=" + other.Key)).ShouldContain("Choose a participating run");
        await queries.DidNotReceive().GetNodeSessionAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());

        var text = await sut.GetStringAsync(selected + "&session=sess0001");
        text.ShouldContain("data-session-key=\"sess0001\"");
        text.ShouldContain("data-run-key=\"" + run.Key + "\"");
        text.ShouldNotContain(other.Key);
        await queries.Received(1).GetNodeSessionAsync(first.Identity.Key, run.Key, Arg.Any<CancellationToken>());
        await queries.DidNotReceive().GetSessionAsync(later.Identity.Key, Arg.Any<CancellationToken>());
        await control.DidNotReceive().StartAsync(Arg.Any<RuntimeProfilingStartRequest>(), Arg.Any<CancellationToken>());
    }
}
