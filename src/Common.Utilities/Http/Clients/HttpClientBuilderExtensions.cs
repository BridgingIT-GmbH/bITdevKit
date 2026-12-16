// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace Microsoft.Extensions.DependencyInjection;

using BridgingIT.DevKit.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;

/// <summary>Composes per-client integration policy with named and typed factory registrations.</summary>
/// <example><code>services.AddHttpClient("shipping").Configure(configuration, c =&gt; c.WithMetrics());</code></example>
public static partial class DevKitHttpClientBuilderExtensions
{
    /// <summary>Binds only the HTTP section matching the builder name.</summary>
    /// <example><code>services.AddHttpClient("shipping").Configure(configuration);</code></example>
    public static IHttpClientBuilder Configure(this IHttpClientBuilder builder, IConfiguration configuration) =>
        builder.Configure(configuration, null);

    /// <summary>Configures an HTTP client entirely in code.</summary>
    /// <example><code>services.AddHttpClient("shipping").Configure(c =&gt; c.WithMetrics());</code></example>
    public static IHttpClientBuilder Configure(this IHttpClientBuilder builder, Action<HttpClientConfigurationBuilder> configure) =>
        builder.Configure(null, configure);

    /// <summary>Applies explicit overrides after binding the selected client, preserving existing handlers.</summary>
    /// <example><code>services.AddHttpClient("shipping").Configure(configuration, c =&gt; c.WithResilience());</code></example>
    public static IHttpClientBuilder Configure(this IHttpClientBuilder builder, IConfiguration configuration,
        Action<HttpClientConfigurationBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        var registration = services.Where(d => d.ServiceType == typeof(HttpClientRegistration))
            .Select(d => d.ImplementationInstance as HttpClientRegistration).FirstOrDefault(r => r?.name == builder.Name);

        if (registration == null)
        {
            if (!services.Any(d => d.ServiceType == typeof(HttpClientRegistration)))
            {
                services.TryAddSingleton(TimeProvider.System);
                services.TryAddSingleton<IMetricsService, MetricsService>();
                services.TryAddSingleton<HttpClientStatusProvider>();
                services.TryAddSingleton<IHttpClientStatusProvider>(sp => sp.GetRequiredService<HttpClientStatusProvider>());
                services.TryAddSingleton<IHttpClientHealthTransport, HttpClientHealthTransport>();
                services.TryAddEnumerable(ServiceDescriptor.Singleton<IHttpMessageHandlerBuilderFilter, HttpClientPipeline>());
                HttpClientPipeline.RegisterFactory(services);
                services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, HttpClientRegistration.Validation>());
                RegisterChecks(services);
            }

            registration = new HttpClientRegistration(builder.Name);
            services.AddSingleton(registration);
            builder.RemoveAllLoggers();
            builder.ConfigureHttpClient((sp, client) =>
                sp.GetRequiredService<HttpClientStatusProvider>().Find(builder.Name).Configure(client));
        }

        registration.Configure(services, configuration, configure);
        return builder;
    }

    static partial void RegisterChecks(IServiceCollection services);

    /// <summary>Configures a fixed API key for this client.</summary>
    /// <example><code>builder.WithApiKey(value);</code></example>
    public static IHttpClientBuilder WithApiKey(this IHttpClientBuilder builder, string value, string headerName = "X-Api-Key") =>
        builder.Configure(c => c.WithApiKey(value, headerName));

    /// <summary>Sends a fixed API key in the selected header or query parameter.</summary>
    /// <example><code>builder.WithApiKey(key, ApiKeyLocation.Query, "key");</code></example>
    public static IHttpClientBuilder WithApiKey(this IHttpClientBuilder builder, string value, ApiKeyLocation location, string name = null) =>
        builder.Configure(c => c.WithApiKey(value, location, name));

    /// <summary>Configures an API key from Secrets for this client.</summary>
    /// <example><code>builder.WithApiKeyFromSecret("shipping-key");</code></example>
    public static IHttpClientBuilder WithApiKeyFromSecret(this IHttpClientBuilder builder, string key, string headerName = "X-Api-Key") =>
        builder.Configure(c => c.WithApiKeyFromSecret(key, headerName));

    /// <summary>Sends a named secret in the selected header or query parameter.</summary>
    /// <example><code>builder.WithApiKeyFromSecret("weather-key", ApiKeyLocation.Query);</code></example>
    public static IHttpClientBuilder WithApiKeyFromSecret(this IHttpClientBuilder builder, string key, ApiKeyLocation location, string name = null) =>
        builder.Configure(c => c.WithApiKeyFromSecret(key, location, name));

    /// <summary>Reads an API key from configuration for each operation and sends it in a request header.</summary>
    /// <example><code>builder.WithApiKeyFromConfiguration(configuration, "Weather:Key", "X-Weather-Key");</code></example>
    public static IHttpClientBuilder WithApiKeyFromConfiguration(this IHttpClientBuilder builder, IConfiguration configuration, string path,
        string headerName = "X-Api-Key") =>
        builder.Configure(c => c.WithApiKeyFromConfiguration(configuration, path, headerName));

    /// <summary>Reads an API key from configuration and sends it in the selected header or query parameter.</summary>
    /// <example><code>builder.WithApiKeyFromConfiguration(configuration, "Weather:Key", ApiKeyLocation.Query);</code></example>
    public static IHttpClientBuilder WithApiKeyFromConfiguration(this IHttpClientBuilder builder, IConfiguration configuration, string path,
        ApiKeyLocation location, string name = null) =>
        builder.Configure(c => c.WithApiKeyFromConfiguration(configuration, path, location, name));

    /// <summary>Configures HTTP Basic credentials for this client.</summary>
    /// <example><code>builder.WithBasicAuthentication(user, password);</code></example>
    public static IHttpClientBuilder WithBasicAuthentication(this IHttpClientBuilder builder, string userName, string password) =>
        builder.Configure(c => c.WithBasicAuthentication(userName, password));

    /// <summary>Configures a Basic password from Secrets for this client.</summary>
    /// <example><code>builder.WithBasicAuthenticationFromSecret(user, "shipping-password");</code></example>
    public static IHttpClientBuilder WithBasicAuthenticationFromSecret(this IHttpClientBuilder builder, string userName, string key) =>
        builder.Configure(c => c.WithBasicAuthenticationFromSecret(userName, key));

    /// <summary>Configures a named bearer token for this client.</summary>
    /// <example><code>builder.WithAccessToken("shipping-token");</code></example>
    public static IHttpClientBuilder WithAccessToken(this IHttpClientBuilder builder, string name) =>
        builder.Configure(c => c.WithAccessToken(name));

    /// <summary>Configures mutual TLS with a named identity for this client.</summary>
    /// <example><code>builder.WithClientCertificate("shipping-client");</code></example>
    public static IHttpClientBuilder WithClientCertificate(this IHttpClientBuilder builder, string name) =>
        builder.Configure(c => c.WithClientCertificate(name));

    /// <summary>Configures a private root certificate for this client.</summary>
    /// <example><code>builder.WithTrustedCertificateAuthority("shipping-root");</code></example>
    public static IHttpClientBuilder WithTrustedCertificateAuthority(this IHttpClientBuilder builder, string name) =>
        builder.Configure(c => c.WithTrustedCertificateAuthority(name));

    /// <summary>Configures a development server verification override for this client.</summary>
    /// <example><code>builder.IgnoreServerCertificateValidation(false);</code></example>
    public static IHttpClientBuilder IgnoreServerCertificateValidation(this IHttpClientBuilder builder, bool enabled = true) =>
        builder.Configure(c => c.IgnoreServerCertificateValidation(enabled));

    /// <summary>Configures per-operation and per-attempt metrics for this client.</summary>
    /// <example><code>builder.WithMetrics();</code></example>
    public static IHttpClientBuilder WithMetrics(this IHttpClientBuilder builder, bool enabled = true) =>
        builder.Configure(c => c.WithMetrics(enabled));

    /// <summary>Configures a single resilience pipeline for this client.</summary>
    /// <example><code>builder.WithResilience();</code></example>
    public static IHttpClientBuilder WithResilience(this IHttpClientBuilder builder, bool enabled = true) =>
        builder.Configure(c => c.WithResilience(enabled));

    /// <summary>Configures stable write keys for this client.</summary>
    /// <example><code>builder.WithIdempotency();</code></example>
    public static IHttpClientBuilder WithIdempotency(this IHttpClientBuilder builder, string headerName = "Idempotency-Key") =>
        builder.Configure(c => c.WithIdempotency(headerName));

    /// <summary>Configures per-attempt simulations for this client.</summary>
    /// <example><code>builder.WithChaos(chaos =&gt; chaos.Enabled(false));</code></example>
    public static IHttpClientBuilder WithChaos(this IHttpClientBuilder builder, Action<HttpChaosBuilder> configure) =>
        builder.Configure(c => c.WithChaos(configure));
}
