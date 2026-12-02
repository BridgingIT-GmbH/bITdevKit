namespace Microsoft.Extensions.DependencyInjection;

using BridgingIT.DevKit.Application.Notifications;
using BridgingIT.DevKit.Infrastructure.Notifications;
using Microsoft.EntityFrameworkCore;

/// <summary>Selects relational storage for the shared outbox.</summary>
/// <example><code>notifications.WithEntityFrameworkOutbox&lt;ReservationsContext&gt;();</code></example>
public static class NotificationOutboxRegistrationExtensions
{
    /// <summary>Uses the annotated sets on the application's database context and applies shared outbox policy overrides.</summary>
    /// <example><code>notifications.WithEntityFrameworkOutbox&lt;ReservationsContext&gt;(options => options.Immediate = true);</code></example>
    public static NotificationsBuilder WithEntityFrameworkOutbox<TContext>(
        this NotificationsBuilder builder, Action<NotificationOutboxPolicy> configure = null)
        where TContext : DbContext, INotificationOutboxContext =>
        builder.WithOutbox<EntityFrameworkNotificationOutboxStore<TContext>>(configure);
}
