// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Shouldly;
using Xunit;

/// <summary>Exercises scheduling, cancellation and isolation without a database or modules.</summary>
/// <example><code>await tests.SiblingFlowsAndIndependentScopes_CannotSharePendingWork();</code></example>
public class DeferredNotificationTests
{
    /// <summary>Checks that an unsupported schedule never invokes immediate dispatch.</summary>
    /// <example><code>await tests.WithoutAnOwner_NeverFallsBackToImmediatePublication();</code></example>
    [Fact]
    public async Task WithoutAnOwner_NeverFallsBackToImmediatePublication()
    {
        using var host = CreateHost();
        using var scope = host.CreateScope();
        var sut = scope.ServiceProvider.GetRequiredService<INotifier>();
        var change = new Change();
        foreach (var notifier in new INotifier[] { sut, new NoOpNotifier(), new ExistingNotifier() })
        {
            (await notifier.PublishAfterCommitAsync(change)).IsFailure.ShouldBeTrue();
        }

        host.GetRequiredService<Recorder>().Events.ShouldBeEmpty();
        (await sut.PublishAsync(change)).IsSuccess.ShouldBeTrue();
        host.GetRequiredService<Recorder>().Events.Single().ShouldBe(change);
    }

    /// <summary>Verifies copied options, caller cancellation and host shutdown.</summary>
    /// <example><code>await tests.Scheduling_SnapshotsOptionsAndHonorsBothCancellationBoundaries();</code></example>
    [Fact]
    public async Task Scheduling_SnapshotsOptionsAndHonorsBothCancellationBoundaries()
    {
        using var stopping = new CancellationTokenSource();
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(stopping.Token);
        using var host = CreateHost(lifetime);
        using var scope = host.CreateScope();
        using var caller = new CancellationTokenSource();
        var sut = scope.ServiceProvider.GetRequiredService<INotifier>();
        var context = scope.ServiceProvider.GetRequiredService<DeferredNotificationContext>();
        var log = host.GetRequiredService<Recorder>();
        var options = new PublishOptions { Context = new RequestContext(), ExecutionMode = ExecutionMode.Concurrent };
        options.Context.Properties.Add("key", "original");
        var change = new Change();
        Func<Task> dispatch;
        using (var attempt = context.Begin(new object(), "request"))
        {
            (await sut.PublishAfterCommitAsync(change, options, caller.Token)).IsSuccess.ShouldBeTrue();
            caller.Cancel();
            await Should.ThrowAsync<OperationCanceledException>(async () =>
                await sut.PublishAfterCommitAsync(new Change(), cancellationToken: caller.Token));
            options.Context.Properties["key"] = "modified";
            options.ExecutionMode = ExecutionMode.Sequential;
            log.Events.ShouldBeEmpty();
            dispatch = attempt.Detach();
            attempt.Detach().ShouldBeNull();
        }

        await dispatch();
        log.Events.Single().ShouldBeSameAs(change);
        log.Token.ShouldBe(stopping.Token);
        log.Options.ExecutionMode.ShouldBe(ExecutionMode.Concurrent);
        log.Options.Context.Properties["key"].ShouldBe("original");

        using var closing = context.Begin(new object(), "closing");
        await sut.PublishAfterCommitAsync(new Change());
        stopping.Cancel();
        await closing.Detach()();
        log.Events.Count.ShouldBe(1);
    }

    /// <summary>Keeps overlapping execution flows and DI scopes isolated.</summary>
    /// <example><code>await tests.SiblingFlowsAndIndependentScopes_CannotSharePendingWork();</code></example>
    [Fact]
    public async Task SiblingFlowsAndIndependentScopes_CannotSharePendingWork()
    {
        using var host = CreateHost();
        using var scope = host.CreateScope();
        using var other = host.CreateScope();
        var sut = scope.ServiceProvider.GetRequiredService<INotifier>();
        var context = scope.ServiceProvider.GetRequiredService<DeferredNotificationContext>();
        var change = new Change();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var discarded = Task.Run(async () =>
        {
            using var attempt = context.Begin(new object(), "discarded");
            await sut.PublishAfterCommitAsync(new Change());
            ready.SetResult();
            await Task.Yield();
        });
        using var outer = context.Begin(new object(), "outer");
        await ready.Task;
        (await other.ServiceProvider.GetRequiredService<INotifier>().PublishAfterCommitAsync(change)).IsFailure.ShouldBeTrue();
        (await sut.PublishAfterCommitAsync(change)).IsSuccess.ShouldBeTrue();
        await discarded;
        await outer.Detach()();
        var log = host.GetRequiredService<Recorder>();
        log.Events.Single().ShouldBeSameAs(change);
        log.Token.ShouldBe(CancellationToken.None);
    }

    private static ServiceProvider CreateHost(IHostApplicationLifetime lifetime = null)
    {
        var services = new ServiceCollection().AddLogging().AddSingleton<Recorder>();
        if (lifetime is not null)
        {
            services.AddSingleton(lifetime);
        }

        services.AddNotifier().AddHandler<Change, Handler>();
        return services.BuildServiceProvider();
    }

    /// <summary>Represents an ordinary notification without any module registration.</summary>
    /// <example><code>var change = new Change();</code></example>
    public sealed class Change : NotificationBase;

    /// <summary>Records what the subscriber actually received.</summary>
    /// <example><code>var log = new Recorder();</code></example>
    public sealed class Recorder
    {
        /// <summary>Gets the notifications in delivery order.</summary>
        /// <example><code>var first = log.Events.First();</code></example>
        public List<Change> Events { get; } = [];

        /// <summary>Gets or sets the token used at delivery.</summary>
        /// <example><code>log.Token.IsCancellationRequested.ShouldBeFalse();</code></example>
        public CancellationToken Token { get; set; }

        /// <summary>Gets or sets the options supplied at delivery.</summary>
        /// <example><code>var mode = log.Options.ExecutionMode;</code></example>
        public PublishOptions Options { get; set; }
    }

    /// <summary>Captures publication options and the cancellation token.</summary>
    /// <example><code>var handler = new Handler(log);</code></example>
    public sealed class Handler(Recorder log) : NotificationHandlerBase<Change>
    {
        protected override Task<Result> HandleAsync(Change notification, PublishOptions options, CancellationToken cancellationToken)
        {
            log.Events.Add(notification);
            log.Token = cancellationToken;
            log.Options = options;
            return Task.FromResult(Result.Success());
        }
    }

    /// <summary>Models a custom notifier that implements only the original API.</summary>
    /// <example><code>INotifier notifier = new ExistingNotifier();</code></example>
    public sealed class ExistingNotifier : INotifier
    {
        /// <inheritdoc/>
        public Task<IResult> PublishAsync<T>(T notification, PublishOptions options, CancellationToken cancellationToken)
            where T : class, INotification => throw new InvalidOperationException();

        /// <inheritdoc/>
        public Task<IResult> PublishDynamicAsync(INotification notification, PublishOptions options, CancellationToken cancellationToken)
            => throw new InvalidOperationException();

        /// <inheritdoc/>
        public RegistrationInformation GetRegistrationInformation() => throw new InvalidOperationException();
    }
}
