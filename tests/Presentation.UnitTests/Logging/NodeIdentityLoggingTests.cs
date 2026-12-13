// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Logging;

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text.Json;
using BridgingIT.DevKit.Presentation;
using BridgingIT.DevKit.Presentation.Web;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Context;
using Serilog.Core;
using Serilog.Events;

/// <summary>Verifies canonical log identity and deferred DevKit host composition.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~NodeIdentityLoggingTests</code></example>
[Collection(ProcessWideStateTestCollection.Name)]
public sealed class NodeIdentityLoggingTests : IDisposable
{
    private readonly Serilog.ILogger originalLogger = Log.Logger;
    private readonly string directory = Path.Combine(Path.GetTempPath(), "bdk-node-logging-" + Guid.NewGuid().ToString("N"));

    /// <summary>Isolates process-global Serilog state and disposable log output.</summary>
    /// <example><code>using var tests = new NodeIdentityLoggingTests();</code></example>
    public NodeIdentityLoggingTests()
    {
        Log.Logger = Logger.None;
        Directory.CreateDirectory(this.directory);
    }

    /// <summary>Log values match actual metric tags and a completed Profiling record for custom and default identity.</summary>
    /// <example><code>tests.Enrichment_ConfiguredOrDefaultIdentity_MatchesMetricsAndProfiling(true);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Enrichment_ConfiguredOrDefaultIdentity_MatchesMetricsAndProfiling(bool custom)
    {
        var identities = new NodeIdentityProvider(new() { NodeId = custom ? " __ Ledger-Worker / A __ " : null });
        var sink = new CollectingSink();
        using var sut = new LoggerConfiguration().Enrich.WithNodeIdentity(identities).WriteTo.Sink(sink).CreateLogger();
        var metricName = "bdk_node_logging_" + Guid.NewGuid().ToString("N");
        KeyValuePair<string, object>[] tags = [];
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Name == metricName) current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, values, _) => tags = values.ToArray());
        listener.Start();
        using var metrics = new MetricsService(identities: identities);
        OperationProfilingRecord record = null;
        var completion = Substitute.For<IOperationProfilingCompletionSink>();
        completion.TryEnqueue(Arg.Do<OperationProfilingRecord>(value => record = value)).Returns(true);
        var profiler = new OperationProfiler(new() { Enabled = true, Operations = new() { Enabled = true } }, identities, completion);

        sut.Information("Inventory observed");
        metrics.AddCounter(metricName);
        using (var operation = profiler.BeginOperation("inventory")) operation.Complete();

        var entry = sink.Events.ShouldHaveSingleItem();
        Value(entry, "NodeId").ShouldBe(custom ? "ledger_worker_a" : NodeIdentityProvider.Normalize(Environment.MachineName));
        Value(entry, "NodeId").ShouldBe(tags.Single(tag => tag.Key == "node_id").Value);
        Value(entry, "RunId").ShouldBe(tags.Single(tag => tag.Key == "run_id").Value);
        record.ShouldNotBeNull();
        Value(entry, "NodeId").ShouldBe(record.Node.NodeId);
        Value(entry, "RunId").ShouldBe(record.Node.Identity.Key);
    }

    /// <summary>Context, message, and configured properties cannot relabel a producing process.</summary>
    /// <example><code>tests.Enrichment_CollidingProperties_UsesCanonicalCachedIdentity();</code></example>
    [Fact]
    public void Enrichment_CollidingProperties_UsesCanonicalCachedIdentity()
    {
        var current = new NodeIdentityProvider(new() { NodeId = "ledger_a" }).GetCurrent();
        var identities = Substitute.For<INodeIdentityProvider>();
        identities.GetCurrent().Returns(current, current with { NodeId = "later-other", RunId = Guid.NewGuid() });
        var sink = new CollectingSink();
        using var sut = new LoggerConfiguration().Enrich.FromLogContext()
            .Enrich.WithProperty("NodeId", "configured-other")
            .Enrich.WithProperty("MachineName", "physical-host")
            .Enrich.WithNodeIdentity(identities).WriteTo.Sink(sink).CreateLogger();

        using (LogContext.PushProperty("NodeId", "context-other"))
        using (LogContext.PushProperty("RunId", "context-other"))
        {
            sut.ForContext("NodeId", "child-other").Information("Observed {NodeId} {RunId}", "message-other", "message-other");
            sut.Information("Observed again");
        }

        sink.Events.Count.ShouldBe(2);
        foreach (var entry in sink.Events)
        {
            Value(entry, "NodeId").ShouldBe(current.NodeId);
            Value(entry, "RunId").ShouldBe(current.RunId.ToString("N"));
            Value(entry, "MachineName").ShouldBe("physical-host");
        }

        identities.Received(1).GetCurrent();
        sink.Events.First().Properties["NodeId"].ShouldBeSameAs(sink.Events.Last().Properties["NodeId"]);
        sink.Events.First().Properties["RunId"].ShouldBeSameAs(sink.Events.Last().Properties["RunId"]);
    }

    /// <summary>The generic DevKit starter resolves identity after registrations in either feature order.</summary>
    /// <example><code>tests.GenericStarter_LateFluentOverrideAndRepeatedSetup_UsesFinalSharedIdentity(true);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GenericStarter_LateFluentOverrideAndRepeatedSetup_UsesFinalSharedIdentity(bool loggingFirst)
    {
        var sut = DevKitApplication.CreateBuilder([]);
        sut.Configuration.AddInMemoryCollection(this.Settings());
        if (loggingFirst) SerilogDevKitApplicationBuilderExtensions.AddLogging(sut);
        sut.Services.AddMetrics(options => options.Enabled());
        sut.Services.AddProfiling();
        if (!loggingFirst) SerilogDevKitApplicationBuilderExtensions.AddLogging(sut);
        SerilogDevKitApplicationBuilderExtensions.AddLogging(sut);
        sut.Services.AddNodeIdentity(configure: options => options.NodeId("Ledger-Fluent"));
        using var host = sut.Build();

        host.Services.GetRequiredService<ILogger<NodeIdentityLoggingTests>>().LogInformation("Inventory generic host");

        var current = host.Services.GetRequiredService<INodeIdentityProvider>().GetCurrent();
        current.NodeId.ShouldBe("ledger_fluent");
        ReadProperty(this.ReadLog(), "NodeId").ShouldBe("ledger_fluent");
        ReadProperty(this.ReadLog(), "RunId").ShouldBe(current.RunId.ToString("N"));
        host.Services.GetServices<INodeIdentityProvider>().ShouldHaveSingleItem();
        host.Services.GetServices<IConsoleCommand>().OfType<LogLevelSetConsoleCommand>().ShouldHaveSingleItem();
    }

    /// <summary>The web starter enriches normal Microsoft ILogger output and honors an explicit provider.</summary>
    /// <example><code>tests.WebStarter_ExplicitProvider_EnrichesNormalLogsWithoutReplacingIdentity();</code></example>
    [Fact]
    public void WebStarter_ExplicitProvider_EnrichesNormalLogsWithoutReplacingIdentity()
    {
        var current = new NodeIdentityProvider(new() { NodeId = "explicit_worker" }).GetCurrent() with { RunId = Guid.NewGuid() };
        var identities = Substitute.For<INodeIdentityProvider>();
        identities.GetCurrent().Returns(current);
        var sut = DevKitWebApplication.CreateBuilder([]);
        sut.Configuration.AddInMemoryCollection(this.Settings());
        sut.AddLogging(registerLogCommands: false);
        sut.Services.AddSingleton(identities);
        using var app = sut.Build();

        app.Services.GetRequiredService<ILogger<NodeIdentityLoggingTests>>().LogInformation("Inventory web host");

        app.Services.GetRequiredService<INodeIdentityProvider>().ShouldBeSameAs(identities);
        ReadProperty(this.ReadLog(), "NodeId").ShouldBe("explicit_worker");
        ReadProperty(this.ReadLog(), "RunId").ShouldBe(current.RunId.ToString("N"));
        app.Services.GetServices<IConsoleCommand>().OfType<LogLevelSetConsoleCommand>().ShouldBeEmpty();
    }

    /// <summary>Both standard host APIs upgrade bootstrap output only when the canonical DI identity is available.</summary>
    /// <example><code>tests.StandardHost_BootstrapLogger_UpgradesToSharedIdentity(true);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StandardHost_BootstrapLogger_UpgradesToSharedIdentity(bool hostBuilder)
    {
        var early = new CollectingSink();
        Log.Logger = new LoggerConfiguration().WriteTo.Sink(early).CreateBootstrapLogger();
        Log.Information("Before DI");
        early.Events.ShouldHaveSingleItem().Properties.ContainsKey("NodeId").ShouldBeFalse();
        if (hostBuilder)
        {
            var builder = Host.CreateDefaultBuilder([]).ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(this.Settings()));
            builder.ConfigureLogging(registerLogCommands: false);
            using var host = builder.Build();
            host.Services.GetRequiredService<ILogger<NodeIdentityLoggingTests>>().LogInformation("After DI");
            AssertCanonicalLog(host.Services, this.ReadLog());
        }
        else
        {
            var builder = Host.CreateApplicationBuilder([]);
            builder.Configuration.AddInMemoryCollection(this.Settings());
            builder.Logging.ConfigureLogging(builder.Services, builder.Configuration, registerLogCommands: false);
            using var host = builder.Build();
            host.Services.GetRequiredService<ILogger<NodeIdentityLoggingTests>>().LogInformation("After DI");
            AssertCanonicalLog(host.Services, this.ReadLog());
        }
    }

    /// <summary>The existing custom action runs once after DI and retains runtime minimum-level control.</summary>
    /// <example><code>tests.CustomAction_FinalIdentity_EnrichesLogsAndControlsLevel();</code></example>
    [Fact]
    public void CustomAction_FinalIdentity_EnrichesLogsAndControlsLevel()
    {
        var sink = new CollectingSink();
        var count = 0;
        var sut = Host.CreateDefaultBuilder([]).ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(this.Settings()));
        sut.ConfigureLogging(configuration =>
        {
            count++;
            configuration.Enrich.FromLogContext().WriteTo.Sink(sink);
        }, LogEventLevel.Warning);
        sut.ConfigureServices(services => services.AddNodeIdentity(configure: options => options.NodeId("Custom-Later")));
        count.ShouldBe(0);
        using var host = sut.Build();
        var logger = host.Services.GetRequiredService<ILogger<NodeIdentityLoggingTests>>();

        logger.LogInformation("Filtered information");
        logger.LogWarning("Before level change");
        LogLevelSwitchProvider.GetControlSwitch().MinimumLevel = LogEventLevel.Information;
        logger.LogInformation("After level change");

        count.ShouldBe(1);
        sink.Events.Count.ShouldBe(2);
        foreach (var entry in sink.Events) Value(entry, "NodeId").ShouldBe("custom_later");
    }

    /// <summary>An application-owned final logger is preserved and can opt into the same shared enricher.</summary>
    /// <example><code>tests.ApplicationOwnedLogger_UsesSharedEnricherAndIsPreserved();</code></example>
    [Fact]
    public void ApplicationOwnedLogger_UsesSharedEnricherAndIsPreserved()
    {
        var identities = new NodeIdentityProvider(new() { NodeId = "owned_worker" });
        var sink = new CollectingSink();
        using var logger = new LoggerConfiguration().Enrich.WithNodeIdentity(identities).WriteTo.Sink(sink).CreateLogger();
        Log.Logger = logger;
        var sut = Host.CreateDefaultBuilder([]);
        sut.ConfigureLogging(registerLogCommands: true);
        sut.ConfigureServices(services =>
        {
            services.AddSingleton<INodeIdentityProvider>(identities);
            services.AddSerilog(logger);
        });
        using var host = sut.Build();

        host.Services.GetRequiredService<ILogger<NodeIdentityLoggingTests>>().LogInformation("Application owned");

        Log.Logger.ShouldBeSameAs(logger);
        Value(sink.Events.ShouldHaveSingleItem(), "NodeId").ShouldBe("owned_worker");
        host.Services.GetServices<IConsoleCommand>().OfType<LogLevelSetConsoleCommand>().ShouldBeEmpty();
    }

    /// <summary>Invalid configured identities fail setup instead of falling back to another logical node.</summary>
    /// <example><code>tests.Configuration_InvalidIdentity_FailsSetup();</code></example>
    [Fact]
    public void Configuration_InvalidIdentity_FailsSetup()
    {
        var sut = DevKitApplication.CreateBuilder([]);
        var settings = this.Settings();
        settings["NodeIdentity:NodeId"] = "---";
        sut.Configuration.AddInMemoryCollection(settings);

        Should.Throw<ArgumentException>(() => SerilogDevKitApplicationBuilderExtensions.AddLogging(sut));
        Log.Logger.ShouldBeSameAs(Logger.None);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Log.CloseAndFlush();
        Log.Logger = this.originalLogger;
        Directory.Delete(this.directory, true);
    }

    private Dictionary<string, string> Settings() => new()
    {
        ["NodeIdentity:NodeId"] = "Ledger-Config",
        ["Serilog:MinimumLevel:Default"] = "Information",
        ["Serilog:Using:0"] = "Serilog.Sinks.File",
        ["Serilog:WriteTo:0:Name"] = "File",
        ["Serilog:WriteTo:0:Args:path"] = Path.Combine(this.directory, "events.log"),
        ["Serilog:WriteTo:0:Args:outputTemplate"] = "{Message:lj}|{Properties:j}{NewLine}"
    };

    private string ReadLog() => File.ReadAllText(Path.Combine(this.directory, "events.log"));

    private static object Value(LogEvent entry, string name) => ((ScalarValue)entry.Properties[name]).Value;

    private static void AssertCanonicalLog(IServiceProvider services, string output)
    {
        var current = services.GetRequiredService<INodeIdentityProvider>().GetCurrent();
        current.NodeId.ShouldBe("ledger_config");
        ReadProperty(output, "NodeId").ShouldBe(current.NodeId);
        ReadProperty(output, "RunId").ShouldBe(current.RunId.ToString("N"));
    }

    private static string ReadProperty(string output, string name)
    {
        var line = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Last();
        using var document = JsonDocument.Parse(line[(line.IndexOf('|') + 1)..]);
        return document.RootElement.GetProperty(name).GetString();
    }

    private sealed class CollectingSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();

        public void Emit(LogEvent logEvent) => this.Events.Enqueue(logEvent);
    }
}
