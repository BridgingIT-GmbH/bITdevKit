// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Microsoft.Extensions.DependencyInjection;

using BridgingIT.DevKit.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;

/// <summary>Composes a single case-insensitive certificate registry for the host.</summary>
/// <example><code>services.AddCertificates(c => c.Add("client", b => b.FromFile(path)));</code></example>
public static class CertificatesServiceCollectionExtensions
{
    /// <summary>Registers named certificate definitions and reopens the same builder across modules.</summary>
    /// <example><code>services.AddCertificates(c => c.WithMetrics().WithHealthChecks());</code></example>
    public static CertificatesBuilder AddCertificates(this IServiceCollection services, Action<CertificatesBuilder> configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var builder = services.FirstOrDefault(x => x.ServiceType == typeof(CertificatesBuilder))?.ImplementationInstance as CertificatesBuilder;
        if (builder is null)
        {
            builder = new CertificatesBuilder(services);
            services.AddSingleton(builder);
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<CertificateProvider>();
            services.AddSingleton<ISecretConsumerSource>(sp => sp.GetRequiredService<CertificateProvider>());
            services.TryAddSingleton<ICertificateProvider>(sp => sp.GetRequiredService<CertificateProvider>());
            services.TryAddSingleton<ICertificateBindingProvider>(sp => sp.GetRequiredService<CertificateProvider>());
            services.TryAddSingleton<ICertificateOperations>(sp => sp.GetRequiredService<CertificateProvider>());
            services.TryAddSingleton<ICertificateStatusProvider>(sp => sp.GetRequiredService<CertificateProvider>());
            services.AddHostedService<CertificateLoadingService>();
            services.AddHostedService<CertificateReloadWorker>();
        }

        configure?.Invoke(builder);
        return builder;
    }

    /// <summary>Combines the host's Certificates settings with higher-priority explicit choices.</summary>
    /// <example><code>services.AddCertificates(configuration, c => c.Add("client", b => b.ForClientAuthentication()));</code></example>
    public static CertificatesBuilder AddCertificates(this IServiceCollection services, IConfiguration configuration, Action<CertificatesBuilder> configure = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var builder = services.AddCertificates();
        builder.AddConfiguration(configuration);
        configure?.Invoke(builder);
        return builder;
    }
}
