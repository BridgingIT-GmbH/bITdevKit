// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Dashboard;

using System.Diagnostics;
using System.Text;
using BridgingIT.DevKit.Application.Storage;
using BridgingIT.DevKit.Application.Utilities;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation;
using BridgingIT.DevKit.Presentation.Web;
using BridgingIT.DevKit.Presentation.Web.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

/// <summary>Hosts a deterministic dashboard on a random loopback port for the incident workflow.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~IncidentBrowserFlow</code></example>
public sealed class IncidentDashboardFixture
{
    /// <summary>Runs the opt-in Playwright workflow and tears down its isolated server.</summary>
    /// <example><code>await tests.IncidentBrowserFlow();</code></example>
    [IncidentBrowserFact]
    public async Task IncidentBrowserFlow()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<TimeProvider>(clock);
        MetricsServiceCollectionExtensions.AddMetrics(builder.Services);
        builder.Services.AddProfiling(o => o.Enabled()).WithRuntimeProfiling();
        var logs = Substitute.For<ILogEntryService, ILogEntryIncidentQueries>();
        logs.QueryAsync(Arg.Any<LogEntryQueryRequest>(), Arg.Any<CancellationToken>()).Returns(new LogEntryQueryResponse());
        var incidents = (ILogEntryIncidentQueries)logs;
        incidents.GetCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(true);
        incidents.GetIncidentStatisticsAsync(Arg.Any<LogEntryQueryRequest>(), Arg.Any<CancellationToken>()).Returns(new LogEntryStatisticsModel());
        builder.Services.AddSingleton(logs);
        builder.Services.AddBlobStorage(o => o.UsageCollection.Enabled = false).WithInMemoryClient("reports");
        builder.Services.AddDashboard(options => options.AllowAnonymous().WithGroupPath("/ops").WithPluginAssemblyContaining<StorageDashboardMetrics>());
        await using var app = builder.Build();
        var admission = Guid.NewGuid().ToString("N");
        app.Use(async (context, next) =>
        {
            if (context.Request.Headers["X-Incident-Fixture"] != admission)
            {
                context.Response.StatusCode = 401;
                return;
            }

            await next();
        });
        app.MapEndpoints();
        await app.StartAsync();
        try
        {
            await SeedIncidentAsync(app.Services, clock);
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null && !File.Exists(Path.Combine(directory.FullName, "bITdevKit.slnx"))) directory = directory.Parent;
            var root = directory.FullName;
            var evidence = Path.Combine(root, "artifacts/metrics-investigation/browser");
            Directory.CreateDirectory(evidence);
            var start = new ProcessStartInfo("node") { WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add(Path.Combine(root, ".agents/skills/playwright-skill/run.js"));
            start.ArgumentList.Add(Path.Combine(root, "tests/Presentation.UnitTests/Web/Dashboard/incident-investigation.browser.cjs"));
            start.Environment["INCIDENT_URL"] = app.Urls.Single();
            start.Environment["INCIDENT_KEY"] = admission;
            start.Environment["INCIDENT_OUTPUT"] = evidence;
            using var child = Process.Start(start);
            var output = child.StandardOutput.ReadToEndAsync();
            var errors = child.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            try { await child.WaitForExitAsync(timeout.Token); }
            finally { if (!child.HasExited) child.Kill(true); }

            var log = await output + await errors;
            await File.WriteAllTextAsync(Path.Combine(evidence, "browser.log"), log.Replace(admission, "[redacted]"));
            child.ExitCode.ShouldBe(0, log.Replace(admission, "[redacted]"));
        }
        finally { await app.StopAsync(); }
    }

    private static async Task SeedIncidentAsync(IServiceProvider services, TimeProvider clock)
    {
        var store = services.GetRequiredService<IMetricsStorageProvider>();
        await SeedStreamAsync(store, clock, "worker_a", "00000000000000000000000000000001", false);
        await SeedStreamAsync(store, clock, "worker_b", "00000000000000000000000000000003", false);
        await SeedStreamAsync(store, clock, "worker_a", "00000000000000000000000000000002", true);
        services.GetRequiredService<IMetricsStorageQueryService>().Invalidate();
    }

    private static async Task SeedStreamAsync(IMetricsStorageProvider store, TimeProvider clock, string name, string run, bool transfer)
    {
        var node = new NodeIdentityProvider().GetCurrent() with { NodeId = name, RunId = Guid.ParseExact(run, "N"),
            ProcessStartedUtc = clock.GetUtcNow().AddHours(-1) };
        var state = (await store.OpenAsync(new(node.RunId, node, Guid.NewGuid()))).Value;
        var owner = new MetricsOwner(MetricsOwnershipKind.NodeRun, node.NodeId, node.RunId, "");
        var source = transfer ? "transfers_blobstorage" : "system_metrics";
        var feature = transfer ? "blobstorage" : "dotnet";
        var stream = MetricsStorageIdentity.OwnedStream(MetricsStorageIdentity.Hash(source, feature, "samples"), owner);
        var end = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var header = new MetricsStorageRecord
        {
            OwnerKey = owner.Key, NodeId = node.NodeId, NodeKey = MetricsStorageIdentity.Hash("node", node.NodeId), RunId = node.RunId,
            CollectedByRunId = node.RunId, CollectedByNodeId = node.NodeId, WriterRunId = node.RunId,
            SourceKey = source, StreamKey = stream, Feature = feature, Generation = state.Generation,
            Id = MetricsStorageIdentity.CheckpointId(state.Generation, stream), Kind = MetricsStorageRecordKind.Checkpoint,
            ObservedAt = end - 1000, ExpiresAt = end + 3600000, PayloadBytes = 2, PayloadJson = "{}"
        };
        var rows = new List<MetricsStorageRecord> { header };
        for (var i = 0; i < 360; i++)
        {
            var payload = transfer ? """{"ReadSpeedMiBPerSecond":37,"WriteSpeedMiBPerSecond":7}"""
                : name == "worker_b" ? """{"Values":{"cpu":77}}"""
                : i == 120 ? """{"Values":{"cpu":99}}""" : """{"Values":{"cpu":1}}""";
            rows.Add(header with { Kind = MetricsStorageRecordKind.History, Id = MetricsStorageIdentity.Hash(stream, i.ToString()),
                ObservedAt = end - (360 - i) * 1000, PayloadJson = payload, PayloadBytes = Encoding.UTF8.GetByteCount(payload) });
        }

        (await store.WriteBatchAsync(new(node.RunId, state.Generation, rows, state.Token))).Value.Accepted.ShouldBe(rows.Count);
    }

    /// <summary>Limits browser automation to an explicit local run.</summary>
    /// <example><code>[IncidentBrowserFact] public Task TestAsync() => Task.CompletedTask;</code></example>
    public sealed class IncidentBrowserFactAttribute : FactAttribute
    {
        /// <inheritdoc />
        public override string Skip { get; set; } = Environment.GetEnvironmentVariable("BDK_INCIDENT_BROWSER") == "1"
            ? null : "Set BDK_INCIDENT_BROWSER=1 to run the local browser fixture.";
    }
}
