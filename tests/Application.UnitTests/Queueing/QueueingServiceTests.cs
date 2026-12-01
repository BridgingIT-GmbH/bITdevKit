// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.UnitTests.Queueing;

using BridgingIT.DevKit.Application.Queueing;
using BridgingIT.DevKit.Application.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

/// <summary>Verifies broker hosting and shared worker health registration.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~QueueingServiceTests</code></example>
public class QueueingServiceTests
{
    /// <summary>Messaging and Queueing register one shared check under repeated registration.</summary>
    /// <example><code>dotnet test --filter BrokerRegistration_UsesOneSharedWorkerCheck</code></example>
    [Fact]
    public void BrokerRegistration_UsesOneSharedWorkerCheck()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();
        services.AddMessaging(configuration, new MessagingOptions());
        services.AddQueueing(configuration);
        services.AddQueueing(configuration);
        using var provider = services.BuildServiceProvider();

        var names = provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>()
            .Value.Registrations.Select(check => check.Name).ToArray();

        names.Count(name => name == "BackgroundWorkers").ShouldBe(1);
        names.ShouldNotContain(nameof(MessagingService));
        names.ShouldNotContain(nameof(QueueingService));
    }

    /// <summary>A processor failure is reported by the shared check and releases the subscription.</summary>
    /// <example><code>dotnet test --filter ProcessorFault_MarksWorkerUnhealthy</code></example>
    [Fact]
    public async Task ProcessorFault_MarksWorkerUnhealthy()
    {
        var broker = Substitute.For<IQueueBrokerRuntime>();
        var processor = Substitute.For<IQueueBrokerBackgroundProcessor>();
        processor.RunAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException(new InvalidOperationException("Processor failed.")));
        using var provider = new ServiceCollection().AddSingleton(broker).AddSingleton(processor).BuildServiceProvider();
        var lifetime = new TestHostApplicationLifetime();
        using var sut = new QueueingService(NullLoggerFactory.Instance, lifetime, provider, new QueueingRegistrationStore(), new QueueingOptions());

        await sut.StartAsync(default);
        lifetime.NotifyStarted();
        await sut.ExecuteTask.WaitAsync(TimeSpan.FromSeconds(5));

        sut.GetStatus().Lifecycle.ShouldBe(BackgroundWorkerLifecycle.Faulted);
        var check = await new BackgroundWorkerHealthCheck([sut]).CheckHealthAsync(new HealthCheckContext());
        check.Status.ShouldBe(HealthStatus.Unhealthy);
        await broker.Received(1).Unsubscribe();
    }

    /// <summary>Messaging waits for the broker to unsubscribe before completing shutdown.</summary>
    /// <example><code>dotnet test --filter MessagingShutdown_AwaitsUnsubscribe</code></example>
    [Fact]
    public async Task MessagingShutdown_AwaitsUnsubscribe()
    {
        var resolved = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var unsubscribing = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(5);
        var broker = Substitute.For<IMessageBrokerRuntime>();
        broker.Unsubscribe().Returns(_ =>
        {
            unsubscribing.TrySetResult(CorrelationId.Current);
            return release.Task;
        });
        using var provider = new ServiceCollection().AddScoped<IMessageBrokerRuntime>(_ =>
        {
            resolved.TrySetResult(CorrelationId.Current);
            return broker;
        }).BuildServiceProvider();
        var lifetime = new TestHostApplicationLifetime();
        using var sut = new MessagingService(NullLoggerFactory.Instance, lifetime, provider,
            new MessagingOptions { Enabled = true });

        await sut.StartAsync(default);
        resolved.Task.IsCompleted.ShouldBeFalse();
        lifetime.NotifyStarted();
        var brokerCorrelation = await resolved.Task.WaitAsync(timeout);
        CorrelationId.IsValid(brokerCorrelation).ShouldBeTrue();

        var stop = sut.StopAsync(default);
        try
        {
            (await unsubscribing.Task.WaitAsync(timeout)).ShouldBe(brokerCorrelation);
            stop.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            release.TrySetResult();
        }

        await stop.WaitAsync(timeout);
        sut.GetStatus().Lifecycle.ShouldBe(BackgroundWorkerLifecycle.Stopped);
        await broker.Received(1).Unsubscribe();
    }

    /// <summary>Applies broker subscriptions and runs the processor after application startup.</summary>
    /// <example><code>dotnet test --filter StartAsync_WhenApplicationStarts_AppliesSubscriptionsAndRunsBackgroundProcessor</code></example>
    [Fact]
    public async Task StartAsync_WhenApplicationStarts_AppliesSubscriptionsAndRunsBackgroundProcessor()
    {
        // Arrange
        var broker = Substitute.For<IQueueBrokerRuntime>();
        var backgroundProcessor = Substitute.For<IQueueBrokerBackgroundProcessor>();
        backgroundProcessor.RunAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        var services = new ServiceCollection();
        services.AddSingleton(broker);
        services.AddSingleton(backgroundProcessor);
        using var provider = services.BuildServiceProvider();

        var registrationStore = new QueueingRegistrationStore();
        registrationStore.Add(typeof(TestQueueMessage), typeof(TestQueueMessageHandler));

        var applicationLifetime = new TestHostApplicationLifetime();
        using var sut = new QueueingService(
            NullLoggerFactory.Instance,
            applicationLifetime,
            provider,
            registrationStore,
            new QueueingOptions { Enabled = true, StartupDelay = TimeSpan.Zero });

        // Act
        await sut.StartAsync(CancellationToken.None);
        applicationLifetime.NotifyStarted();

        var started = await WaitForAsync(async () =>
        {
            try
            {
                await broker.Received(1).Subscribe(typeof(TestQueueMessage), typeof(TestQueueMessageHandler));
                await backgroundProcessor.Received(1).RunAsync(Arg.Any<CancellationToken>());
                return true;
            }
            catch
            {
                return false;
            }
        });

        await sut.StopAsync(CancellationToken.None);

        // Assert
        started.ShouldBeTrue();
        await broker.Received(1).Unsubscribe();
    }

    /// <summary>Legacy service subclasses can supply their own execution loop and report its lifecycle.</summary>
    /// <example><code>dotnet test --filter StartAsync_LegacyOverride_RunsCustomLoop</code></example>
    [Fact]
    public async Task StartAsync_LegacyOverride_RunsCustomLoop()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();
        var lifetime = new TestHostApplicationLifetime();
        using var sut = new LegacyQueueingService(lifetime, provider);

        await sut.StartAsync(default);
        await sut.ExecuteTask.WaitAsync(TimeSpan.FromSeconds(5));

        sut.Executed.ShouldBeTrue();
        sut.GetStatus().Lifecycle.ShouldBe(BackgroundWorkerLifecycle.Completed);
        (await new BackgroundWorkerHealthCheck([sut]).CheckHealthAsync(new HealthCheckContext())).Status.ShouldBe(HealthStatus.Healthy);
    }

    private static async Task<bool> WaitForAsync(Func<Task<bool>> condition, int attempts = 40, int delayMilliseconds = 25)
    {
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (await condition())
            {
                return true;
            }

            await Task.Delay(delayMilliseconds);
        }

        return false;
    }

    private sealed class LegacyQueueingService(IHostApplicationLifetime lifetime, IServiceProvider services)
        : QueueingService(NullLoggerFactory.Instance, lifetime, services, new QueueingRegistrationStore(), new QueueingOptions())
    {
        /// <summary>Gets whether the host ran the custom loop.</summary>
        public bool Executed { get; private set; }

        protected override Task ExecuteAsync(CancellationToken stoppingToken)
        {
            this.Executed = true;
            return Task.CompletedTask;
        }
    }

    private sealed class TestHostApplicationLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource started = new();
        private readonly CancellationTokenSource stopping = new();
        private readonly CancellationTokenSource stopped = new();

        public CancellationToken ApplicationStarted => this.started.Token;

        public CancellationToken ApplicationStopping => this.stopping.Token;

        public CancellationToken ApplicationStopped => this.stopped.Token;

        public void StopApplication()
        {
            this.stopping.Cancel();
            this.stopped.Cancel();
        }

        public void NotifyStarted()
        {
            this.started.Cancel();
        }
    }

    private sealed class TestQueueMessage(string value) : QueueMessageBase
    {
        public string Value { get; } = value;
    }

    private sealed class TestQueueMessageHandler : IQueueMessageHandler<TestQueueMessage>
    {
        public Task Handle(TestQueueMessage message, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }
    }
}
