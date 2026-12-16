namespace BridgingIT.DevKit.Application.Notifications;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

/// <summary>Reports health for the shared outbox and all configured notification transports.</summary>
/// <example><code>services.AddHealthChecks().AddCheck&lt;NotificationsHealthCheck&gt;("Notifications");</code></example>
public sealed class NotificationsHealthCheck(NotificationTypeRegistry registry, IServiceScopeFactory scopes) : IHealthCheck
{
    private static readonly string[] ProbePhases = ["connection", "authentication"];

    /// <inheritdoc />
    /// <example><code>var health = await check.CheckHealthAsync(context, cancellationToken);</code></example>
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var outbox = await ProbeOutboxAsync(scope.ServiceProvider, cancellationToken);
        var data = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["outbox.status"] = outbox.Status.ToString(),
            ["outbox.description"] = outbox.Description
        };
        var statuses = new List<HealthStatus>();
        foreach (var registration in registry.Registrations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (registration.CheckHealth is null)
            {
                data[registration.Key] = "Configured";
                statuses.Add(HealthStatus.Healthy);
                continue;
            }

            var result = await ProbeTransportAsync(registration, scope.ServiceProvider, context, cancellationToken);
            data[registration.Key] = result.Status.ToString();
            statuses.Add(result.Status);
            foreach (var phase in ProbePhases)
            {
                if (result.Data?.TryGetValue(phase, out var value) == true && value is HealthStatus or "Not tested")
                    data[$"{registration.Key}.{phase}"] = value.ToString();
            }
        }

        foreach (var key in registry.UnavailableKeys())
        {
            data[key] = "InvalidConfiguration";
            statuses.Add(HealthStatus.Unhealthy);
        }

        if (outbox.Status == HealthStatus.Unhealthy)
            return HealthCheckResult.Unhealthy(outbox.Description, data: data);
        if (statuses.All(status => status == HealthStatus.Unhealthy))
            return HealthCheckResult.Unhealthy("No notification transport is available.", data: data);
        if (statuses.Any(status => status != HealthStatus.Healthy))
            return HealthCheckResult.Degraded("Some notification transports need attention.", data: data);
        return HealthCheckResult.Healthy("The notification outbox and transports are healthy.", data: data);
    }

    private static async Task<HealthCheckResult> ProbeOutboxAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var store = services.GetRequiredService<INotificationOutboxStore>();
            if (store is InMemoryNotificationOutboxStore)
                return HealthCheckResult.Healthy("The notification outbox uses in-memory storage.");

            await store.SearchAsync(new(Limit: 1), timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            return HealthCheckResult.Healthy("The notification outbox metadata is readable.");
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return HealthCheckResult.Unhealthy("The notification outbox metadata could not be read.");
        }
    }

    private static async Task<HealthCheckResult> ProbeTransportAsync(NotificationRegistration registration, IServiceProvider services,
        HealthCheckContext context, CancellationToken cancellationToken)
    {
        try
        {
            if (registration.MessageType == typeof(EmailMessage) &&
                services.GetService<SmtpAuthenticationState>() is { } smtp &&
                (smtp.IsManaged || smtp.ConfigurationError is not null))
            {
                return smtp.ReadHealth();
            }

            return await registration.CheckHealth(services, context, cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return HealthCheckResult.Unhealthy();
        }
    }
}
