// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Microsoft.Extensions.DependencyInjection;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation.Web.Dashboard;

/// <summary>Connects independently registered runtime features to the dashboard host.</summary>
/// <example><code>services.AddHttpClient("shipping").WithDashboard();</code></example>
public static class IntegrationDashboardExtensions
{
    /// <summary>Enables Integrations and configures certificate operations on this host.</summary>
    /// <example><code>certificates.WithDashboard(d => d.AllowOperations().WithOperationsPolicy("Manage"));</code></example>
    public static CertificatesBuilder WithDashboard(this CertificatesBuilder builder, Action<IntegrationDashboardOptions> configure = null)
    {
        Register(builder.Services, "certificates", configure);
        return builder;
    }

    /// <summary>Enables Integrations and configures access token operations on this host.</summary>
    /// <example><code>tokens.WithDashboard();</code></example>
    public static AccessTokensBuilder WithDashboard(this AccessTokensBuilder builder, Action<IntegrationDashboardOptions> configure = null)
    {
        Register(builder.Services, "access-tokens", configure);
        return builder;
    }

    /// <summary>Enables Integrations and configures manual checks for registered HTTP clients on this host.</summary>
    /// <example><code>services.AddHttpClient("shipping").WithDashboard();</code></example>
    public static IHttpClientBuilder WithDashboard(this IHttpClientBuilder builder, Action<IntegrationDashboardOptions> configure = null)
    {
        Register(builder.Services, "http-clients", configure);
        return builder;
    }

    /// <summary>Enables the separate Secrets page without granting write permission.</summary>
    /// <example><code>secrets.WithDashboard(d => d.WithManagementPolicy("ManageSecrets"));</code></example>
    public static SecretsBuilder WithDashboard(this SecretsBuilder builder, Action<SecretsDashboardOptions> configure = null)
    {
        var options = new SecretsDashboardOptions();
        configure?.Invoke(options);
        Register(builder.Services, new("secrets", options.ManagementPolicy, options.ReadPolicy));
        return builder;
    }

    private static void Register(IServiceCollection services, string feature, Action<IntegrationDashboardOptions> configure)
    {
        var options = new IntegrationDashboardOptions();
        configure?.Invoke(options);
        Register(services, new(feature, options.OperationsEnabled ? options.Policy : null));
    }

    private static void Register(IServiceCollection services, IntegrationDashboardRegistration registration)
    {
        if (!services.Any(d => !d.IsKeyedService && d.ImplementationInstance is IntegrationDashboardRegistration existing && existing == registration))
        {
            services.AddSingleton(registration);
        }
    }
}
