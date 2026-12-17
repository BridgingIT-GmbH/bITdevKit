// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Modules;

using BridgingIT.DevKit.Presentation.UnitTests.ModulesFixtures;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Verifies optional enablement checks for individual subscribers.</summary>
/// <example><code>await tests.PublishAsync_UsesSubscriberEnablementOnlyWhenConfigured(true, false, 0);</code></example>
public class ModuleScopeNotificationHandlerBehaviorTests
{
    /// <summary>Disabled subscribers cannot block delivery by failing during construction.</summary>
    /// <example><code>await tests.PublishAsync_DisabledSubscriber_SkipsActivation(ExecutionMode.Sequential);</code></example>
    [Theory]
    [InlineData(ExecutionMode.Sequential)]
    [InlineData(ExecutionMode.Concurrent)]
    public async Task PublishAsync_DisabledSubscriber_SkipsActivation(ExecutionMode mode)
    {
        var services = new ServiceCollection().AddLogging();
        var accessor = Substitute.For<IModuleContextAccessor>();
        accessor.Find(Arg.Any<Type>()).Returns((IModule)null);
        accessor.Find(typeof(UnavailableHandler<Changed>)).Returns(new FixtureModule<int>("Disabled") { Enabled = false });
        var activations = new List<Type>();
        services.AddSingleton(accessor).AddSingleton(activations);
        services.AddNotifier()
            .AddHandler<Changed, UnavailableHandler<Changed>>()
            .AddHandler<Changed, ChangeHandler>()
            .WithBehavior(typeof(ModuleScopeNotificationHandlerBehavior<,>));
        using var host = services.BuildServiceProvider();
        using var scope = host.CreateScope();
        var sut = scope.ServiceProvider.GetRequiredService<INotifier>();

        var result = await sut.PublishAsync(new Changed(), new PublishOptions { ExecutionMode = mode });

        result.IsSuccess.ShouldBeTrue();
        activations.ShouldBeEmpty();
        scope.ServiceProvider.GetRequiredService<INotificationHandler<Changed>>().ShouldBeOfType<ChangeHandler>().Calls.ShouldBe(1);
    }

    /// <summary>Detached scopes also check subscribers when the filter is registered before the handlers.</summary>
    /// <example><code>await tests.DetachedDelivery_FilterRegisteredFirst_ActivatesOnlyEnabledSubscriber();</code></example>
    [Fact]
    public async Task DetachedDelivery_FilterRegisteredFirst_ActivatesOnlyEnabledSubscriber()
    {
        var services = new ServiceCollection().AddLogging();
        var accessor = Substitute.For<IModuleContextAccessor>();
        accessor.Find(Arg.Any<Type>()).Returns((IModule)null);
        accessor.Find(typeof(UnavailableHandler<Changed>)).Returns(new FixtureModule<int>("Disabled") { Enabled = false });
        var activations = new List<Type>();
        var handler = new ChangeHandler();
        services.AddSingleton(accessor).AddSingleton(activations);
        services.AddSingleton<INotificationHandler<Changed>>(handler);
        services.AddNotifier()
            .WithBehavior(typeof(ModuleScopeNotificationHandlerBehavior<,>))
            .AddHandler<Changed, UnavailableHandler<Changed>>();
        using var host = services.BuildServiceProvider();
        var sut = host.GetRequiredService<IServiceScopeFactory>();

        await NotifierDetachedExecutor.Start(sut, new Changed(), new PublishOptions(), default, _ => 2);

        activations.ShouldBeEmpty();
        handler.Calls.ShouldBe(1);
    }

    /// <summary>Misconfigured enabled subscribers surface activation failures to the publisher.</summary>
    /// <example><code>await tests.PublishAsync_ActivationFails_ReturnsFailure();</code></example>
    [Fact]
    public async Task PublishAsync_ActivationFails_ReturnsFailure()
    {
        var services = new ServiceCollection().AddLogging().AddSingleton(new List<Type>());
        services.AddNotifier().AddHandler<Changed, UnavailableHandler<Changed>>();
        using var host = services.BuildServiceProvider();
        using var scope = host.CreateScope();
        var sut = scope.ServiceProvider.GetRequiredService<INotifier>();

        var result = await sut.PublishAsync(new Changed());

        result.IsFailure.ShouldBeTrue();
        await Should.ThrowAsync<NotifierException>(() => sut.PublishAsync(new Changed(),
            new PublishOptions { HandleExceptionsAsResultError = false }));
    }

    /// <summary>Open generic DI registrations must still receive notifications alongside typed handlers.</summary>
    /// <example><code>await tests.PublishAsync_OpenAndClosedSubscribers_DeliversToBoth();</code></example>
    [Fact]
    public async Task PublishAsync_OpenAndClosedSubscribers_DeliversToBoth()
    {
        var services = new ServiceCollection().AddLogging();
        var deliveries = new List<INotification>();
        services.AddSingleton(deliveries);
        services.AddScoped(typeof(INotificationHandler<>), typeof(RecordingHandler<>));
        services.AddNotifier()
            .AddHandler<Changed, ChangeHandler>()
            .WithBehavior(typeof(ModuleScopeNotificationHandlerBehavior<,>));
        using var host = services.BuildServiceProvider();
        using var scope = host.CreateScope();
        var sut = scope.ServiceProvider.GetRequiredService<INotifier>();
        var notification = new Changed();

        var result = await sut.PublishAsync(notification);

        result.IsSuccess.ShouldBeTrue();
        deliveries.ShouldHaveSingleItem().ShouldBeSameAs(notification);
        scope.ServiceProvider.GetRequiredService<INotificationHandler<Changed>>().ShouldBeOfType<ChangeHandler>().Calls.ShouldBe(1);
    }

    /// <summary>Records deliveries for any notification type closed by the DI container.</summary>
    /// <example><code>var handler = new RecordingHandler&lt;Changed&gt;([]);</code></example>
    public sealed class RecordingHandler<T>(List<INotification> deliveries) : NotificationHandlerBase<T> where T : class, INotification
    {
        protected override Task<Result> HandleAsync(T notification, PublishOptions options, CancellationToken cancellationToken)
        {
            deliveries.Add(notification);
            return Task.FromResult(Result.Success());
        }
    }

    /// <summary>Simulates a subscriber whose configuration is unavailable.</summary>
    /// <example><code>builder.AddHandler&lt;Changed, UnavailableHandler&lt;Changed&gt;&gt;();</code></example>
    public sealed class UnavailableHandler<T> : NotificationHandlerBase<T> where T : class, INotification
    {
        /// <summary>Records any activation before rejecting construction.</summary>
        /// <example><code>Should.Throw&lt;InvalidOperationException&gt;(() => new UnavailableHandler&lt;Changed&gt;([]));</code></example>
        public UnavailableHandler(List<Type> activations)
        {
            activations.Add(typeof(T));
            throw new InvalidOperationException("Subscriber unavailable.");
        }

        protected override Task<Result> HandleAsync(T notification, PublishOptions options, CancellationToken cancellationToken)
            => throw new InvalidOperationException();
    }

    /// <summary>Only a disabled subscriber with the optional behavior enabled should be skipped.</summary>
    /// <example><code>await tests.PublishAsync_UsesSubscriberEnablementOnlyWhenConfigured(true, null, 1);</code></example>
    [Theory]
    [InlineData(true, false, 0)]
    [InlineData(true, true, 1)]
    [InlineData(true, null, 1)]
    [InlineData(false, false, 1)]
    public async Task PublishAsync_UsesSubscriberEnablementOnlyWhenConfigured(bool enabled, bool? active, int calls)
    {
        var services = new ServiceCollection().AddLogging();
        var accessor = Substitute.For<IModuleContextAccessor>();
        accessor.Find(Arg.Any<Type>()).Returns((IModule)null);
        if (active.HasValue)
        {
            accessor.Find(typeof(ChangeHandler)).Returns(new FixtureModule<int>("Consumer") { Enabled = active.Value });
        }

        services.AddSingleton(accessor);
        var builder = services.AddNotifier().AddHandler<Changed, ChangeHandler>();
        if (enabled)
        {
            builder.WithBehavior(typeof(ModuleScopeNotificationHandlerBehavior<,>));
        }

        using var host = services.BuildServiceProvider();
        using var scope = host.CreateScope();
        var sut = scope.ServiceProvider.GetRequiredService<INotifier>();
        var result = await sut.PublishAsync(new Changed());

        result.IsSuccess.ShouldBeTrue();
        scope.ServiceProvider.GetRequiredService<INotificationHandler<Changed>>().ShouldBeOfType<ChangeHandler>().Calls.ShouldBe(calls);
    }
}
