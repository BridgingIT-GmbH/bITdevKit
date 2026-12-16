namespace Microsoft.Extensions.DependencyInjection;

using BridgingIT.DevKit.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>Registers a single host-wide Secrets facade, cache, management service and readiness check.</summary>
/// <example><code>services.AddSecrets(s => s.WithEnvironment("MYAPP_"));</code></example>
public static class SecretsServiceCollectionExtensions
{
    /// <summary>Contributes fluent Secrets settings to the host.</summary>
    /// <example><code>services.AddSecrets(s => s.WithInMemory().AllowSecretOperations());</code></example>
    public static IServiceCollection AddSecrets(this IServiceCollection services, Action<SecretsBuilder> configure = null) =>
        services.AddSecrets(null, configure);

    /// <summary>Uses the Secrets configuration section with optional explicit overrides.</summary>
    /// <example><code>services.AddSecrets(configuration, s => s.AllowSecretOperations(false));</code></example>
    public static IServiceCollection AddSecrets(this IServiceCollection services, IConfiguration configuration, Action<SecretsBuilder> configure = null)
    {
        var builder = new SecretsBuilder(services, configuration);
        configure?.Invoke(builder);
        services.AddSingleton(builder);
        if (services.Any(descriptor => descriptor.ServiceType == typeof(SecretRuntime)))
        {
            return services;
        }

        services.AddLogging();
        services.TryAddSingleton(TimeProvider.System);
        InMemorySecretsBuilder.RegisterEphemeralKeys(services);
        SecretsBuilder.RegisterMemoryDefaults(services);
        services.AddSingleton(sp =>
        {
            try
            {
                var runtime = SecretsBuilder.Resolve(sp, sp.GetServices<SecretsBuilder>());
                if (runtime != null)
                {
                    return runtime;
                }
            }
            catch (Exception)
            {
                // Invalid selections and provider initialization errors must not abort host startup.
            }

            sp.GetRequiredService<ILogger<SecretRuntime>>().LogError("[Secrets] configuration error, provider unavailable");
            return new SecretRuntime("Unconfigured", false, null, new());
        });
        services.TryAddSingleton(sp => sp.GetRequiredService<SecretRuntime>().Store as ManagedSecretStore);
        services.TryAddSingleton<SecretTelemetry>();
        services.TryAddSingleton<SecretChanges>();
        services.TryAddSingleton<ISecretChangeSource>(sp => sp.GetRequiredService<SecretChanges>());
        services.TryAddSingleton<SecretCache>();
        services.TryAddSingleton<SecretStatusProvider>();
        services.TryAddSingleton(sp => new SecretAudit(sp.GetRequiredService<IServiceScopeFactory>(), false, false));
        services.AddSingleton<IAuditBoundaryRegistrationSource>(sp => sp.GetRequiredService<SecretAudit>());
        services.TryAddSingleton<ISecretProvider>(sp =>
        {
            var provider = ActivatorUtilities.CreateInstance<SecretProvider>(sp);
            var audit = sp.GetRequiredService<SecretAudit>();
            return audit.Reads ? new AuditingSecretProvider(provider, audit) : provider;
        });
        services.TryAddSingleton<ISecretService, SecretService>();
        services.TryAddSingleton<ISecretEncryptionService, SecretEncryptionService>();
        services.AddHostedService<SecretStartup>();
        services.AddHealthChecks().AddCheck<SecretsHealthCheck>("Secrets", tags: ["ready", "secrets"]);
        return services;
    }

    private sealed class SecretStartup(SecretRuntime runtime) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            // Validate after all module contributions without contacting the store.
            _ = runtime;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
