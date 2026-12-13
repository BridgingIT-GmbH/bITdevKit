// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Microsoft.Extensions.DependencyInjection;

using BridgingIT.DevKit.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;

/// <summary>Registers bounded provider-independent metrics persistence.</summary>
/// <example><code>services.AddMetricsStorage(configuration.GetSection("Metrics:Storage"));</code></example>
public static class MetricsStorageServiceCollectionExtensions
{
    /// <summary>Ensures one storage core, applies configuration, then explicit fluent values.</summary>
    /// <example><code>services.AddMetricsStorage(config, options => options.Retention(TimeSpan.FromDays(7)));</code></example>
    public static MetricsStorageBuilderContext AddMetricsStorage(this IServiceCollection services, IConfiguration section = null, Action<MetricsStorageOptionsBuilder> configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddNodeIdentity();
        services.TryAddSingleton(new MetricsOptions());
        services.TryAddSingleton<MetricsControl>();
        services.TryAddSingleton<IMetricsControl>(sp => sp.GetRequiredService<MetricsControl>());
        var options = services.FirstOrDefault(d => d.ServiceType == typeof(MetricsStorageOptions))?.ImplementationInstance as MetricsStorageOptions;
        if (options is null) { options = new(); services.AddSingleton(options); }

        if (!services.Any(descriptor => descriptor.ServiceType == typeof(MetricsStorageProviderSelection)))
        {
            services.AddSingleton(new MetricsStorageProviderSelection());
            services.TryAddSingleton<TimeProvider>(TimeProvider.System); services.AddLogging();
            services.TryAddSingleton<IMetricsStorageProvider, InMemoryMetricsStorageProvider>();
            services.TryAddSingleton<MetricsHealthRegistry>();
            services.TryAddSingleton<MetricsStorageDiagnostics>();
            services.TryAddSingleton<MetricsHistoryAccumulator>();
            services.TryAddSingleton<MetricsStorageProtocol>(sp => new(sp.GetRequiredService<IMetricsStorageProvider>(), sp.GetRequiredService<MetricsStorageOptions>()));
            services.TryAddSingleton<MetricsStorageQueryService>();
            services.TryAddSingleton<IMetricsStorageQueryService>(sp => sp.GetRequiredService<MetricsStorageQueryService>());
            services.TryAddSingleton<IMetricsHealthQueryService>(sp => sp.GetRequiredService<MetricsStorageQueryService>());
            services.TryAddSingleton<MetricsResourceCoordinator>();
            services.TryAddSingleton<MetricsStorageSourceRegistry>(); services.TryAddSingleton<MetricsStorageQueue>(); services.TryAddSingleton<MetricsStorageCoordinator>();
            services.AddBackgroundWorker<MetricsStorageWriterService, MetricsStorageWriterService>();
            services.AddBackgroundWorker<MetricsStorageCaptureService, MetricsStorageCaptureService>();
            services.AddBackgroundWorker<MetricsStorageMaintenanceService, MetricsStorageMaintenanceService>();
        }

        if (section is not null) section.Bind(options, binding => binding.ErrorOnUnknownConfiguration = true);
        options.ApplyExplicit();
        configure?.Invoke(new(options)); options.Validate();
        return new(services, options);
    }

    /// <summary>Selects an explicit provider once and rejects conflicting choices.</summary>
    /// <example><code>builder.WithProvider&lt;CustomMetricsProvider&gt;();</code></example>
    public static MetricsStorageBuilderContext WithProvider<TProvider>(this MetricsStorageBuilderContext context, Func<IServiceProvider, TProvider> factory = null) where TProvider : class, IMetricsStorageProvider
    {
        var selection = (MetricsStorageProviderSelection)context.Services.First(d => d.ServiceType == typeof(MetricsStorageProviderSelection)).ImplementationInstance;
        if (selection.ProviderType is not null)
        {
            if (selection.ProviderType != typeof(TProvider)) throw new InvalidOperationException("Only one explicit metrics storage provider can be selected.");
            return context;
        }

        selection.ProviderType = typeof(TProvider); context.Services.RemoveAll<IMetricsStorageProvider>();
        context.Services.AddSingleton<IMetricsStorageProvider>(sp => factory is null ? ActivatorUtilities.CreateInstance<TProvider>(sp) : factory(sp));
        return context;
    }

    /// <summary>Selects the indexed in-memory provider explicitly.</summary>
    /// <example><code>services.AddMetricsStorage().WithInMemoryProvider();</code></example>
    public static MetricsStorageBuilderContext WithInMemoryProvider(this MetricsStorageBuilderContext context) => context.WithProvider<InMemoryMetricsStorageProvider>();

    /// <summary>Registers a factory for an existing aggregation singleton without creating another listener.</summary>
    /// <example><code>services.AddMetricsStorageSource("app_metrics", sp => (IMetricsStorageSource)sp.GetRequiredService&lt;IMetricsSnapshotService&gt;());</code></example>
    public static IServiceCollection AddMetricsStorageSource(this IServiceCollection services, string sourceKey, Func<IServiceProvider, IMetricsStorageSource> factory)
    {
        services.AddMetricsStorage();
        if (!services.Any(d => d.ServiceType == typeof(MetricsStorageSourceRegistration) && d.ImplementationInstance is MetricsStorageSourceRegistration source && source.SourceKey == sourceKey)) services.AddSingleton(new MetricsStorageSourceRegistration(sourceKey, factory));
        return services;
    }
}
