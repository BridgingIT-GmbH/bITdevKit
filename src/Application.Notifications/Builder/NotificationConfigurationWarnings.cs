namespace BridgingIT.DevKit.Application.Notifications;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>Reports unavailable notification transports during host startup.</summary>
/// <example><code>services.AddHostedService&lt;NotificationConfigurationWarnings&gt;();</code></example>
public sealed class NotificationConfigurationWarnings(
    NotificationTypeRegistry registry, ILogger<NotificationConfigurationWarnings> logger, SmtpAuthenticationState smtp = null)
    : IHostedService
{
    /// <inheritdoc />
    /// <example><code>await warning.StartAsync(cancellationToken);</code></example>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (smtp?.ConfigurationError is { } error)
        {
            logger.LogError("The notification transport {TransportKey} is disabled. {Reason}", "email", error);
        }

        foreach (var key in registry.UnavailableKeys())
        {
            logger.LogWarning("The notification transport {TransportKey} is disabled because its configuration is missing or invalid.", key);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    /// <example><code>await warning.StopAsync(cancellationToken);</code></example>
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
