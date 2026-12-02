namespace Microsoft.Extensions.DependencyInjection;

using BridgingIT.DevKit.Application.Notifications;
using BridgingIT.DevKit.Infrastructure.LiteDb;

/// <summary>Selects LiteDB for the shared notification outbox.</summary>
/// <example><code>notifications.WithLiteDbOutbox();</code></example>
public static class LiteDbNotificationOutboxRegistrationExtensions
{
    /// <summary>Reserves feature collections and registers the outbox with optional worker policy overrides.</summary>
    /// <param name="builder">The host's notification registration.</param>
    /// <param name="configure">The settings for the LiteDB database and collections.</param>
    /// <param name="configureOutbox">The overrides for the shared outbox policy.</param>
    /// <param name="databaseReadyName">The optional name of the host-managed database readiness signal.</param>
    /// <example><code>notifications.WithLiteDbOutbox(options => options.DatabaseName = "default", options => options.Immediate = true);</code></example>
    public static NotificationsBuilder WithLiteDbOutbox(
        this NotificationsBuilder builder, Action<LiteDbFeatureOptions> configure = null,
        Action<NotificationOutboxPolicy> configureOutbox = null, string databaseReadyName = null)
    {
        if (!builder.IsEnabled) return builder;

        var options = builder.Services.RegisterLiteDbFeature("notification_outbox", ["metadata", "payloads", "parts"], configure);
        if (options.MaxMaterializedRows < 2)
            throw new ArgumentOutOfRangeException(nameof(configure), "Notification history requires a materialization limit of at least two rows.");
        configureOutbox?.Invoke(builder.Policy);
        builder.Services.AddSingleton<INotificationOutboxStore>(services => new LiteDbNotificationOutboxStore(
            new LiteDbFeatureDatabase(services.GetRequiredService<IServiceScopeFactory>(), options),
            services.GetService<TimeProvider>() ?? TimeProvider.System,
            databaseReadyName is null ? null : services.GetRequiredService<BridgingIT.DevKit.Common.IDatabaseReadyService>(),
            databaseReadyName));
        return builder;
    }
}
