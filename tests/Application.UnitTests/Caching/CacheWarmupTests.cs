// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.UnitTests.Caching;

using BridgingIT.DevKit.Application.Caching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

using System.Runtime.CompilerServices;
using System.Threading.Channels;
using NSubstitute;

/// <summary>Checks bounded scoped warm-up, node-local pause, and independent named readiness.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~CacheWarmupTests</code></example>
public class CacheWarmupTests
{
    /// <summary>Startup warm-up is a single helper pass and does not mark its stored value as foreground activity.</summary>
    [Fact]
    public async Task StartupWarmup_RunsOnceWithoutForegroundActivityOrHotOptIn()
    {
        await using var fixture = new CacheBackgroundFixture(b => b.WithCollection<string>("cards", c => c.With(x => x.Warmup.Enabled, true)
            .With(x => x.Warmup.Items, new[] { new CacheItem("seed") })));
        var sut = fixture.Services.GetRequiredService<CacheRefreshService>();
        await sut.SweepOnceAsync();
        await sut.SweepOnceAsync();

        fixture.Source.Calls.ShouldBe(1);
        var metadata = (await fixture.Provider.LookupAsync(fixture.Identity("seed"), new(ObserveAccess: false))).Value.Metadata;
        metadata.HasForegroundAccess.ShouldBeFalse();
        fixture.Catalog.Collections["CARDS"].Options.HotEntries.Enabled.ShouldBeFalse();
    }

    /// <summary>Pause drops scoped asynchronous enumeration at a bounded key boundary and resume creates a fresh pass.</summary>
    [Fact]
    public async Task PauseDuringWarmup_DisposesEnumeratorAndStartsNoFurtherKeys()
    {
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new CacheBackgroundFixture(b => b.WithWarmupSource<Keys>("keys")
            .WithCollection<string>("cards", c => c.With(x => x.Warmup.Enabled, true).With(x => x.Warmup.KeySource, "keys")),
            s => s.AddSingleton(disposed));
        fixture.Source.Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var sut = fixture.Services.GetRequiredService<CacheRefreshService>();
        var first = sut.SweepOnceAsync();
        await fixture.Source.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var control = fixture.Services.GetRequiredService<CacheBackgroundControl>();
        control.Pause("cards", "test").IsSuccess.ShouldBeTrue();
        fixture.Source.Release.SetResult();
        await first;
        await disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Source.Calls.ShouldBe(1);

        control.Resume("cards", "test").IsSuccess.ShouldBeTrue();
        await sut.SweepOnceAsync();
        fixture.Source.Calls.ShouldBe(2);
    }

    /// <summary>A blocked named loader gate defers that scope while another ready collection can warm up.</summary>
    [Fact]
    public async Task UnreadyLoader_DoesNotBlockAnUnrelatedReadyCollection()
    {
        var gate = Substitute.For<IDatabaseReadyService>();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gate.WaitForReadyAsync(Arg.Any<string>(), Arg.Any<TimeSpan?>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>()).Returns(_ => blocked.Task);
        await using var fixture = new CacheBackgroundFixture(b => b.WithRefreshLoader<string, CacheBackgroundFixture.Loader>("database-source", "catalog-db")
            .WithCollection<string>("blocked", c => c.With(x => x.Warmup.Enabled, true).With(x => x.Warmup.Loader, "database-source")
                .With(x => x.Warmup.Items, new[] { new CacheItem("blocked") }))
            .WithCollection<string>("ready", c => c.With(x => x.Warmup.Enabled, true).With(x => x.Warmup.Items, new[] { new CacheItem("ready") })),
            s => s.AddSingleton(gate));
        var sut = fixture.Services.GetRequiredService<CacheRefreshService>();
        var sweep = sut.SweepOnceAsync();
        await fixture.Source.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Source.Collections.Single().ShouldBe("READY");
        blocked.SetException(new TimeoutException());

        var result = await sweep;
        result.Value.Single(o => o.Name == "BLOCKED").Ready.ShouldBeFalse();
        fixture.Source.Calls.ShouldBe(1);
    }

    /// <summary>Startup warm-up retries the unready collection and completes after each configured pass finishes.</summary>
    /// <example><code>await tests.HostedWarmup_StartupOnlyRetriesUnreadyLoaderThenCompletes(true, BackgroundWorkOutcome.Partial);</code></example>
    [Theory]
    [InlineData(true, BackgroundWorkOutcome.Partial)]
    [InlineData(false, BackgroundWorkOutcome.Failed)]
    public async Task HostedWarmup_StartupOnlyRetriesUnreadyLoaderThenCompletes(bool includeReadyCollection, BackgroundWorkOutcome firstOutcome)
    {
        var retryDelay = TimeSpan.FromSeconds(15);
        var clock = new ObservedClock(retryDelay);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = Substitute.For<IDatabaseReadyService>();
        gate.WaitForReadyAsync(Arg.Any<string>(), Arg.Any<TimeSpan?>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(_ => ready.Task.IsCompleted ? Task.CompletedTask : Task.FromException(new TimeoutException()));
        await using var fixture = new CacheBackgroundFixture(b =>
        {
            b.WithRefreshLoader<string, CacheBackgroundFixture.Loader>("database-source", "catalog-db")
                .WithCollection<string>("blocked", c => c.With(x => x.Warmup.Enabled, true).With(x => x.Warmup.Loader, "database-source")
                    .With(x => x.Warmup.Items, new[] { new CacheItem("blocked") }));
            if (includeReadyCollection)
            {
                b.WithCollection<string>("ready", c => c.With(x => x.Warmup.Enabled, true).With(x => x.Warmup.Items, new[] { new CacheItem("ready") }));
            }
        },
            services => services.AddSingleton(gate).AddSingleton<TimeProvider>(clock));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var sut = fixture.Services.GetServices<IHostedService>().OfType<CacheRefreshService>().Single();
        await sut.StartAsync(timeout.Token);
        try
        {
            fixture.ApplicationLifetime.Started.Cancel();
            await clock.WaitForDelayAsync(timeout.Token);

            sut.GetStatus().Schedule.ShouldBe(BackgroundWorkerSchedule.StartupOnly);
            sut.GetStatus().StartupWorkCompleted.ShouldBeFalse();
            sut.GetLastOutcome("blocked").Ready.ShouldBeFalse();
            sut.GetStatus().LastWorkOutcome.ShouldBe(firstOutcome);
            sut.GetWorkSnapshot().Recent.ShouldHaveSingleItem().Outcome.ShouldBe(firstOutcome);
            string[] initiallyReady = includeReadyCollection ? ["READY"] : [];
            fixture.Source.Collections.ToArray().ShouldBe(initiallyReady);

            ready.SetResult();
            clock.Advance(retryDelay - TimeSpan.FromTicks(1));
            fixture.Source.Calls.ShouldBe(initiallyReady.Length);
            clock.Advance(TimeSpan.FromTicks(1));
            await sut.ExecuteTask.WaitAsync(timeout.Token);

            sut.GetStatus().StartupWorkCompleted.ShouldBeTrue();
            sut.GetStatus().LastWorkOutcome.ShouldBe(BackgroundWorkOutcome.Succeeded);
            sut.GetLastOutcome("blocked").Ready.ShouldBeTrue();
            fixture.Source.Collections.ToArray().ShouldBe([.. initiallyReady, "BLOCKED"]);
            clock.Advance(TimeSpan.FromMinutes(1));
            fixture.Source.Calls.ShouldBe(initiallyReady.Length + 1);
        }
        finally
        {
            await sut.StopAsync(timeout.Token);
        }
    }

    /// <summary>Configured recurring warm-up keeps the worker running and honors its interval.</summary>
    /// <example><code>await tests.HostedWarmup_IntervalConfiguredContinuesPeriodicSweeps();</code></example>
    [Fact]
    public async Task HostedWarmup_IntervalConfiguredContinuesPeriodicSweeps()
    {
        var interval = TimeSpan.FromSeconds(23);
        var clock = new ObservedClock(interval);
        await using var fixture = new CacheBackgroundFixture(b => b.WithCollection<string>("cards",
            c => c.Warmup(warmup => warmup.Interval(interval).Items(new CacheItem("seed")))),
            services => services.AddSingleton<TimeProvider>(clock));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var sut = fixture.Services.GetServices<IHostedService>().OfType<CacheRefreshService>().Single();
        await sut.StartAsync(timeout.Token);
        try
        {
            fixture.ApplicationLifetime.Started.Cancel();
            await clock.WaitForDelayAsync(timeout.Token);
            var firstSweep = sut.GetLastOutcome("cards").SweptAt;

            clock.Advance(interval - TimeSpan.FromTicks(1));
            sut.GetLastOutcome("cards").SweptAt.ShouldBe(firstSweep);
            clock.Advance(TimeSpan.FromTicks(1));
            await clock.WaitForDelayAsync(timeout.Token);

            sut.GetLastOutcome("cards").SweptAt.ShouldBe(firstSweep + interval);
            sut.GetStatus().Schedule.ShouldBe(BackgroundWorkerSchedule.Periodic);
            sut.ExecuteTask.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            await sut.StopAsync(timeout.Token);
        }
    }

    /// <summary>Resume cannot opt in a collection whose startup refresh and warm-up are disabled.</summary>
    [Fact]
    public async Task ResumeDisabledCollection_DoesNotEnableBackgroundFeatures()
    {
        await using var fixture = new CacheBackgroundFixture(b => b.WithCollection<string>("cards"));
        var sut = fixture.Services.GetRequiredService<CacheBackgroundControl>();
        sut.Pause("cards", "test");
        var state = sut.Resume("cards", "test").Value;
        state.Paused.ShouldBeFalse();
        state.RefreshConfigured.ShouldBeFalse();
        state.WarmupConfigured.ShouldBeFalse();
    }

    private sealed class Keys(TaskCompletionSource disposed) : ICacheWarmupSource
    {
        public async IAsyncEnumerable<CacheItem> ReadAsync(CacheWarmupContext context, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            try
            {
                yield return new("one");
                await Task.CompletedTask;
                cancellationToken.ThrowIfCancellationRequested();
                yield return new("two");
            }
            finally { disposed.TrySetResult(); }
        }
    }

    private sealed class ObservedClock(TimeSpan interval) : TimeProvider
    {
        private readonly FakeTimeProvider clock = new();
        private readonly Channel<bool> delays = Channel.CreateUnbounded<bool>();

        public void Advance(TimeSpan duration) => this.clock.Advance(duration);

        public async Task WaitForDelayAsync(CancellationToken cancellationToken) =>
            await this.delays.Reader.ReadAsync(cancellationToken);

        public override DateTimeOffset GetUtcNow() => this.clock.GetUtcNow();

        public override long GetTimestamp() => this.clock.GetTimestamp();

        public override long TimestampFrequency => this.clock.TimestampFrequency;

        public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = this.clock.CreateTimer(callback, state, dueTime, period);
            if (dueTime == interval)
            {
                this.delays.Writer.TryWrite(true);
            }

            return timer;
        }
    }
}
