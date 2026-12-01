// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

/// <summary>Registers a shared worker instance for hosting and typed submission.</summary>
/// <example><code>services.AddBackgroundWorker&lt;CatalogWorker, ICatalogWorkQueue&gt;();</code></example>
public static class BackgroundWorkerServiceCollectionExtensions
{
    /// <summary>Registers a worker, its submission API, and its hosted entry as the same singleton.</summary>
    /// <remarks>
    /// Registers the shared health check and validates hosted worker uniqueness at host startup.
    /// Register custom factories as concrete worker singletons before calling this method.
    /// </remarks>
    /// <typeparam name="TWorker">The concrete hosted worker.</typeparam>
    /// <typeparam name="TApi">The submission API implemented by the worker.</typeparam>
    /// <param name="services">The host service collection.</param>
    /// <returns>The service collection.</returns>
    /// <exception cref="InvalidOperationException">An existing registration would prevent the aliases from sharing one singleton.</exception>
    /// <example><code>services.AddBackgroundWorker&lt;CatalogWorker, ICatalogWorkQueue&gt;();</code></example>
    public static IServiceCollection AddBackgroundWorker<TWorker, TApi>(this IServiceCollection services)
        where TWorker : BackgroundWorkerService, TApi
        where TApi : class
    {
        ArgumentNullException.ThrowIfNull(services);
        var workerType = typeof(TWorker);
        var apiType = typeof(TApi);
        var resolveWorker = WorkerFactory<TWorker>.Resolve;
        var existingWorker = services.LastOrDefault(descriptor => !descriptor.IsKeyedService && descriptor.ServiceType == workerType);
        if (existingWorker is { Lifetime: not ServiceLifetime.Singleton })
        {
            throw new InvalidOperationException($"Background worker '{workerType}' must be registered as a singleton.");
        }

        var hostedEntries = services.Where(descriptor => !descriptor.IsKeyedService && descriptor.ServiceType == typeof(IHostedService));
        if (hostedEntries.Any(descriptor => GetHostedImplementationType(descriptor) == workerType
            && !ReferenceEquals(descriptor.ImplementationFactory, resolveWorker)))
        {
            throw new InvalidOperationException($"Background worker '{workerType}' must register its hosted entry through AddBackgroundWorker.");
        }

        if (apiType != workerType && services.Any(descriptor => !descriptor.IsKeyedService
            && descriptor.ServiceType == apiType
            && !ReferenceEquals(descriptor.ImplementationFactory, resolveWorker)))
        {
            throw new InvalidOperationException($"Background worker API '{apiType}' already has a conflicting registration.");
        }

        services.TryAddSingleton<TWorker>();
        services.TryAddSingleton<TApi>(resolveWorker);
        if (!hostedEntries.Any(descriptor => ReferenceEquals(descriptor.ImplementationFactory, resolveWorker)))
        {
            services.AddHostedService<TWorker>(resolveWorker);
            services.AddOptions<WorkerRegistrationValidation>(workerType.AssemblyQualifiedName)
                .Validate<IEnumerable<IHostedService>>(
                    static (_, hostedServices) => hostedServices.OfType<TWorker>()
                        .GroupBy(worker => worker.GetType()).All(group => group.Count() == 1),
                    $"Background worker '{workerType}' has multiple hosted entries. Register its hosted entry through AddBackgroundWorker.")
                .ValidateOnStart();
        }

        return services.TryAddBackgroundWorkerHealthCheck();
    }

    /// <summary>Registers the BackgroundWorkers health check once for the host.</summary>
    /// <param name="services">The host service collection.</param>
    /// <returns>The service collection.</returns>
    /// <example><code>services.TryAddBackgroundWorkerHealthCheck();</code></example>
    public static IServiceCollection TryAddBackgroundWorkerHealthCheck(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(descriptor => descriptor.ServiceType == typeof(BackgroundWorkerHealthCheckRegistrationMarker)))
        {
            return services;
        }

        services.AddSingleton(new BackgroundWorkerHealthCheckRegistrationMarker());
        services.AddLogging();
        services.AddHealthChecks().AddCheck<BackgroundWorkerHealthCheck>("BackgroundWorkers", tags: ["ready", "background"]);
        return services;
    }

    private static Type GetHostedImplementationType(ServiceDescriptor descriptor) =>
        descriptor.ImplementationType
        ?? descriptor.ImplementationInstance?.GetType()
        ?? descriptor.ImplementationFactory?.GetType().GenericTypeArguments[1];

    private sealed class BackgroundWorkerHealthCheckRegistrationMarker;

    private sealed class WorkerRegistrationValidation;

    private static class WorkerFactory<TWorker> where TWorker : BackgroundWorkerService
    {
        public static readonly Func<IServiceProvider, TWorker> Resolve = static provider => provider.GetRequiredService<TWorker>();
    }
}
