// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

/// <summary>Exercises real queued handlers against a fixed three-process transport snapshot.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~MetricsBroadcastControlTests</code></example>
public sealed class MetricsBroadcastControlTests
{
    /// <summary>Partial delivery and resumes preserve local restrictions without any metrics-provider I/O.</summary>
    /// <example><code>await tests.Broadcast_ThreeNodes_PreservesLocalPausesAndReportsUnreachableProcess();</code></example>
    [Fact]
    public async Task Broadcast_ThreeNodes_PreservesLocalPausesAndReportsUnreachableProcess()
    {
        var registry = Substitute.For<IBroadcastRegistryStore>();
        registry.Capabilities.Returns(new BroadcastRegistryCapabilities(true, false));
        var now = DateTimeOffset.UtcNow;
        var registrations = Enumerable.Range(0, 3).Select(index => new BroadcastNodeRegistration
        {
            NodeIdentity = "transport_" + index, Scopes = ["metrics_test"], IsActive = true, ProcessStartedUtc = now, RegisteredUtc = now
        }).ToList();
        registry.GetActiveAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyList<BroadcastNodeRegistration>>(registrations.ToArray()));
        for (var index = 0; index < registrations.Count; index++) registry.FindAsync("transport_" + index, Arg.Any<CancellationToken>()).Returns(Task.FromResult(registrations[index]));
        var transport = Substitute.For<IBroadcastTransport>();
        var receivers = new Dictionary<string, IBroadcastReceiver>();
        transport.SendAsync(Arg.Any<BroadcastNodeRegistration>(), Arg.Any<BroadcastEnvelope>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var target = call.ArgAt<BroadcastNodeRegistration>(0);
            if (target.NodeIdentity == "transport_2") return new BroadcastNodeDeliveryResult(target.NodeIdentity, BroadcastDeliveryOutcome.Unreachable, "unreachable", null);
            return await receivers[target.NodeIdentity].ReceiveAsync(call.ArgAt<BroadcastEnvelope>(1), call.ArgAt<CancellationToken>(2));
        });
        var provider = Substitute.For<IMetricsStorageProvider>();
        provider.Capabilities.Returns(new MetricsStorageCapabilities("test", false, false));
        var hosts = new List<IHost>();
        try
        {
            for (var index = 0; index < 3; index++)
            {
                var name = "transport_" + index;
                var host = Host.CreateDefaultBuilder().ConfigureServices(services =>
                {
                    services.AddSingleton<INodeIdentityProvider>(new TestNodeIdentityProvider(nodeId: "same_logical_node"));
                    services.AddBroadcasting(options => options.NodeIdentity(name).Scopes("metrics_test"));
                    services.AddMetrics(options => options.WithStorage(configure: storage => storage.Enabled(false)).WithBroadcastingControls());
                    services.AddMetricsStorage().WithProvider(_ => provider);
                    services.AddSingleton(registry); services.AddSingleton(transport);
                }).Build();
                hosts.Add(host);
                host.Services.GetRequiredService<IMetricsControl>().Disable(MetricsActivity.Storage);
                await host.StartAsync();
                receivers[name] = host.Services.GetRequiredService<IBroadcastReceiver>();
            }

            var first = hosts[0].Services.GetRequiredService<MetricsControl>();
            var second = hosts[1].Services.GetRequiredService<MetricsControl>();
            var unreachable = hosts[2].Services.GetRequiredService<MetricsControl>();
            first.Disable(MetricsActivity.Collection);
            using var codeScope = second.Suspend(MetricsActivity.Collection);
            var sut = hosts[0].Services.GetRequiredService<MetricsControlBroadcastService>();
            var prepared = await sut.PrepareTargetsAsync(); prepared.IsSuccess.ShouldBeTrue(); prepared.Value.TargetCount.ShouldBe(3);
            registrations.Add(new() { NodeIdentity = "late_process", Scopes = ["metrics_test"], IsActive = true, ProcessStartedUtc = now, RegisteredUtc = now });
            var paused = await sut.PublishAsync(new MetricsControlBroadcast(MetricsActivity.All, false), prepared.Value);
            paused.IsSuccess.ShouldBeTrue(); paused.Value.TargetCount.ShouldBe(3); paused.Value.AcceptedCount.ShouldBe(2); paused.Value.FailureCount.ShouldBe(1);
            await UntilAsync(() => first.GetState().GlobalCollection is false && second.GetState().GlobalCollection is false);
            unreachable.GetState().GlobalCollection.ShouldBeNull(); unreachable.IsCollectionEnabled.ShouldBeTrue();
            var resumed = await sut.PublishAsync(new MetricsControlBroadcast(MetricsActivity.All, true), prepared.Value);
            resumed.IsSuccess.ShouldBeTrue(); resumed.Value.TargetCount.ShouldBe(3);
            await UntilAsync(() => first.GetState().GlobalCollection is true && second.GetState().GlobalCollection is true);
            first.IsCollectionEnabled.ShouldBeFalse(); second.IsCollectionEnabled.ShouldBeFalse();
            first.IsStorageEnabled.ShouldBeFalse(); second.IsStorageEnabled.ShouldBeFalse();
            codeScope.Dispose(); second.IsCollectionEnabled.ShouldBeTrue();
            var identities = hosts.Select(host => host.Services.GetRequiredService<INodeIdentityProvider>().GetCurrent()).ToArray();
            identities.Select(node => node.NodeId).Distinct().ShouldHaveSingleItem(); identities.Select(node => node.RunId).Distinct().Count().ShouldBe(3);
            provider.ReceivedCalls().Where(call => call.GetMethodInfo().Name != "get_Capabilities").ShouldBeEmpty();
        }
        finally
        {
            foreach (var host in hosts) { await host.StopAsync(); host.Dispose(); }
        }
    }

    /// <summary>A duplicate handler command cannot change its epoch or lift a later local pause.</summary>
    /// <example><code>await tests.Handler_DuplicateCommand_IsIdempotentAcrossLocalDisable();</code></example>
    [Fact]
    public async Task Handler_DuplicateCommand_IsIdempotentAcrossLocalDisable()
    {
        var services = new ServiceCollection(); services.AddMetricsStorage();
        using var host = services.BuildServiceProvider();
        var control = host.GetRequiredService<MetricsControl>();
        var sut = new MetricsControlBroadcastHandler(control, host.GetRequiredService<MetricsStorageCoordinator>(), host.GetRequiredService<IMetricsStorageQueryService>(), new());
        var now = DateTimeOffset.UtcNow; var context = new BroadcastContext(Guid.NewGuid(), ["metrics_test"], now, now.AddMinutes(1), null);
        var command = new MetricsControlBroadcast(MetricsActivity.Collection, false);
        await sut.HandleAsync(command, context, CancellationToken.None);
        var epoch = control.GetState().CollectionVersion;
        await sut.HandleAsync(command, context, CancellationToken.None);
        control.GetState().CollectionVersion.ShouldBe(epoch);
        control.Disable(MetricsActivity.Collection);
        await sut.HandleAsync(command with { Enabled = true }, context with { BroadcastId = Guid.NewGuid() }, CancellationToken.None);
        control.IsCollectionEnabled.ShouldBeFalse(); control.GetState().GlobalCollection.ShouldBe(true);
    }

    private static async Task UntilAsync(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!ready()) await Task.Delay(10, timeout.Token);
    }
}
