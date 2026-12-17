// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace Microsoft.Extensions.DependencyInjection;

using BridgingIT.DevKit.Application.Messaging;
using BridgingIT.DevKit.Common;
using Configuration;
using Extensions;
using Microsoft.Extensions.Hosting;

/// <summary>
/// Configures messaging, subscriptions and pipeline behaviors for the application host.
/// </summary>
/// <example><code>services.AddMessaging().WithInProcessBroker();</code></example>
public static class ServiceCollectionMessagingExtensions
{
    private static readonly object SubscriptionsLock = new();

    /// <summary>Selects producer and consumer auditing independently on this source feature.</summary>
    /// <example><code>builder.WithAuditing(consuming: true);</code></example>
    public static MessagingBuilderContext WithAuditing(this MessagingBuilderContext context, bool producing = true, bool consuming = true)
    {
        if (producing) context.WithBehavior<AuditingMessagePublisherBehavior>((IMessagePublisherBehavior)null);
        if (consuming) context.WithBehavior<AuditingMessageHandlerBehavior>((IMessageHandlerBehavior)null);
        return context;
    }

    /// <summary>
    /// Stores the subscriptions.
    /// </summary>
    public static readonly List<(Type message, Type handler)> Subscriptions = [];

    private static MessagingOptions contextOptions;

    /// <summary>
    /// Adds a message-handler subscription to the process-wide registration set.
    /// </summary>
    /// <param name="message">The message type.</param>
    /// <param name="handler">The handler type.</param>
    public static void AddSubscription(Type message, Type handler)
    {
        lock (SubscriptionsLock)
        {
            Subscriptions.Add((message, handler));
        }
    }

    /// <summary>
    /// Enables or disables a specific message-handler subscription atomically.
    /// </summary>
    /// <param name="message">The message type.</param>
    /// <param name="handler">The handler type.</param>
    /// <param name="enabled">Whether the subscription should be present.</param>
    public static void SetSubscription(Type message, Type handler, bool enabled)
    {
        lock (SubscriptionsLock)
        {
            Subscriptions.RemoveAll(item => item.message == message && item.handler == handler);
            if (enabled)
            {
                Subscriptions.Add((message, handler));
            }
        }
    }

    /// <summary>
    /// Gets a stable snapshot of the currently registered message-handler subscriptions.
    /// </summary>
    /// <returns>A snapshot that is safe to enumerate while other registrations change.</returns>
    public static (Type message, Type handler)[] GetSubscriptions()
    {
        lock (SubscriptionsLock)
        {
            return [.. Subscriptions];
        }
    }

    /// <summary>
    /// Adds messaging.
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="optionsAction">The options action used by the operation.</param>
    /// <returns>The result of the operation.</returns>
    public static MessagingBuilderContext AddMessaging(
        this IServiceCollection services,
        Action<MessagingBuilderContext> optionsAction = null)
    {
        return services.AddMessaging(null, options: null, optionsAction);
    }

    /// <summary>
    /// Adds messaging.
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="configuration">The configuration to apply.</param>
    /// <param name="optionsAction">The options action used by the operation.</param>
    /// <returns>The result of the operation.</returns>
    public static MessagingBuilderContext AddMessaging(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<MessagingBuilderContext> optionsAction = null)
    {
        return services.AddMessaging(configuration, options: null, optionsAction);
    }

    /// <summary>
    /// Adds messaging.
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="optionsBuilder">The options builder used by the operation.</param>
    /// <param name="optionsAction">The options action used by the operation.</param>
    /// <returns>The result of the operation.</returns>
    public static MessagingBuilderContext AddMessaging(
        this IServiceCollection services,
        Builder<MessagingOptionsBuilder, MessagingOptions> optionsBuilder,
        Action<MessagingBuilderContext> optionsAction = null)
    {
        return services.AddMessaging(null,
            optionsBuilder is null ? null : optionsBuilder(new MessagingOptionsBuilder()).Build(),
            optionsAction);
    }

    /// <summary>
    /// Adds messaging.
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="configuration">The configuration to apply.</param>
    /// <param name="optionsBuilder">The options builder used by the operation.</param>
    /// <param name="optionsAction">The options action used by the operation.</param>
    /// <returns>The result of the operation.</returns>
    public static MessagingBuilderContext AddMessaging(
        this IServiceCollection services,
        IConfiguration configuration,
        Builder<MessagingOptionsBuilder, MessagingOptions> optionsBuilder,
        Action<MessagingBuilderContext> optionsAction = null)
    {
        return services.AddMessaging(configuration,
            optionsBuilder is null ? null : optionsBuilder(new MessagingOptionsBuilder()).Build(),
            optionsAction);
    }

    /// <summary>
    /// Adds messaging.
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="configuration">The configuration to apply.</param>
    /// <param name="options">The broker hosting settings.</param>
    /// <param name="optionsAction">An optional action that configures the messaging builder.</param>
    /// <returns>The messaging builder context.</returns>
    /// <example><code>services.AddMessaging(configuration, new MessagingOptions { Enabled = true });</code></example>
    public static MessagingBuilderContext AddMessaging(
        this IServiceCollection services,
        IConfiguration configuration,
        MessagingOptions options,
        Action<MessagingBuilderContext> optionsAction = null)
    {
        contextOptions ??= options;

        services.Scan(scan =>
            scan // https://andrewlock.net/using-scrutor-to-automatically-register-your-services-with-the-asp-net-core-di-container/
                 //.FromExecutingAssembly()
                .FromApplicationDependencies(a =>
                    !a.FullName.MatchAny(Blacklists.ApplicationDependencies))
                .AddClasses(classes => classes.AssignableTo(typeof(IMessageHandler<>)), true));

        if (!EnvironmentExtensions.IsBuildTimeOpenApiGeneration()) // avoid hosted service during build-time openapi generation
        {
            services.AddHostedService(sp => // should be scoped
            new MessagingService(
                sp.GetService<ILoggerFactory>(),
                sp.GetRequiredService<IHostApplicationLifetime>(),
                sp,
                contextOptions));
            services.TryAddBackgroundWorkerHealthCheck();
        }

        services.TryAddSingleton<ISubscriptionMap, SubscriptionMap>();
        services.TryAddSingleton<MessageBrokerControlState>();

        var context = new MessagingBuilderContext(services, configuration, contextOptions)
            .AliveEnabled();

        optionsAction?.Invoke(context);

        return context;
    }

    /// <summary>
    /// Executes the subscribe operation.
    /// </summary>
    /// <typeparam name="TMessage">The message type.</typeparam>
    /// <typeparam name="THandler">The handler type.</typeparam>
    /// <param name="context">The context for the operation.</param>
    /// <returns>The result of the operation.</returns>
    [Obsolete("Please use WithSubscription")]
    public static MessagingBuilderContext Subscribe<TMessage, THandler>(this MessagingBuilderContext context)
        where TMessage : IMessage
        where THandler : IMessageHandler<TMessage>
    {
        context.WithSubscription<TMessage, THandler>();

        return context;
    }

    /// <summary>
    /// Subscribes a handler to a message and records the pair for inspection in this host.
    /// </summary>
    /// <typeparam name="TMessage">The message type.</typeparam>
    /// <typeparam name="THandler">The handler type.</typeparam>
    /// <param name="context">The host's messaging builder.</param>
    /// <returns>The same builder for additional subscriptions or broker configuration.</returns>
    /// <example><code>messaging.WithSubscription&lt;CustomerChangedMessage, OrdersHandler&gt;();</code></example>
    public static MessagingBuilderContext WithSubscription<TMessage, THandler>(this MessagingBuilderContext context)
        where TMessage : IMessage
        where THandler : IMessageHandler<TMessage>
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Services.AddSingleton(new MessageSubscriptionRegistration(typeof(TMessage), typeof(THandler)));
        AddSubscription(typeof(TMessage), typeof(THandler));

        return context;
    }

    /// <summary>
    /// Provides with behavior.
    /// </summary>
    /// <typeparam name="TBehavior">The behavior type.</typeparam>
    /// <param name="context">The context for the operation.</param>
    /// <param name="behavior">The behavior used by the operation.</param>
    public static MessagingBuilderContext WithBehavior<TBehavior>(
        this MessagingBuilderContext context,
        IMessagePublisherBehavior behavior = null)
        where TBehavior : class, IMessagePublisherBehavior
    {
        if (behavior is AuditingMessagePublisherBehavior) return context.WithBehavior<AuditingMessagePublisherBehavior>((IMessagePublisherBehavior)null);
        if (behavior is null)
        {
            if (typeof(TBehavior) == typeof(AuditingMessagePublisherBehavior))
            {
                context.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IMessagePublisherBehavior, TBehavior>());
                context.AuditRegistrations.Select("Producer");
            }
            else context.Services.AddSingleton<IMessagePublisherBehavior, TBehavior>();
        }
        else
        {
            context.Services.AddSingleton(typeof(IMessagePublisherBehavior), behavior);
        }

        return context;
    }

    /// <summary>
    /// Executes the with behavior operation.
    /// </summary>
    /// <param name="context">The context for the operation.</param>
    /// <param name="implementationFactory">The implementation factory used by the operation.</param>
    /// <returns>The result of the operation.</returns>
    public static MessagingBuilderContext WithBehavior(
        this MessagingBuilderContext context,
        Func<IServiceProvider, IMessagePublisherBehavior> implementationFactory)
    {
        if (implementationFactory is not null)
        {
            context.Services.AddSingleton(typeof(IMessagePublisherBehavior), implementationFactory);
            context.AuditRegistrations.MarkUnknown("Producer");
        }

        return context;
    }

    /// <summary>
    /// Executes the with behavior operation.
    /// </summary>
    /// <param name="context">The context for the operation.</param>
    /// <param name="behavior">The behavior used by the operation.</param>
    /// <returns>The result of the operation.</returns>
    public static MessagingBuilderContext WithBehavior(
        this MessagingBuilderContext context,
        IMessagePublisherBehavior behavior)
    {
        if (behavior is AuditingMessagePublisherBehavior) return context.WithBehavior<AuditingMessagePublisherBehavior>((IMessagePublisherBehavior)null);
        if (behavior is not null)
        {
            context.Services.AddSingleton(typeof(IMessagePublisherBehavior), behavior);
        }

        return context;
    }

    /// <summary>
    /// Provides with behavior.
    /// </summary>
    /// <typeparam name="TBehavior">The behavior type.</typeparam>
    /// <param name="context">The context for the operation.</param>
    /// <param name="behavior">The behavior used by the operation.</param>
    public static MessagingBuilderContext WithBehavior<TBehavior>(
        this MessagingBuilderContext context,
        IMessageHandlerBehavior behavior = null)
        where TBehavior : class, IMessageHandlerBehavior
    {
        if ((typeof(TBehavior) == typeof(MessageHandlerProfilingBehavior) || behavior is MessageHandlerProfilingBehavior)
            && context.Services.Any(service => service.ServiceType == typeof(IMessageHandlerBehavior)
                && (service.ImplementationType == typeof(MessageHandlerProfilingBehavior) || service.ImplementationInstance is MessageHandlerProfilingBehavior)))
        {
            return context;
        }

        if (behavior is AuditingMessageHandlerBehavior) return context.WithBehavior<AuditingMessageHandlerBehavior>((IMessageHandlerBehavior)null);
        if (behavior is null)
        {
            if (typeof(TBehavior) == typeof(AuditingMessageHandlerBehavior))
            {
                context.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IMessageHandlerBehavior, TBehavior>());
                context.AuditRegistrations.Select("Consumer");
            }
            else context.Services.AddSingleton<IMessageHandlerBehavior, TBehavior>();
        }
        else
        {
            context.Services.AddSingleton(typeof(IMessageHandlerBehavior), behavior);
        }

        return context;
    }

    /// <summary>
    /// Executes the with behavior operation.
    /// </summary>
    /// <param name="context">The context for the operation.</param>
    /// <param name="implementationFactory">The implementation factory used by the operation.</param>
    /// <returns>The result of the operation.</returns>
    public static MessagingBuilderContext WithBehavior(
        this MessagingBuilderContext context,
        Func<IServiceProvider, IMessageHandlerBehavior> implementationFactory)
    {
        if (implementationFactory is not null)
        {
            context.Services.AddSingleton(typeof(IMessageHandlerBehavior), implementationFactory);
            context.AuditRegistrations.MarkUnknown("Consumer");
        }

        return context;
    }

    /// <summary>
    /// Executes the with behavior operation.
    /// </summary>
    /// <param name="context">The context for the operation.</param>
    /// <param name="behavior">The behavior used by the operation.</param>
    /// <returns>The result of the operation.</returns>
    public static MessagingBuilderContext WithBehavior(
        this MessagingBuilderContext context,
        IMessageHandlerBehavior behavior)
    {
        if (behavior is AuditingMessageHandlerBehavior) return context.WithBehavior<AuditingMessageHandlerBehavior>((IMessageHandlerBehavior)null);
        if (behavior is MessageHandlerProfilingBehavior)
        {
            return context.WithBehavior<MessageHandlerProfilingBehavior>(behavior);
        }

        if (behavior is not null)
        {
            context.Services.AddSingleton(typeof(IMessageHandlerBehavior), behavior);
        }

        return context;
    }

}
