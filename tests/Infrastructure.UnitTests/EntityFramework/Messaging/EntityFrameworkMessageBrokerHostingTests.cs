// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.UnitTests.EntityFramework.Messaging;

using BridgingIT.DevKit.Infrastructure.EntityFramework.Messaging;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

/// <summary>Verifies the Entity Framework message broker's hosted polling cadence.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~EntityFrameworkMessageBrokerHostingTests</code></example>
public class EntityFrameworkMessageBrokerHostingTests
{
    /// <summary>Waits for the first tick and consumes a coalesced tick after a long poll finishes.</summary>
    /// <example><code>dotnet test --filter Polling_UsesTimerCadenceAndCorrelatesEachPoll</code></example>
    [Fact]
    public async Task Polling_UsesTimerCadenceAndCorrelatesEachPoll()
    {
        using var started = new CancellationTokenSource();
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStarted.Returns(started.Token);
        var startupDelay = TimeSpan.FromSeconds(15);
        var interval = TimeSpan.FromSeconds(10);
        var timeout = TimeSpan.FromSeconds(5);
        var clock = new PollClock(startupDelay, interval);
        var firstPoll = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPoll = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var polls = 0;
        using var sut = new EntityFrameworkMessageBrokerService(NullLoggerFactory.Instance, lifetime,
            new() { Enabled = true, StartupDelay = startupDelay, ProcessingInterval = interval }, async token =>
            {
                if (Interlocked.Increment(ref polls) == 1)
                {
                    firstPoll.SetResult(CorrelationId.Current);
                    await release.Task.WaitAsync(token);
                }
                else
                {
                    secondPoll.SetResult(CorrelationId.Current);
                }
            }, clock);

        await sut.StartAsync(default);
        clock.PollTimerArmed.Task.IsCompleted.ShouldBeFalse();
        started.Cancel();
        await clock.StartupDelayArmed.Task.WaitAsync(timeout);
        clock.PollTimerArmed.Task.IsCompleted.ShouldBeFalse();
        clock.Advance(startupDelay);
        await clock.PollTimerArmed.Task.WaitAsync(timeout);

        clock.Advance(interval - TimeSpan.FromSeconds(1));
        firstPoll.Task.IsCompleted.ShouldBeFalse();
        clock.Advance(TimeSpan.FromSeconds(1));
        var firstCorrelationId = await firstPoll.Task.WaitAsync(timeout);

        clock.Advance(interval * 2);
        secondPoll.Task.IsCompleted.ShouldBeFalse();
        release.SetResult();
        var secondCorrelationId = await secondPoll.Task.WaitAsync(timeout);
        await sut.StopAsync(default).WaitAsync(timeout);

        CorrelationId.IsValid(firstCorrelationId).ShouldBeTrue();
        CorrelationId.IsValid(secondCorrelationId).ShouldBeTrue();
        firstCorrelationId.ShouldNotBe(secondCorrelationId);
        polls.ShouldBe(2);
    }

    private sealed class PollClock(TimeSpan startupDelay, TimeSpan interval) : FakeTimeProvider
    {
        /// <summary>Signals when the hosted service begins its startup delay.</summary>
        /// <example><code>await clock.StartupDelayArmed.Task;</code></example>
        public TaskCompletionSource StartupDelayArmed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Signals when the hosted service creates its periodic timer.</summary>
        /// <example><code>await clock.PollTimerArmed.Task;</code></example>
        public TaskCompletionSource PollTimerArmed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <inheritdoc />
        public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (period == interval)
            {
                this.PollTimerArmed.TrySetResult();
            }
            else if (dueTime == startupDelay && period == Timeout.InfiniteTimeSpan)
            {
                this.StartupDelayArmed.TrySetResult();
            }

            return timer;
        }
    }
}
