// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities;

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

/// <summary>Verifies automatic and explicit work through the hosted worker lifecycle.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~BackgroundWorkerServiceQueueTests</code></example>
public class BackgroundWorkerServiceQueueTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    /// <summary>Keeps routine ticks at Trace and surfaces incomplete work at Debug.</summary>
    /// <example><code>dotnet test --filter ExecuteIterationAsync_Periodic_LogsByOutcome</code></example>
    [Theory]
    [InlineData(BackgroundWorkOutcome.Succeeded, LogLevel.Trace)]
    [InlineData(BackgroundWorkOutcome.Partial, LogLevel.Debug)]
    [InlineData(BackgroundWorkOutcome.Failed, LogLevel.Debug)]
    public async Task ExecuteIterationAsync_Periodic_LogsByOutcome(BackgroundWorkOutcome outcome, LogLevel completionLevel)
    {
        using var services = CreateServices();
        using var lifetime = new TestLifetime();
        var logger = new CorrelationLogger();
        using var sut = new ProbeWorker(BackgroundWorkerServiceOptions.Periodic(Interval), lifetime, services,
            new ObservedClock(), (_, _) => Task.FromResult(outcome switch
            {
                BackgroundWorkOutcome.Failed => Result<int>.Failure(new Error("Sweep failed.")),
                BackgroundWorkOutcome.Partial => Result<int>.Success(-1),
                _ => Result<int>.Success(0),
            }), logger: logger);

        await StartAsync(sut, lifetime);
        await WaitUntilAsync(() => logger.Entries.Count == 2);
        await sut.StopAsync(default);

        var work = sut.GetWorkSnapshot().Recent.ShouldHaveSingleItem();
        work.Outcome.ShouldBe(outcome);
        logger.Entries.Select(entry => entry.Level).ShouldBe([LogLevel.Trace, completionLevel]);
        logger.Entries.ShouldAllBe(entry => entry.Id == work.CorrelationId && entry.Ambient == work.CorrelationId);
    }

    /// <summary>A periodic timer factory failure faults the worker and leaves finalization safe.</summary>
    /// <example><code>dotnet test --filter Periodic_ClockRejectsTimer_FaultsOnlyWorker</code></example>
    [Fact]
    public async Task Periodic_ClockRejectsTimer_FaultsOnlyWorker()
    {
        using var lifetime = new TestLifetime();
        using var sut = new PeriodicProbeWorker(lifetime, new ObservedClock(failFor: Interval));

        await sut.StartAsync(default);
        lifetime.Start();
        await sut.ExecuteTask.WaitAsync(TestTimeout);
        GC.Collect();
        GC.WaitForPendingFinalizers();

        sut.GetStatus().Lifecycle.ShouldBe(BackgroundWorkerLifecycle.Faulted);
        sut.GetWorkSnapshot().Recent.ShouldBeEmpty();
    }

    /// <summary>A logger scope that throws on disposal leaves a successful startup result intact.</summary>
    /// <example><code>dotnet test --filter Startup_LogScopeDisposeThrows_PreservesSuccessfulOutcome</code></example>
    [Fact]
    public async Task Startup_LogScopeDisposeThrows_PreservesSuccessfulOutcome()
    {
        using var services = CreateServices();
        using var lifetime = new TestLifetime();
        var logScope = Substitute.For<IDisposable>();
        logScope.When(scope => scope.Dispose()).Do(_ => throw new InvalidOperationException("Log scope could not be disposed."));
        using var sut = new ProbeWorker(BackgroundWorkerServiceOptions.StartupOnly(), lifetime, services,
            TimeProvider.System, Return(1), logger: new CallbackLogger(_ => { }, logScope));

        await sut.StartAsync(default);
        lifetime.Start();
        await sut.ExecuteTask.WaitAsync(TestTimeout);

        sut.GetStatus().Lifecycle.ShouldBe(BackgroundWorkerLifecycle.Completed);
        sut.GetWorkSnapshot().Recent.ShouldHaveSingleItem().Outcome.ShouldBe(BackgroundWorkOutcome.Succeeded);
        logScope.Received().Dispose();
    }

    /// <summary>Queued handler exceptions produce correlated errors alongside a safe failure receipt.</summary>
    /// <example><code>dotnet test --filter QueueOnly_HandlerThrows_LogsErrorWithWorkCorrelation</code></example>
    [Fact]
    public async Task QueueOnly_HandlerThrows_LogsErrorWithWorkCorrelation()
    {
        using var services = CreateServices();
        using var lifetime = new TestLifetime();
        var logger = new CorrelationLogger();
        using var sut = new ProbeWorker(BackgroundWorkerServiceOptions.QueueOnly(1), lifetime, services,
            TimeProvider.System, automatic: null, logger: logger);
        await StartAsync(sut, lifetime);
        using var caller = CorrelationId.BeginScope("failed-queue-request");

        var receipt = sut.Submit((_, _) => throw new InvalidOperationException("Handler failed.")).Value;
        var result = await receipt.Completion.WaitAsync(TestTimeout);
        await WaitUntilAsync(() => logger.Entries.Any(entry => entry.Level == LogLevel.Error));

        result.IsFailure.ShouldBeTrue();
        var error = logger.Entries.Single(entry => entry.Level == LogLevel.Error);
        error.Id.ShouldBe("failed-queue-request");
        error.Ambient.ShouldBe(error.Id);
        await sut.StopAsync(default);
    }

    /// <summary>Explicit requests and due automatic work share one FIFO and dispose individual scopes.</summary>
    /// <example><code>dotnet test --filter Combined_UsesOneFifoAndTypedScopedResults</code></example>
    [Fact]
    public async Task Combined_UsesOneFifoAndTypedScopedResults()
    {
        using var services = CreateServices();
        var clock = new ObservedClock();
        using var lifetime = new TestLifetime();
        var order = new ConcurrentQueue<string>();
        var scopes = new ConcurrentBag<ProbeScope>();
        var hold = NewSignal();
        var entered = NewSignal();
        const string CallerCorrelation = "reports-caller";
        string automaticCorrelation = null;
        var options = BackgroundWorkerServiceOptions.Combined(Interval, queueCapacity: 3);
        options.StartupDelay = Interval;

        using var sut = new ProbeWorker(options, lifetime, services, clock, (scope, _) =>
        {
            order.Enqueue("automatic");
            automaticCorrelation = CorrelationId.Current;
            scopes.Add(scope);
            return Task.FromResult(Result<int>.Success(-1));
        });

        await sut.StartAsync(default);
        sut.Submit(Return(0)).IsFailure.ShouldBeTrue();
        lifetime.Start();
        await clock.WaitForTimerAsync(Interval);
        using var caller = CorrelationId.BeginScope(CallerCorrelation);
        var first = sut.Submit(async (scope, token) =>
        {
            order.Enqueue("first");
            scopes.Add(scope);
            entered.SetResult();
            await hold.Task.WaitAsync(token);
            return Result<int>.Success(1);
        }).Value;
        await entered.Task.WaitAsync(TestTimeout);

        var text = sut.SubmitText((scope, _) =>
        {
            order.Enqueue("text");
            scopes.Add(scope);
            return Task.FromResult(Result<string>.Success(CorrelationId.Current));
        }).Value;
        clock.Advance(Interval);
        await WaitUntilAsync(() => sut.GetWorkSnapshot().Pending.Any(work => work.Trigger == BackgroundWorkTrigger.Periodic));
        var last = (await sut.SubmitAsync((scope, _) =>
        {
            order.Enqueue("last");
            scopes.Add(scope);
            return Task.FromResult(Result<int>.Success(3));
        })).Value;
        hold.SetResult();

        (await first.Completion.WaitAsync(TestTimeout)).Value.ShouldBe(1);
        (await text.Completion.WaitAsync(TestTimeout)).Value.ShouldBe(CallerCorrelation);
        (await last.Completion.WaitAsync(TestTimeout)).Value.ShouldBe(3);
        order.ToArray().ShouldBe(["first", "text", "automatic", "last"]);
        scopes.Distinct().Count().ShouldBe(4);
        scopes.ShouldAllBe(scope => scope.Disposed);

        var history = sut.GetWorkSnapshot().Recent;
        var automatic = history.Single(work => work.Trigger == BackgroundWorkTrigger.Periodic);
        automatic.OperationName.ShouldBe(sut.GetWorkStatus(first.RequestId).OperationName);
        automatic.RequestId.ShouldNotBe(first.RequestId);
        automatic.CorrelationId.ShouldBe(automaticCorrelation);
        automatic.CorrelationId.ShouldNotBe(CallerCorrelation);
        CorrelationId.IsValid(automatic.CorrelationId).ShouldBeTrue();
        sut.GetWorkStatus(first.RequestId).CorrelationId.ShouldBe(CallerCorrelation);
        sut.GetWorkStatus(last.RequestId).CorrelationId.ShouldBe(CallerCorrelation);
        automatic.Outcome.ShouldBe(BackgroundWorkOutcome.Partial);
        sut.GetStatus().Health.ShouldBe(HealthStatus.Healthy);
        await sut.StopAsync(default);
    }

    /// <summary>Correlates handler logs and terminal logs for requests cancelled before execution.</summary>
    /// <example><code>dotnet test --filter Correlation_ExecutionAndPendingCancellation_ScopeLogs</code></example>
    [Fact]
    public async Task Correlation_ExecutionAndPendingCancellation_ScopeLogs()
    {
        using var services = CreateServices();
        using var lifetime = new TestLifetime();
        var logger = new CorrelationLogger();
        using var sut = new ProbeWorker(BackgroundWorkerServiceOptions.QueueOnly(1), lifetime, services,
            TimeProvider.System, automatic: null, logger: logger);
        await StartAsync(sut, lifetime);
        var entered = NewSignal();
        var release = NewSignal();
        var first = sut.Submit(async (_, token) =>
        {
            ((ILogger)logger).LogInformation("Handler running");
            entered.SetResult();
            await release.Task.WaitAsync(token);
            return Result<int>.Success(1);
        }).Value;
        await entered.Task.WaitAsync(TestTimeout);

        try
        {
            using var caller = CorrelationId.BeginScope("cancelled-submission");
            var pending = sut.Submit(Return(2)).Value;
            sut.TryCancelWork(pending.RequestId).ShouldBeTrue();
            await WaitUntilAsync(() => logger.Entries.Any(entry => entry.Message.Contains(pending.RequestId.ToString(), StringComparison.Ordinal)));

            var terminal = logger.Entries.Single(entry => entry.Message.Contains(pending.RequestId.ToString(), StringComparison.Ordinal));
            terminal.Message.ShouldContain("Cancelled");
            terminal.Level.ShouldBe(LogLevel.Debug);
            terminal.Id.ShouldBe("cancelled-submission");
            terminal.Ambient.ShouldBe(terminal.Id);
            var handler = logger.Entries.Single(entry => entry.Message == "Handler running");
            handler.Id.ShouldBe(sut.GetWorkStatus(first.RequestId).CorrelationId);
            handler.Ambient.ShouldBe(handler.Id);
            CorrelationId.IsValid(handler.Id).ShouldBeTrue();
            var start = logger.Entries.Single(entry => entry.Message.StartsWith("Background work started", StringComparison.Ordinal));
            start.Level.ShouldBe(LogLevel.Debug);
            start.Id.ShouldBe(handler.Id);
        }
        finally
        {
            release.TrySetResult();
        }

        await sut.StopAsync(default);
    }

    /// <summary>Cancellation of a caller affects only an admission that is still waiting for capacity.</summary>
    /// <example><code>dotnet test --filter QueueOnly_WaitsForCapacityAndCancelsOnlyBeforeAdmission</code></example>
    [Fact]
    public async Task QueueOnly_WaitsForCapacityAndCancelsOnlyBeforeAdmission()
    {
        using var services = CreateServices();
        using var lifetime = new TestLifetime();
        using var sut = new QueueOnlyWorker(lifetime, services);
        await StartAsync(sut, lifetime);
        var started = NewSignal();
        var release = NewSignal();
        var active = sut.Submit(async (_, token) =>
        {
            started.SetResult();
            await release.Task.WaitAsync(token);
            return Result<int>.Success(1);
        }).Value;
        await started.Task.WaitAsync(TestTimeout);

        var waiting = sut.Submit(Return(2)).Value;
        sut.Submit(Return(3)).Errors.ShouldContain(error => error is ServiceUnavailableError);
        using var cancel = new CancellationTokenSource();
        var cancelled = sut.SubmitAsync(Return(4), cancel.Token).AsTask();
        cancelled.IsCompleted.ShouldBeFalse();
        cancel.Cancel();
        (await cancelled.WaitAsync(TestTimeout)).Errors.ShouldContain(error => error is OperationCancelledError);

        using var acceptedCaller = new CancellationTokenSource();
        var eventual = sut.SubmitAsync(Return(5), acceptedCaller.Token).AsTask();
        eventual.IsCompleted.ShouldBeFalse();
        release.SetResult();

        var accepted = (await eventual.WaitAsync(TestTimeout)).Value;
        acceptedCaller.Cancel();
        (await active.Completion.WaitAsync(TestTimeout)).Value.ShouldBe(1);
        (await waiting.Completion.WaitAsync(TestTimeout)).Value.ShouldBe(2);
        (await accepted.Completion.WaitAsync(TestTimeout)).Value.ShouldBe(5);
        await sut.StopAsync(default);
    }

    /// <summary>Per-ID cancellation settles pending work and keeps the active slot reserved until the handler exits.</summary>
    /// <example><code>dotnet test --filter TryCancelWork_SettlesPendingAndSignalsActiveCooperatively</code></example>
    [Fact]
    public async Task TryCancelWork_SettlesPendingAndSignalsActiveCooperatively()
    {
        using var services = CreateServices();
        using var lifetime = new TestLifetime();
        using var sut = new QueueOnlyWorker(lifetime, services, capacity: 2);
        await StartAsync(sut, lifetime);
        var entered = NewSignal();
        var noticed = NewSignal();
        var release = NewSignal();
        var active = sut.Submit(async (_, token) =>
        {
            using var registration = token.Register(() => noticed.TrySetResult());
            entered.TrySetResult();
            await release.Task;
            return Result<int>.Success(1);
        }).Value;
        await entered.Task.WaitAsync(TestTimeout);
        var pending = sut.Submit((_, _) => throw new InvalidOperationException("Cancelled work started.")).Value;
        var next = sut.Submit(Return(2)).Value;

        sut.TryCancelWork(pending.RequestId).ShouldBeTrue();
        (await pending.Completion.WaitAsync(TestTimeout)).Errors.ShouldContain(error => error is OperationCancelledError);
        sut.GetStatus().QueueDepth.ShouldBe(2);
        sut.TryCancelWork(active.RequestId).ShouldBeTrue();
        await noticed.Task.WaitAsync(TestTimeout);
        next.Completion.IsCompleted.ShouldBeFalse();
        sut.TryCancelWork(active.RequestId).ShouldBeFalse();
        sut.TryCancelWork(pending.RequestId).ShouldBeFalse();
        release.SetResult();

        (await active.Completion.WaitAsync(TestTimeout)).Value.ShouldBe(1);
        (await next.Completion.WaitAsync(TestTimeout)).Value.ShouldBe(2);
        sut.GetWorkStatus(active.RequestId).CancellationReason.ShouldBe(BackgroundWorkCancellationReason.Requested);
        sut.GetWorkStatus(active.RequestId).Outcome.ShouldBe(BackgroundWorkOutcome.Succeeded);
        sut.GetWorkStatus(pending.RequestId).Outcome.ShouldBe(BackgroundWorkOutcome.Cancelled);
        await sut.StopAsync(default);
    }

    /// <summary>Queue age and execution timeout create distinct outcomes and emit one terminal metric per item.</summary>
    /// <example><code>dotnet test --filter Deadline_SeparatesExpiryAndExecutionTimeout</code></example>
    [Fact]
    public async Task Deadline_SeparatesExpiryAndExecutionTimeout()
    {
        var measurements = new ConcurrentBag<(string Name, string Outcome)>();
        var gauges = new ConcurrentQueue<(string Name, int Value)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == Metrics.MeterName && instrument.Name.StartsWith("bdk_background_worker_", StringComparison.Ordinal))
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
        {
            if (tags.ToArray().Any(tag => tag.Key == "service" && Equals(tag.Value, nameof(QueueOnlyWorker))))
            {
                measurements.Add((instrument.Name, tags.ToArray().Single(tag => tag.Key == "outcome").Value?.ToString()));
            }
        });
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) =>
        {
            if (tags.ToArray().Any(tag => tag.Key == "service" && Equals(tag.Value, nameof(QueueOnlyWorker))))
            {
                measurements.Add((instrument.Name, tags.ToArray().Single(tag => tag.Key == "outcome").Value?.ToString()));
            }
        });
        listener.SetMeasurementEventCallback<int>((instrument, value, tags, _) =>
        {
            if (tags.ToArray().Any(tag => tag.Key == "service" && Equals(tag.Value, nameof(QueueOnlyWorker))))
            {
                gauges.Enqueue((instrument.Name, value));
            }
        });
        listener.Start();

        var clock = new ObservedClock();
        using var services = CreateServices();
        using var lifetime = new TestLifetime();
        using var sut = new QueueOnlyWorker(lifetime, services, capacity: 2, clock: clock);
        await StartAsync(sut, lifetime);
        var entered = NewSignal();
        var active = sut.Submit(async (_, token) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Result<int>.Success(1);
        }, new() { ExecutionTimeout = Interval }).Value;
        await entered.Task.WaitAsync(TestTimeout);
        var pending = sut.Submit((_, _) => throw new InvalidOperationException("Expired work started."), new() { MaxQueueAge = Interval }).Value;
        listener.RecordObservableInstruments();
        clock.Advance(Interval);

        (await active.Completion.WaitAsync(TestTimeout)).Errors.ShouldContain(error => error is TimeoutError);
        (await pending.Completion.WaitAsync(TestTimeout)).Errors.ShouldContain(error => error is TimeoutError);
        sut.GetWorkStatus(active.RequestId).Outcome.ShouldBe(BackgroundWorkOutcome.TimedOut);
        sut.GetWorkStatus(pending.RequestId).Outcome.ShouldBe(BackgroundWorkOutcome.Expired);
        sut.GetStatus().LastWorkOutcome.ShouldBe(BackgroundWorkOutcome.TimedOut);
        await WaitUntilAsync(() => measurements.Contains(("bdk_background_worker_completed", "expired")));
        measurements.Count(item => item == ("bdk_background_worker_completed", "timedout")).ShouldBe(1);
        measurements.Count(item => item == ("bdk_background_worker_completed", "expired")).ShouldBe(1);
        measurements.Count(item => item.Name == "bdk_background_worker_duration").ShouldBe(1);
        measurements.Count(item => item.Name == "bdk_background_worker_queue_wait").ShouldBe(1);
        gauges.ShouldContain(("bdk_background_worker_active", 1));
        gauges.ShouldContain(("bdk_background_worker_queue_depth", 1));
        gauges.ShouldContain(("bdk_background_worker_queue_capacity", 2));
        await sut.StopAsync(default);
        sut.Dispose();
        gauges.Clear();
        listener.RecordObservableInstruments();
        gauges.ShouldBeEmpty();
    }

    /// <summary>A failure while arming the execution deadline settles only the affected invocation.</summary>
    /// <example><code>dotnet test --filter Deadline_TimerCreationFailureSettlesReceipt</code></example>
    [Fact]
    public async Task Deadline_TimerCreationFailureSettlesReceipt()
    {
        using var services = CreateServices();
        using var lifetime = new TestLifetime();
        using var sut = new QueueOnlyWorker(lifetime, services, clock: new ObservedClock(failFor: Interval));
        await StartAsync(sut, lifetime);

        var failed = sut.Submit(Return(1), new() { ExecutionTimeout = Interval }).Value;
        (await failed.Completion.WaitAsync(TestTimeout)).IsFailure.ShouldBeTrue();
        sut.GetWorkStatus(failed.RequestId).Outcome.ShouldBe(BackgroundWorkOutcome.Failed);
        (await sut.Submit(Return(2)).Value.Completion.WaitAsync(TestTimeout)).Value.ShouldBe(2);
        sut.GetStatus().Health.ShouldBe(HealthStatus.Healthy);
        await sut.StopAsync(default);
    }

    /// <summary>A clock fault while claiming work settles the invocation and faults the worker.</summary>
    /// <example><code>dotnet test --filter Consume_ClaimClockFault_SettlesWorkAndFaultsWorker</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Consume_ClaimClockFault_SettlesWorkAndFaultsWorker(bool automatic)
    {
        using var services = CreateServices();
        using var lifetime = new TestLifetime();
        var clock = new ObservedClock(failUtcFromRead: 2);
        var options = automatic
            ? BackgroundWorkerServiceOptions.Combined(Interval, queueCapacity: 1)
            : BackgroundWorkerServiceOptions.QueueOnly(1);
        using var sut = new ProbeWorker(options, lifetime, services, clock, Return(0));
        await sut.StartAsync(default);
        lifetime.Start();

        BackgroundWorkReceipt<int> receipt = null;
        if (!automatic)
        {
            await WaitUntilAsync(() => sut.GetStatus().IsRunning);
            receipt = sut.Submit(Return(1)).Value;
        }

        var error = await Should.ThrowAsync<InvalidOperationException>(() => sut.ExecuteTask.WaitAsync(TestTimeout));
        error.Message.ShouldBe("The worker clock could not read UTC.");
        sut.GetStatus().Lifecycle.ShouldBe(BackgroundWorkerLifecycle.Faulted);
        var status = sut.GetWorkSnapshot().Recent.Single();
        status.Outcome.ShouldBe(BackgroundWorkOutcome.Failed);
        status.StartedAt.ShouldBeNull();
        if (receipt is not null)
        {
            (await receipt.Completion.WaitAsync(TestTimeout)).IsFailure.ShouldBeTrue();
            status.RequestId.ShouldBe(receipt.RequestId);
        }
    }

    /// <summary>Rejects intervals and other schedule values that the timer cannot represent.</summary>
    /// <example><code>dotnet test --filter Constructor_UnsupportedScheduleDuration_RejectsOptions</code></example>
    [Theory]
    [InlineData(nameof(BackgroundWorkerServiceOptions.StartupDelay))]
    [InlineData(nameof(BackgroundWorkerServiceOptions.Interval))]
    [InlineData(nameof(BackgroundWorkerServiceOptions.StartupRetryDelay))]
    [InlineData(nameof(BackgroundWorkerServiceOptions.StopTimeout))]
    public void Constructor_UnsupportedScheduleDuration_RejectsOptions(string option)
    {
        using var services = CreateServices();
        using var lifetime = new TestLifetime();
        var tooLong = TimeSpan.FromDays(60);
        var options = option switch
        {
            nameof(BackgroundWorkerServiceOptions.StartupDelay) => new() { StartupDelay = tooLong },
            nameof(BackgroundWorkerServiceOptions.Interval) => new() { Interval = tooLong },
            nameof(BackgroundWorkerServiceOptions.StartupRetryDelay) => new BackgroundWorkerServiceOptions
            {
                Schedule = BackgroundWorkerSchedule.StartupOnly,
                StartupRetryDelay = tooLong,
            },
            _ => new() { StopTimeout = tooLong },
        };

        Should.Throw<ArgumentOutOfRangeException>(() =>
        {
            using var sut = new ProbeWorker(options, lifetime, services, TimeProvider.System, Return(0));
        }).ParamName.ShouldBe(option);
    }

    /// <summary>Rejects an unsupported execution timeout before admitting the request.</summary>
    /// <example><code>dotnet test --filter Enqueue_UnsupportedExecutionTimeout_RejectsBeforeAdmission</code></example>
    [Fact]
    public async Task Enqueue_UnsupportedExecutionTimeout_RejectsBeforeAdmission()
    {
        using var services = CreateServices();
        using var lifetime = new TestLifetime();
        using var sut = new QueueOnlyWorker(lifetime, services);
        await StartAsync(sut, lifetime);

        Should.Throw<ArgumentOutOfRangeException>(() => sut.Submit(Return(1), new() { ExecutionTimeout = TimeSpan.FromDays(60) }))
            .ParamName.ShouldBe(nameof(BackgroundWorkOptions.ExecutionTimeout));
        sut.GetWorkSnapshot().Recent.ShouldBeEmpty();
        var accepted = sut.Submit(Return(2), new()
        {
            ExecutionTimeout = TimeSpan.FromMilliseconds(uint.MaxValue - 1),
            MaxQueueAge = TimeSpan.FromDays(60),
        }).Value;
        (await accepted.Completion.WaitAsync(TestTimeout)).Value.ShouldBe(2);
        await sut.StopAsync(default);
    }

    /// <summary>A blocked completion logger leaves the execution slot available for the next request.</summary>
    /// <example><code>dotnet test --filter Completion_BlockedLogger_ContinuesProcessingWork</code></example>
    [Fact]
    public async Task Completion_BlockedLogger_ContinuesProcessingWork()
    {
        using var services = CreateServices();
        using var lifetime = new TestLifetime();
        var loggerEntered = NewSignal();
        var releaseLogger = NewSignal();
        var logger = new CallbackLogger(message =>
        {
            if (!message.StartsWith("Background work finished", StringComparison.Ordinal))
            {
                return;
            }

            loggerEntered.TrySetResult();
            releaseLogger.Task.GetAwaiter().GetResult();
        });
        using var sut = new ProbeWorker(BackgroundWorkerServiceOptions.QueueOnly(1), lifetime, services,
            TimeProvider.System, automatic: null, logger: logger);
        await StartAsync(sut, lifetime);

        try
        {
            var first = sut.Submit(Return(1)).Value;
            (await first.Completion.WaitAsync(TestTimeout)).Value.ShouldBe(1);
            await loggerEntered.Task.WaitAsync(TestTimeout);

            var second = sut.Submit(Return(2)).Value;
            (await second.Completion.WaitAsync(TestTimeout)).Value.ShouldBe(2);
            await sut.StopAsync(default).WaitAsync(TestTimeout);
        }
        finally
        {
            releaseLogger.TrySetResult();
        }
    }

    /// <summary>Shutdown settles accepted work exactly once and releases a blocked producer.</summary>
    /// <example><code>dotnet test --filter StopAsync_ClosesAdmissionAndDiscardsPendingWork</code></example>
    [Fact]
    public async Task StopAsync_ClosesAdmissionAndDiscardsPendingWork()
    {
        using var services = CreateServices();
        using var lifetime = new TestLifetime();
        using var sut = new QueueOnlyWorker(lifetime, services);
        await StartAsync(sut, lifetime);
        var entered = NewSignal();
        var active = sut.Submit(async (_, token) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Result<int>.Success(1);
        }).Value;
        await entered.Task.WaitAsync(TestTimeout);
        var waiting = sut.Submit((_, _) => throw new InvalidOperationException("Pending work started.")).Value;
        var producer = sut.SubmitAsync(Return(3)).AsTask();

        await sut.StopAsync(default).WaitAsync(TestTimeout);

        (await producer.WaitAsync(TestTimeout)).IsFailure.ShouldBeTrue();
        (await waiting.Completion.WaitAsync(TestTimeout)).Errors.ShouldContain(error => error is OperationCancelledError);
        (await active.Completion.WaitAsync(TestTimeout)).Errors.ShouldContain(error => error is OperationCancelledError);
        sut.GetStatus().Lifecycle.ShouldBe(BackgroundWorkerLifecycle.Stopped);
        sut.GetStatus().QueueDepth.ShouldBe(0);
        sut.GetWorkSnapshot().Recent.Count.ShouldBe(2);
        sut.Submit(Return(4)).IsFailure.ShouldBeTrue();
    }

    /// <summary>Shutdown bounds its wait while active work cooperates and discards an admitted periodic invocation.</summary>
    /// <example><code>dotnet test --filter StopAsync_RespectsTimeoutWithAutomaticWorkWaiting</code></example>
    [Fact]
    public async Task StopAsync_RespectsTimeoutWithAutomaticWorkWaiting()
    {
        using var services = CreateServices();
        using var lifetime = new TestLifetime();
        var clock = new ObservedClock();
        var options = BackgroundWorkerServiceOptions.Combined(Interval, 1);
        options.StartupDelay = Interval;
        options.StopTimeout = TimeSpan.FromSeconds(3);
        var automaticCalls = 0;
        using var sut = new ProbeWorker(options, lifetime, services, clock, (_, _) =>
        {
            Interlocked.Increment(ref automaticCalls);
            return Task.FromResult(Result<int>.Success(1));
        });
        await StartAsync(sut, lifetime);
        await clock.WaitForTimerAsync(Interval);
        var entered = NewSignal();
        var cancelled = NewSignal();
        var release = NewSignal();
        var active = sut.Submit(async (_, token) =>
        {
            using var registration = token.Register(() => cancelled.TrySetResult());
            entered.SetResult();
            await release.Task;
            return Result<int>.Success(2);
        }).Value;
        await entered.Task.WaitAsync(TestTimeout);
        clock.Advance(Interval);
        await WaitUntilAsync(() => sut.GetWorkSnapshot().Pending.Any(work => work.Trigger == BackgroundWorkTrigger.Periodic));

        try
        {
            var stop = sut.StopAsync(default);
            await cancelled.Task.WaitAsync(TestTimeout);
            await clock.WaitForTimerAsync(options.StopTimeout);
            stop.IsCompleted.ShouldBeFalse();
            clock.Advance(options.StopTimeout);
            await stop.WaitAsync(TestTimeout);

            sut.ExecuteTask.IsCompleted.ShouldBeFalse();
            sut.GetStatus().Lifecycle.ShouldBe(BackgroundWorkerLifecycle.Stopping);
            sut.GetWorkSnapshot().Recent.Single().Outcome.ShouldBe(BackgroundWorkOutcome.Cancelled);
            automaticCalls.ShouldBe(0);
        }
        finally
        {
            release.TrySetResult();
            await sut.ExecuteTask.WaitAsync(TestTimeout);
        }

        (await active.Completion.WaitAsync(TestTimeout)).Value.ShouldBe(2);
        sut.GetStatus().Lifecycle.ShouldBe(BackgroundWorkerLifecycle.Stopped);
    }

    /// <summary>A failure to arm the stop timeout still cancels work and ends the automatic loop.</summary>
    /// <example><code>dotnet test --filter StopAsync_TimerCreationFails_StillStopsWorker</code></example>
    [Fact]
    public async Task StopAsync_TimerCreationFails_StillStopsWorker()
    {
        using var services = CreateServices();
        using var lifetime = new TestLifetime();
        var options = BackgroundWorkerServiceOptions.Combined(Interval, queueCapacity: 1);
        options.StartupDelay = Interval;
        var clock = new ObservedClock(failFor: options.StopTimeout);
        using var sut = new ProbeWorker(options, lifetime, services, clock, Return(0));
        await StartAsync(sut, lifetime);
        await clock.WaitForTimerAsync(Interval);
        var entered = NewSignal();
        var active = sut.Submit(async (_, token) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Result<int>.Success(1);
        }).Value;
        await entered.Task.WaitAsync(TestTimeout);
        var pending = sut.Submit(Return(2)).Value;

        var error = await Should.ThrowAsync<InvalidOperationException>(() => sut.StopAsync(default));

        error.Message.ShouldBe("The timer could not be created.");
        (await pending.Completion.WaitAsync(TestTimeout)).Errors.ShouldContain(item => item is OperationCancelledError);
        (await active.Completion.WaitAsync(TestTimeout)).Errors.ShouldContain(item => item is OperationCancelledError);
        await sut.ExecuteTask.WaitAsync(TestTimeout);
        sut.GetStatus().Lifecycle.ShouldBe(BackgroundWorkerLifecycle.Stopped);
        sut.Submit(Return(3)).IsFailure.ShouldBeTrue();
    }

    /// <summary>Pending receipts and the stop timeout remain independent of synchronous diagnostics observers.</summary>
    /// <example><code>dotnet test --filter StopAsync_StalledDiagnostics_DoNotDelayCancellationOrStopTimeout</code></example>
    [Fact]
    public async Task StopAsync_StalledDiagnostics_DoNotDelayCancellationOrStopTimeout()
    {
        var observerEntered = NewSignal();
        var observersFinished = NewSignal();
        var observedCancellations = 0;
        using var releaseObserver = new ManualResetEventSlim();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == Metrics.MeterName && instrument.Name == "bdk_background_worker_completed")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            var measurementTags = tags.ToArray();
            if (measurementTags.Any(tag => tag.Key == "service" && Equals(tag.Value, nameof(ProbeWorker)))
                && measurementTags.Any(tag => tag.Key == "outcome" && Equals(tag.Value, "cancelled")))
            {
                observerEntered.TrySetResult();
                releaseObserver.Wait(TestTimeout + TestTimeout);
                if (Interlocked.Increment(ref observedCancellations) == 2)
                {
                    observersFinished.TrySetResult();
                }
            }
        });
        listener.Start();
        using var services = CreateServices();
        using var lifetime = new TestLifetime();
        var clock = new ObservedClock();
        var options = BackgroundWorkerServiceOptions.QueueOnly(2);
        options.StopTimeout = TimeSpan.FromSeconds(1);
        using var sut = new ProbeWorker(options, lifetime, services, clock, automatic: null);
        await StartAsync(sut, lifetime);
        var started = NewSignal();
        var releaseWork = NewSignal();
        var active = sut.Submit(async (_, _) =>
        {
            started.SetResult();
            await releaseWork.Task;
            return Result<int>.Success(1);
        }).Value;
        await started.Task.WaitAsync(TestTimeout);
        var first = sut.Submit(Return(2)).Value;
        var second = sut.Submit(Return(3)).Value;
        var stop = Task.Run(() => sut.StopAsync(default));

        try
        {
            await observerEntered.Task.WaitAsync(TestTimeout);
            (await first.Completion.WaitAsync(TestTimeout)).Errors.ShouldContain(error => error is OperationCancelledError);
            (await second.Completion.WaitAsync(TestTimeout)).Errors.ShouldContain(error => error is OperationCancelledError);
            await clock.WaitForTimerAsync(options.StopTimeout);
            stop.IsCompleted.ShouldBeFalse();
            clock.Advance(options.StopTimeout);
            await stop.WaitAsync(TestTimeout);

            sut.ExecuteTask.IsCompleted.ShouldBeFalse();
            sut.GetStatus().QueueDepth.ShouldBe(0);
            Volatile.Read(ref observedCancellations).ShouldBe(0);
        }
        finally
        {
            releaseObserver.Set();
            releaseWork.SetResult();
            await stop.WaitAsync(TestTimeout);
            await sut.ExecuteTask.WaitAsync(TestTimeout);
        }

        (await active.Completion.WaitAsync(TestTimeout)).Value.ShouldBe(1);
        await observersFinished.Task.WaitAsync(TestTimeout);
        observedCancellations.ShouldBe(2);
    }

    /// <summary>A delayed host shutdown callback cannot leave a window for admission or dequeue.</summary>
    /// <example><code>dotnet test --filter ApplicationStopping_ClosesAdmissionBeforeCallbacksFinish</code></example>
    [Fact]
    public async Task ApplicationStopping_ClosesAdmissionBeforeCallbacksFinish()
    {
        using var services = CreateServices();
        using var lifetime = new TestLifetime();
        using var sut = new QueueOnlyWorker(lifetime, services);
        await StartAsync(sut, lifetime);
        var entered = NewSignal();
        var release = NewSignal();
        var active = sut.Submit(async (_, _) =>
        {
            entered.SetResult();
            await release.Task;
            return Result<int>.Success(1);
        }).Value;
        await entered.Task.WaitAsync(TestTimeout);
        var pending = sut.Submit((_, _) => throw new InvalidOperationException("Pending work started.")).Value;
        var callbackStarted = NewSignal();
        var finishCallback = NewSignal();
        using var callback = lifetime.ApplicationStopping.Register(() =>
        {
            callbackStarted.SetResult();
            finishCallback.Task.WaitAsync(TestTimeout).GetAwaiter().GetResult();
        });
        var shutdown = Task.Run(lifetime.StopApplication);
        try
        {
            await callbackStarted.Task.WaitAsync(TestTimeout);

            sut.Submit(Return(3)).Errors.ShouldContain(error => error is ServiceUnavailableError);
            release.SetResult();
            (await active.Completion.WaitAsync(TestTimeout)).Value.ShouldBe(1);
            (await pending.Completion.WaitAsync(TestTimeout)).Errors.ShouldContain(error => error is OperationCancelledError);
        }
        finally
        {
            release.TrySetResult();
            finishCallback.SetResult();
            await shutdown.WaitAsync(TestTimeout);
            await sut.StopAsync(default);
        }
    }

    /// <summary>Cancellation, dequeue, and shutdown races leave one terminal record for each accepted request.</summary>
    /// <example><code>dotnet test --filter CancelAndStop_SettleEachAcceptedRequestOnce</code></example>
    [Fact]
    public async Task CancelAndStop_SettleEachAcceptedRequestOnce()
    {
        using var services = CreateServices();
        using var lifetime = new TestLifetime();
        using var sut = new QueueOnlyWorker(lifetime, services);
        await StartAsync(sut, lifetime);
        var entered = NewSignal();
        var release = NewSignal();
        var held = sut.Submit(async (_, token) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(token);
            return Result<int>.Success(1);
        }).Value;
        await entered.Task.WaitAsync(TestTimeout);
        var queued = sut.Submit(Return(2)).Value;
        var race = NewSignal();

        var cancel = Task.Run(async () =>
        {
            await race.Task;
            sut.TryCancelWork(queued.RequestId);
        });
        var stop = Task.Run(async () =>
        {
            await race.Task;
            await sut.StopAsync(default);
        });
        race.SetResult();
        release.SetResult();
        await Task.WhenAll(cancel, stop, held.Completion, queued.Completion).WaitAsync(TestTimeout);

        var recent = sut.GetWorkSnapshot().Recent;
        recent.Count(work => work.RequestId == held.RequestId).ShouldBe(1);
        recent.Count(work => work.RequestId == queued.RequestId).ShouldBe(1);
        sut.GetStatus().ActiveWorkCount.ShouldBe(0);
    }

    /// <summary>Terminal metadata is bounded while the receipt remains usable after eviction.</summary>
    /// <example><code>dotnet test --filter GetWorkSnapshot_RetainsOnlyConfiguredTerminalMetadata</code></example>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task GetWorkSnapshot_RetainsOnlyConfiguredTerminalMetadata(int capacity)
    {
        using var services = CreateServices();
        using var lifetime = new TestLifetime();
        var options = BackgroundWorkerServiceOptions.QueueOnly(2);
        options.WorkHistoryCapacity = capacity;
        using var sut = new ProbeWorker(options, lifetime, services, TimeProvider.System, automatic: null);
        await StartAsync(sut, lifetime);

        var first = sut.Submit(Return(1)).Value;
        var second = sut.Submit(Return(2)).Value;
        await second.Completion.WaitAsync(TestTimeout);

        sut.GetWorkSnapshot().Recent.Count.ShouldBe(capacity);
        sut.GetWorkStatus(first.RequestId).ShouldBeNull();
        (await first.Completion.WaitAsync(TestTimeout)).Value.ShouldBe(1);
        if (capacity > 0)
        {
            sut.GetWorkStatus(second.RequestId).Outcome.ShouldBe(BackgroundWorkOutcome.Succeeded);
        }

        await sut.StopAsync(default);
    }

    /// <summary>A startup-only direct worker completes after one invocation and is healthy when intentionally inactive.</summary>
    /// <example><code>dotnet test --filter StartupOnly_DirectWorkerCompletesAfterApplicationStartedAndDelay</code></example>
    [Fact]
    public async Task StartupOnly_DirectWorkerCompletesAfterApplicationStartedAndDelay()
    {
        using var services = CreateServices();
        using var lifetime = new TestLifetime();
        var clock = new ObservedClock();
        var runs = 0;
        var options = BackgroundWorkerServiceOptions.StartupOnly();
        options.Interval = TimeSpan.Zero;
        options.StartupDelay = Interval;
        using var sut = new ProbeWorker(options, lifetime, services, clock, (_, _) =>
        {
            Interlocked.Increment(ref runs);
            return Task.FromResult(Result<int>.Success(1));
        });
        var health = new BackgroundServiceHealthCheck<ProbeWorker>([sut], lifetime);

        await sut.StartAsync(default);
        await WaitUntilAsync(() => sut.GetStatus().Lifecycle == BackgroundWorkerLifecycle.Starting);
        clock.Advance(Interval);
        runs.ShouldBe(0);
        lifetime.Start();
        await clock.WaitForTimerAsync(Interval);
        clock.Advance(Interval);
        await sut.ExecuteTask.WaitAsync(TestTimeout);

        runs.ShouldBe(1);
        sut.GetStatus().Lifecycle.ShouldBe(BackgroundWorkerLifecycle.Completed);
        sut.GetStatus().StartupWorkCompleted.ShouldBeTrue();
        sut.GetWorkSnapshot().Recent.Single().Trigger.ShouldBe(BackgroundWorkTrigger.Startup);
        (await health.CheckHealthAsync(new())).Status.ShouldBe(HealthStatus.Healthy);
    }

    /// <summary>Direct startup work observes its deadline and retains the actual result if the handler returns one.</summary>
    /// <example><code>dotnet test --filter StartupOnly_DirectDeadlinePreservesReturnedOutcome</code></example>
    [Theory]
    [InlineData(true, BackgroundWorkOutcome.Succeeded)]
    [InlineData(false, BackgroundWorkOutcome.TimedOut)]
    public async Task StartupOnly_DirectDeadlinePreservesReturnedOutcome(bool returnResult, BackgroundWorkOutcome outcome)
    {
        using var services = CreateServices();
        using var lifetime = new TestLifetime();
        var clock = new ObservedClock();
        var entered = NewSignal();
        var cancelled = NewSignal();
        var release = NewSignal();
        var options = BackgroundWorkerServiceOptions.StartupOnly();
        options.AutomaticWorkOptions = new() { ExecutionTimeout = Interval };
        using var sut = new ProbeWorker(options, lifetime, services, clock, async (_, token) =>
        {
            using var registration = token.Register(() => cancelled.TrySetResult());
            entered.SetResult();
            await release.Task;
            if (!returnResult)
            {
                token.ThrowIfCancellationRequested();
            }

            return Result<int>.Success(1);
        });
        await sut.StartAsync(default);
        lifetime.Start();
        await entered.Task.WaitAsync(TestTimeout);

        clock.Advance(Interval);
        await cancelled.Task.WaitAsync(TestTimeout);
        sut.GetStatus().ActiveWorkCount.ShouldBe(1);
        release.SetResult();
        await sut.ExecuteTask.WaitAsync(TestTimeout);

        var work = sut.GetWorkSnapshot().Recent.Single();
        work.Outcome.ShouldBe(outcome);
        work.CancellationReason.ShouldBe(BackgroundWorkCancellationReason.ExecutionTimeout);
        sut.GetStatus().StartupWorkCompleted.ShouldBeTrue();
    }

    /// <summary>Stopping before startup skips the callback and an unexpected callback exception remains observable.</summary>
    /// <example><code>dotnet test --filter StartupOnly_ReportsShutdownOrCallbackFailure</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartupOnly_ReportsShutdownOrCallbackFailure(bool stopBeforeDelay)
    {
        using var services = CreateServices();
        using var lifetime = new TestLifetime();
        var clock = new ObservedClock();
        var calls = 0;
        var options = BackgroundWorkerServiceOptions.StartupOnly();
        options.StartupDelay = Interval;
        using var sut = new ProbeWorker(options, lifetime, services, clock, (_, _) =>
        {
            Interlocked.Increment(ref calls);
            throw new InvalidOperationException("Startup failed.");
        });
        await StartAsync(sut, lifetime);
        await clock.WaitForTimerAsync(Interval);

        if (stopBeforeDelay)
        {
            await sut.StopAsync(default).WaitAsync(TestTimeout);
            clock.Advance(Interval);
            calls.ShouldBe(0);
            sut.GetStatus().Lifecycle.ShouldBe(BackgroundWorkerLifecycle.Stopped);
        }
        else
        {
            clock.Advance(Interval);
            await Should.ThrowAsync<InvalidOperationException>(async () => await sut.ExecuteTask.WaitAsync(TestTimeout));
            calls.ShouldBe(1);
            sut.GetStatus().Lifecycle.ShouldBe(BackgroundWorkerLifecycle.Faulted);
            sut.GetStatus().Health.ShouldBe(HealthStatus.Unhealthy);
        }

        sut.GetStatus().StartupWorkCompleted.ShouldBeFalse();
    }

    /// <summary>Startup retries release the FIFO between attempts and leave it open when startup finishes.</summary>
    /// <example><code>dotnet test --filter StartupOnly_QueuedRetryLeavesConsumerAvailable</code></example>
    [Fact]
    public async Task StartupOnly_QueuedRetryLeavesConsumerAvailable()
    {
        using var services = CreateServices();
        using var lifetime = new TestLifetime();
        var clock = new ObservedClock();
        var startupRuns = 0;
        var options = BackgroundWorkerServiceOptions.StartupOnly(queueCapacity: 1);
        options.StartupDelay = Interval;
        options.StartupRetryDelay = Interval;
        using var sut = new ProbeWorker(options, lifetime, services, clock, (_, _) =>
        {
            Interlocked.Increment(ref startupRuns);
            return Task.FromResult(Result<int>.Success(1));
        }, () => Volatile.Read(ref startupRuns) < 2);

        await StartAsync(sut, lifetime);
        await clock.WaitForTimerAsync(Interval);
        var entered = NewSignal();
        var release = NewSignal();
        var active = sut.Submit(async (_, token) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(token);
            return Result<int>.Success(2);
        }).Value;
        await entered.Task.WaitAsync(TestTimeout);
        var queued = sut.Submit(Return(3)).Value;
        clock.Advance(Interval);
        startupRuns.ShouldBe(0);
        release.SetResult();
        await active.Completion.WaitAsync(TestTimeout);
        await queued.Completion.WaitAsync(TestTimeout);
        await clock.WaitForTimerAsync(Interval);

        startupRuns.ShouldBe(1);
        (await sut.Submit(Return(4)).Value.Completion.WaitAsync(TestTimeout)).Value.ShouldBe(4);
        clock.Advance(Interval);
        await WaitUntilAsync(() => sut.GetStatus().StartupWorkCompleted);

        startupRuns.ShouldBe(2);
        sut.GetWorkSnapshot().Recent.Count(work => work.Trigger == BackgroundWorkTrigger.Startup).ShouldBe(2);
        sut.GetStatus().IsRunning.ShouldBeTrue();
        (await sut.Submit(Return(5)).Value.Completion.WaitAsync(TestTimeout)).Value.ShouldBe(5);
        await sut.StopAsync(default);
    }

    /// <summary>Mode factories and DI registration preserve distinct hosted singletons for distinct APIs.</summary>
    /// <example><code>dotnet test --filter AddBackgroundWorker_UsesOneSingletonPerWorker</code></example>
    [Fact]
    public void AddBackgroundWorker_UsesOneSingletonPerWorker()
    {
        using var lifetime = new TestLifetime();
        using var services = new ServiceCollection()
            .AddSingleton<IHostApplicationLifetime>(lifetime)
            .AddSingleton<RegisteredWorker<int>>()
            .AddBackgroundWorker<RegisteredWorker<int>, IWorkApi<int>>()
            .AddBackgroundWorker<RegisteredWorker<int>, IWorkApi<int>>()
            .AddBackgroundWorker<RegisteredWorker<string>, IWorkApi<string>>()
            .BuildServiceProvider();

        var hosted = services.GetServices<IHostedService>().OfType<BackgroundWorkerService>().ToArray();
        hosted.Length.ShouldBe(2);
        services.GetRequiredService<IWorkApi<int>>().ShouldBeSameAs(hosted.OfType<RegisteredWorker<int>>().Single());
        services.GetRequiredService<RegisteredWorker<string>>().ShouldBeSameAs(hosted.OfType<RegisteredWorker<string>>().Single());
        var healthCheck = services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations.ShouldHaveSingleItem();
        healthCheck.Name.ShouldBe("BackgroundWorkers");
        healthCheck.Tags.ShouldContain("ready");
        BackgroundWorkerServiceOptions.QueueOnly(2).Schedule.ShouldBe(BackgroundWorkerSchedule.None);
        BackgroundWorkerServiceOptions.StartupOnly().Schedule.ShouldBe(BackgroundWorkerSchedule.StartupOnly);
        BackgroundWorkerServiceOptions.Periodic(Interval).QueueCapacity.ShouldBeNull();
        BackgroundWorkerServiceOptions.Combined(Interval, 2).QueueCapacity.ShouldBe(2);
    }

    /// <summary>One faulted worker makes the health report unhealthy alongside running and intentionally inactive workers.</summary>
    /// <example><code>dotnet test --filter CheckHealthAsync_OneWorkerFaults_ReportsUnhealthy</code></example>
    [Fact]
    public async Task CheckHealthAsync_OneWorkerFaults_ReportsUnhealthy()
    {
        using var lifetime = new TestLifetime();
        using var workerServices = CreateServices();
        using var timeout = new CancellationTokenSource(TestTimeout);
        var fail = NewSignal();
        using var faultingWorker = new ProbeWorker(BackgroundWorkerServiceOptions.StartupOnly(), lifetime, workerServices, null,
            async (_, token) =>
            {
                await fail.Task.WaitAsync(token);
                throw new InvalidOperationException("Startup failed.");
            });
        using var completedWorker = new ProbeWorker(BackgroundWorkerServiceOptions.StartupOnly(), lifetime, workerServices, null, Return(1));
        using var disabledWorker = new ProbeWorker(new() { Schedule = BackgroundWorkerSchedule.None }, lifetime, workerServices, null, Return(1));
        using var services = new ServiceCollection()
            .AddSingleton<IHostApplicationLifetime>(lifetime)
            .AddBackgroundWorker<RegisteredWorker<int>, IWorkApi<int>>()
            .AddSingleton<IHostedService>(faultingWorker)
            .AddSingleton<IHostedService>(completedWorker)
            .AddSingleton<IHostedService>(disabledWorker)
            .BuildServiceProvider();
        var sut = services.GetRequiredService<HealthCheckService>();

        var beforeStartup = await sut.CheckHealthAsync(timeout.Token);
        beforeStartup.Status.ShouldBe(HealthStatus.Unhealthy);
        await StartAsync(services.GetRequiredService<RegisteredWorker<int>>(), lifetime);
        await StartAsync(faultingWorker, lifetime);
        await completedWorker.StartAsync(timeout.Token);
        await completedWorker.ExecuteTask.WaitAsync(timeout.Token);
        await disabledWorker.StartAsync(timeout.Token);
        await disabledWorker.ExecuteTask.WaitAsync(timeout.Token);

        var healthy = await sut.CheckHealthAsync(timeout.Token);
        healthy.Status.ShouldBe(HealthStatus.Healthy);
        healthy.Entries.ShouldHaveSingleItem().Value.Status.ShouldBe(HealthStatus.Healthy);

        fail.SetResult();
        await Should.ThrowAsync<InvalidOperationException>(async () => await faultingWorker.ExecuteTask.WaitAsync(timeout.Token));

        var unhealthy = await sut.CheckHealthAsync(timeout.Token);
        unhealthy.Status.ShouldBe(HealthStatus.Unhealthy);
        var entry = unhealthy.Entries.ShouldHaveSingleItem();
        entry.Key.ShouldBe("BackgroundWorkers");
        entry.Value.Status.ShouldBe(HealthStatus.Unhealthy);
        entry.Value.Description.ShouldContain("1 of 4");
    }

    /// <summary>Rejects registrations that create one concrete worker per request or scope.</summary>
    /// <example><code>dotnet test --filter AddBackgroundWorker_NonSingletonWorker_ThrowsBeforeAddingAliases</code></example>
    [Theory]
    [InlineData(ServiceLifetime.Transient)]
    [InlineData(ServiceLifetime.Scoped)]
    public void AddBackgroundWorker_NonSingletonWorker_ThrowsBeforeAddingAliases(ServiceLifetime lifetime)
    {
        var services = lifetime == ServiceLifetime.Scoped
            ? new ServiceCollection().AddScoped<RegisteredWorker<int>>()
            : new ServiceCollection().AddTransient<RegisteredWorker<int>>();
        var registration = services.Single();

        var error = Should.Throw<InvalidOperationException>(() => services.AddBackgroundWorker<RegisteredWorker<int>, IWorkApi<int>>());

        error.Message.ShouldContain("singleton");
        services.Single().ShouldBeSameAs(registration);
    }

    /// <summary>Rejects a prior hosted registration before it can create an independent worker instance.</summary>
    /// <example><code>dotnet test --filter AddBackgroundWorker_ExistingHostedWorker_ThrowsBeforeAddingAliases</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AddBackgroundWorker_ExistingHostedWorker_ThrowsBeforeAddingAliases(bool usesFactory)
    {
        var services = new ServiceCollection();
        if (usesFactory)
        {
            services.AddHostedService<RegisteredWorker<int>>(static _ => throw new InvalidOperationException("The factory must remain lazy."));
        }
        else
        {
            services.AddHostedService<RegisteredWorker<int>>();
        }

        var registration = services.Single();
        var error = Should.Throw<InvalidOperationException>(() => services.AddBackgroundWorker<RegisteredWorker<int>, IWorkApi<int>>());

        error.Message.ShouldContain("hosted entry");
        services.Single().ShouldBeSameAs(registration);
    }

    /// <summary>Rejects duplicate worker instances from interface-typed factories before either worker starts.</summary>
    /// <example><code>dotnet test --filter AddBackgroundWorker_DuplicateHostedFactory_FailsBeforeStartingWorkers</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AddBackgroundWorker_DuplicateHostedFactory_FailsBeforeStartingWorkers(bool factoryFirst)
    {
        var builder = Host.CreateApplicationBuilder();
        var duplicate = ServiceDescriptor.Singleton<IHostedService>(
            static provider => ActivatorUtilities.CreateInstance<RegisteredWorker<int>>(provider));
        if (factoryFirst)
        {
            builder.Services.Add(duplicate);
        }

        builder.Services.AddBackgroundWorker<RegisteredWorker<int>, IWorkApi<int>>();
        if (!factoryFirst)
        {
            builder.Services.Add(duplicate);
        }

        using var host = builder.Build();
        using var timeout = new CancellationTokenSource(TestTimeout);

        var error = await Should.ThrowAsync<OptionsValidationException>(() => host.StartAsync(timeout.Token));

        error.Message.ShouldContain("has multiple hosted entries");
        var workers = host.Services.GetServices<IHostedService>().OfType<RegisteredWorker<int>>().ToArray();
        workers.Length.ShouldBe(2);
        workers.ShouldAllBe(worker => worker.GetStatus().Lifecycle == BackgroundWorkerLifecycle.NotStarted);
    }

    /// <summary>Rejects a separately registered submission API before it can resolve a different instance.</summary>
    /// <example><code>dotnet test --filter AddBackgroundWorker_ExistingSubmissionApi_ThrowsBeforeAddingAliases</code></example>
    [Fact]
    public void AddBackgroundWorker_ExistingSubmissionApi_ThrowsBeforeAddingAliases()
    {
        var services = new ServiceCollection().AddSingleton<IWorkApi<int>, RegisteredWorker<int>>();
        var registration = services.Single();

        var error = Should.Throw<InvalidOperationException>(() => services.AddBackgroundWorker<RegisteredWorker<int>, IWorkApi<int>>());

        error.Message.ShouldContain("conflicting registration");
        services.Single().ShouldBeSameAs(registration);
    }

    private static ServiceProvider CreateServices() => new ServiceCollection().AddScoped<ProbeScope>().BuildServiceProvider();

    private static Func<ProbeScope, CancellationToken, Task<Result<int>>> Return(int value) =>
        (_, _) => Task.FromResult(Result<int>.Success(value));

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task StartAsync(BackgroundWorkerService worker, TestLifetime lifetime)
    {
        await worker.StartAsync(default);
        lifetime.Start();
        await WaitUntilAsync(() => worker.GetStatus().IsRunning);
    }

    private static async Task WaitUntilAsync(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        while (!ready())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(1), timeout.Token);
        }
    }

    private sealed class ProbeScope : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() => this.Disposed = true;
    }

    private abstract class SubmittingWorker(
        BackgroundWorkerServiceOptions options,
        IHostApplicationLifetime lifetime,
        IServiceScopeFactory scopes,
        TimeProvider time = null,
        ILogger logger = null)
        : BackgroundWorkerService(options, lifetime, scopes, logger ?? NullLogger.Instance, time)
    {
        protected static readonly BackgroundWorkOperation<Func<ProbeScope, CancellationToken, Task<Result<int>>>, int> Operation =
            new("probe", static (services, request, token) => request(services.GetRequiredService<ProbeScope>(), token), static result => result < 0);

        private static readonly BackgroundWorkOperation<Func<ProbeScope, CancellationToken, Task<Result<string>>>, string> Text =
            new("text", static (services, request, token) => request(services.GetRequiredService<ProbeScope>(), token));

        public Result<BackgroundWorkReceipt<int>> Submit(
            Func<ProbeScope, CancellationToken, Task<Result<int>>> request, BackgroundWorkOptions limits = null) =>
            this.Enqueue(Operation, request, limits);

        public Result<BackgroundWorkReceipt<string>> SubmitText(Func<ProbeScope, CancellationToken, Task<Result<string>>> request) =>
            this.Enqueue(Text, request);

        public ValueTask<Result<BackgroundWorkReceipt<int>>> SubmitAsync(
            Func<ProbeScope, CancellationToken, Task<Result<int>>> request, CancellationToken cancellationToken = default) =>
            this.EnqueueAsync(Operation, request, cancellationToken: cancellationToken);
    }

    private sealed class ProbeWorker(
        BackgroundWorkerServiceOptions options,
        IHostApplicationLifetime lifetime,
        ServiceProvider services,
        TimeProvider time,
        Func<ProbeScope, CancellationToken, Task<Result<int>>> automatic,
        Func<bool> retry = null,
        ILogger logger = null)
        : SubmittingWorker(options, lifetime, services.GetRequiredService<IServiceScopeFactory>(), time, logger)
    {
        protected override string AutomaticOperationName => Operation.Name;

        protected override bool ShouldRetryStartupWork => retry?.Invoke() == true;

        protected override Task ExecuteIterationAsync(CancellationToken cancellationToken) =>
            this.ExecuteAutomaticAsync(Operation, automatic, cancellationToken);
    }

    private sealed class QueueOnlyWorker(
        IHostApplicationLifetime lifetime, ServiceProvider services, int capacity = 1, TimeProvider clock = null)
        : SubmittingWorker(BackgroundWorkerServiceOptions.QueueOnly(capacity), lifetime,
            services.GetRequiredService<IServiceScopeFactory>(), clock);

    private sealed class PeriodicProbeWorker(IHostApplicationLifetime lifetime, TimeProvider clock)
        : BackgroundWorkerService(BackgroundWorkerServiceOptions.Periodic(Interval), lifetime, clock)
    {
        protected override bool PropagateWorkerFault => false;

        protected override Task WaitForPeriodicIterationAsync(bool first, CancellationToken cancellationToken) =>
            this.WaitForPeriodicTickAsync(cancellationToken);

        protected override Task ExecuteIterationAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private interface IWorkApi<T>;

    private sealed class RegisteredWorker<T>(IHostApplicationLifetime lifetime, IServiceScopeFactory scopes)
        : SubmittingWorker(BackgroundWorkerServiceOptions.QueueOnly(1), lifetime, scopes), IWorkApi<T>;

    private sealed class TestLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource started = new();
        private readonly CancellationTokenSource stopping = new();

        public CancellationToken ApplicationStarted => this.started.Token;

        public CancellationToken ApplicationStopping => this.stopping.Token;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => this.stopping.Cancel();

        public void Start() => this.started.Cancel();

        public void Dispose()
        {
            this.stopping.Dispose();
            this.started.Dispose();
        }
    }

    private sealed class CorrelationLogger : ILogger
    {
        private readonly LoggerExternalScopeProvider scopes = new();

        public readonly ConcurrentQueue<(string Message, string Id, string Ambient, LogLevel Level)> Entries = new();

        IDisposable ILogger.BeginScope<TState>(TState state) => this.scopes.Push(state);

        bool ILogger.IsEnabled(LogLevel logLevel) => true;

        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception,
            Func<TState, Exception, string> formatter)
        {
            string id = null;
            this.scopes.ForEachScope<object>((scope, _) =>
            {
                if (scope is IReadOnlyDictionary<string, object> values &&
                    values.TryGetValue(CorrelationId.HeaderName, out var value))
                {
                    id = value?.ToString();
                }
            }, null);
            this.Entries.Enqueue((formatter(state, exception), id, CorrelationId.Current, logLevel));
        }
    }

    private sealed class CallbackLogger(Action<string> onLog, IDisposable scope = null) : ILogger
    {
        IDisposable ILogger.BeginScope<TState>(TState state) => scope;

        bool ILogger.IsEnabled(LogLevel logLevel) => true;

        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception,
            Func<TState, Exception, string> formatter) => onLog(formatter(state, exception));
    }

    private sealed class ObservedClock(TimeSpan? failFor = null, int? failUtcFromRead = null) : TimeProvider
    {
        private readonly FakeTimeProvider clock = new();
        private readonly Channel<TimeSpan> timers = Channel.CreateUnbounded<TimeSpan>();
        private int utcReads;

        public override DateTimeOffset GetUtcNow()
        {
            if (failUtcFromRead is { } firstFailure && Interlocked.Increment(ref this.utcReads) >= firstFailure)
            {
                throw new InvalidOperationException("The worker clock could not read UTC.");
            }

            return this.clock.GetUtcNow();
        }

        public override long GetTimestamp() => this.clock.GetTimestamp();

        public override long TimestampFrequency => this.clock.TimestampFrequency;

        public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == failFor)
            {
                throw new InvalidOperationException("The timer could not be created.");
            }

            var timer = this.clock.CreateTimer(callback, state, dueTime, period);
            this.timers.Writer.TryWrite(dueTime);
            return timer;
        }

        public void Advance(TimeSpan duration) => this.clock.Advance(duration);

        public async Task WaitForTimerAsync(TimeSpan dueTime)
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            while (await this.timers.Reader.ReadAsync(timeout.Token) != dueTime)
            {
            }
        }
    }
}
