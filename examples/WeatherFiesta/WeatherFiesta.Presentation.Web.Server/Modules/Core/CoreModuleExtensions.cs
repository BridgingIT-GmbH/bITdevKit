// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Presentation.Web.Server.Modules.Core;

using System.ClientModel;
using BridgingIT.DevKit.Examples.WeatherFiesta.Domain.Modules.Core.Model;
using BridgingIT.DevKit.Examples.WeatherFiesta.Infrastructure;
using BridgingIT.DevKit.Examples.WeatherFiesta.Infrastructure.OpenMeteo;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using OpenAI;

/// <summary>
/// Extension methods for registering Core module services.
/// </summary>
/// <example><code>services.AddOpenMeteo(moduleConfiguration);</code></example>
public static class CoreModuleExtensions
{
    /// <summary>
    /// Registers one authenticated client for Open-Meteo forecasts, geocoding and health checks.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="moduleConfiguration">The Core module configuration.</param>
    /// <returns>The service collection for continued configuration.</returns>
    /// <example><code>services.AddOpenMeteo(moduleConfiguration);</code></example>
    public static IServiceCollection AddOpenMeteo(this IServiceCollection services, CoreModuleConfiguration moduleConfiguration)
    {
        var api = moduleConfiguration.OpenMeteo;
        services.AddHttpClient<IOpenMeteoClient, OpenMeteoClient>("open-meteo")
            .Configure(client => client
                .WithBaseAddress(api.ForecastBaseUrl)
                .WithTrustedOrigin(Origin(api.GeocodingBaseUrl))
                .WithTrustedOrigin(Origin(api.LookupBaseUrl))
                .WithTimeout(TimeSpan.FromSeconds(api.TimeoutSeconds))
                .WithApiKeyFromSecret("open-meteo-api-key", ApiKeyLocation.Query, api.ApiKeyQueryParameterName)
                .RequireAuthentication()
                .RequireHttps()
                .WithMetrics())
            .AddCorrelationIdPropagation()
            .WithDashboard();

        services.Configure<OpenMeteoClientOptions>(options =>
        {
            options.GeocodingBaseUrl = api.GeocodingBaseUrl;
            options.ForecastBaseUrl = api.ForecastBaseUrl;
            options.LookupBaseUrl = api.LookupBaseUrl;
            options.TimeoutSeconds = api.TimeoutSeconds;
            options.RetryCount = api.RetryCount;
            options.RetryDelayMs = api.RetryDelayMs;
            options.InterCallDelayMs = api.InterCallDelayMs;
        });

        // Weather agent (Application-level abstraction)
        services.AddScoped<IWeatherAgent, OpenMeteoWeatherAgent>();

        // Geocoding client adapter (Application-level abstraction)
        services.AddScoped<IWeatherGeocodingClient, OpenMeteoGeocodingClient>();

        services.AddHealthChecks()
            .AddCheck<OpenMeteoHealthCheck>(
                "openmeteo",
                HealthStatus.Unhealthy,
                ["external", "weather", "openmeteo"]);

        return services;

        static string Origin(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? uri.GetLeftPart(UriPartial.Authority) : string.Empty;
    }

    /// <summary>
    /// Configures the Entities dashboard page for the Core ActiveEntity types. The roles may edit entities;
    /// every other dashboard user gets a read-only view. Non-public setters are enabled because the
    /// Core entities use private setters and constructors.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="editRoles">The roles that may create, update and delete entities.</param>
    /// <returns>The service collection for continued configuration.</returns>
    /// <example><code>services.AddCoreEntitiesDashboard(Role.Administrators);</code></example>
    public static IServiceCollection AddCoreEntitiesDashboard(this IServiceCollection services, params string[] editRoles)
    {
        return services.AddEntitiesDashboard(options =>
        {
            foreach (var role in editRoles)
            {
                options.EditRoles.Add(role);
            }

            options.Entity<City>(e => e.AllowNonPublicSetters());
            options.Entity<UserCity>(e => e.AllowNonPublicSetters());
            options.Entity<CurrentWeather>(e => e.AllowNonPublicSetters());
            options.Entity<WeatherForecast>(e => e.AllowNonPublicSetters());
            options.Entity<WeatherReport>(e => e.AllowNonPublicSetters());
            options.Entity<UserProfile>(e => e.AllowNonPublicSetters());
            options.Entity<UserSubscription>(e => e.AllowNonPublicSetters());
        });
    }

    /// <summary>
    /// Adds the local OpenAI-compatible weather report text generator.
    /// </summary>
    public static IServiceCollection AddWeatherReportTextGeneration(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<WeatherReportTextGenerationOptions>(configuration.GetSection("Modules:Core:WeatherReports:TextGeneration"));
        services.AddSingleton(serviceProvider =>
        {
            var options = serviceProvider.GetRequiredService<IOptions<WeatherReportTextGenerationOptions>>().Value;
            return new OpenAIClient(
                    new ApiKeyCredential(options.ApiKey),
                    new OpenAIClientOptions { Endpoint = new Uri(options.Endpoint.TrimEnd('/')) })
                .GetChatClient(options.Model)
                .AsIChatClient();
        });
        services.AddScoped<IWeatherReportTextGenerator, WeatherReportAITextGenerator>();

        return services;
    }
}
