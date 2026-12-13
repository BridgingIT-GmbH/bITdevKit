// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license
namespace Microsoft.Extensions.Hosting;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Core;
using Serilog.Debugging;
using Serilog.Events;
using Serilog.Extensions.Hosting;
using EnvironmentExtensions = BridgingIT.DevKit.Presentation.EnvironmentExtensions;

/// <summary>
/// Provides extension methods for configuring Serilog logging on an <see cref="IHostBuilder"/>.
/// </summary>
/// <remarks>
/// These extensions set up Serilog when the global logger is silent or reloadable. Final logger creation resolves the shared node identity from application services.
/// They also establish a <see cref="LoggingLevelSwitch"/> which enables dynamic log level changes at runtime via console commands.
/// Optionally, OpenTelemetry forwarding can be enabled when OTLP configuration values are present.
/// </remarks>
/// <example><code>builder.Host.ConfigureLogging(builder.Configuration);</code></example>
public static class HostBuilderExtensions
{
    /// <summary>
    /// Configures Serilog logging directly on a logging builder and registers runtime log level console commands.
    /// </summary>
    /// <param name="builder">The logging builder to configure.</param>
    /// <param name="services">The service collection used to register optional log commands.</param>
    /// <param name="configuration">The application configuration.</param>
    /// <param name="exclusionPatterns">Optional collection of Serilog expression filters to exclude log events.</param>
    /// <param name="selfLogEnabled">If <c>true</c>, enables Serilog self-log output to <see cref="Console.Error"/> for diagnostics.</param>
    /// <param name="registerLogCommands">If <c>true</c>, registers console commands for listing, getting and setting the active log level at runtime.</param>
    /// <returns>The same <see cref="ILoggingBuilder"/> instance for chaining.</returns>
    /// <example><code>builder.Logging.ConfigureLogging(builder.Services, builder.Configuration);</code></example>
    public static ILoggingBuilder ConfigureLogging(
        this ILoggingBuilder builder,
        IServiceCollection services,
        IConfiguration configuration,
        string[] exclusionPatterns = null,
        bool selfLogEnabled = false,
        bool registerLogCommands = true)
    {
        EnsureArg.IsNotNull(builder, nameof(builder));
        EnsureArg.IsNotNull(services, nameof(services));
        EnsureArg.IsNotNull(configuration, nameof(configuration));

        if (selfLogEnabled) SelfLog.Enable(Console.Error);
        if (!EnvironmentExtensions.IsBuildTimeOpenApiGeneration())
        {
            ConfigureLoggingServices(services, configuration, logger =>
                ConfigureLogger(logger, configuration, exclusionPatterns, configuration), registerLogCommands);
        }

        return builder;
    }

    /// <summary>
    /// Configures Serilog logging from application configuration (appsettings) and registers runtime log level console commands.
    /// </summary>
    /// <param name="builder">The host builder to configure.</param>
    /// <param name="configuration">Optional configuration root used (only) for OpenTelemetry sink setup. Serilog itself is read from the host builder context configuration.</param>
    /// <param name="exclusionPatterns">Optional collection of Serilog expression filters to exclude log events (added in addition to default health/otel exclusions).</param>
    /// <param name="selfLogEnabled">If <c>true</c>, enables Serilog self-log output to <see cref="Console.Error"/> for diagnostics.</param>
    /// <param name="registerLogCommands">If <c>true</c>, registers console commands for listing, getting and setting the active log level at runtime.</param>
    /// <returns>The same <see cref="IHostBuilder"/> instance for chaining.</returns>
    /// <remarks>
    /// The minimum level is controlled through a <see cref="LoggingLevelSwitch"/> whose initial value is read from <c>Serilog:MinimumLevel:Default</c> in configuration.
    /// </remarks>
    /// <example><code>builder.Host.ConfigureLogging(builder.Configuration);</code></example>
    public static IHostBuilder ConfigureLogging(
        this IHostBuilder builder,
        IConfiguration configuration = null,
        string[] exclusionPatterns = null,
        bool selfLogEnabled = false,
        bool registerLogCommands = true)
    {
        EnsureArg.IsNotNull(builder, nameof(builder));

        if (selfLogEnabled) SelfLog.Enable(Console.Error);
        if (!EnvironmentExtensions.IsBuildTimeOpenApiGeneration())
        {
            builder.ConfigureServices((context, services) =>
                ConfigureLoggingServices(services, context.Configuration, logger =>
                    ConfigureLogger(logger, context.Configuration, exclusionPatterns, configuration), registerLogCommands));
        }

        return builder;
    }

    /// <summary>
    /// Configures Serilog logging using a custom configuration action and registers runtime log level console commands.
    /// </summary>
    /// <param name="builder">The host builder to configure.</param>
    /// <param name="configure">An action that receives a new <see cref="LoggerConfiguration"/> for custom sink/enrichment setup.</param>
    /// <param name="logEventLevel">Initial minimum log level applied to the dynamic <see cref="LoggingLevelSwitch"/>.</param>
    /// <param name="selfLogEnabled">If <c>true</c>, enables Serilog self-log output to <see cref="Console.Error"/> for diagnostics.</param>
    /// <param name="registerLogCommands">If <c>true</c>, registers console commands for listing, getting and setting the active log level at runtime.</param>
    /// <returns>The same <see cref="IHostBuilder"/> instance for chaining.</returns>
    /// <remarks>
    /// This overload does not read Serilog configuration from appsettings; the caller configures sinks and optional enrichers. Canonical node enrichment is appended after the callback.
    /// </remarks>
    /// <example><code>builder.Host.ConfigureLogging(logger => logger.WriteTo.Console());</code></example>
    public static IHostBuilder ConfigureLogging(
        this IHostBuilder builder,
        Action<LoggerConfiguration> configure,
        LogEventLevel logEventLevel = LogEventLevel.Debug,
        bool selfLogEnabled = false,
        bool registerLogCommands = true)
    {
        EnsureArg.IsNotNull(builder, nameof(builder));
        EnsureArg.IsNotNull(configure, nameof(configure));

        if (selfLogEnabled) SelfLog.Enable(Console.Error);
        builder.ConfigureServices((context, services) =>
            ConfigureLoggingServices(services, context.Configuration, logger =>
            {
                configure(logger);
                ConfigureLevelSwitch(logger, logEventLevel);
            }, registerLogCommands));

        return builder;
    }

    private static void ConfigureLoggingServices(IServiceCollection services, IConfiguration configuration,
        Action<LoggerConfiguration> configure, bool registerLogCommands)
    {
        if (Log.Logger.GetType().Name != "SilentLogger" && Log.Logger is not ReloadableLogger ||
            services.Any(descriptor => descriptor.ServiceType == typeof(LoggingRegistration))) return;

        services.AddSingleton(new LoggingRegistration());
        services.AddNodeIdentity(configuration.GetSection("NodeIdentity"));
        services.AddLogging(logging => logging.ClearProviders());
        services.AddSerilog((provider, logger) =>
        {
            configure(logger);
            logger.Enrich.WithNodeIdentity(provider.GetRequiredService<INodeIdentityProvider>());
        });

        if (registerLogCommands)
        {
            services.AddTransient<IConsoleCommand, LogLevelListConsoleCommand>();
            services.AddTransient<IConsoleCommand, LogLevelGetConsoleCommand>();
            services.AddTransient<IConsoleCommand, LogLevelSetConsoleCommand>();
        }
    }

    private static void ConfigureLogger(LoggerConfiguration logger, IConfiguration configuration,
        string[] exclusionPatterns, IConfiguration openTelemetryConfiguration)
    {
        logger.Filter.ByExcluding("RequestPath like '/health%'");
        logger.Filter.ByExcluding("RequestPath like '/api/events/raw'");
        logger.Filter.ByExcluding("StartsWith(@Message, 'Execution attempt. Source')");
        foreach (var expression in exclusionPatterns ?? []) logger.Filter.ByExcluding(expression);
        if (openTelemetryConfiguration is not null) WriteToOpenTelemetry(logger, openTelemetryConfiguration);
        logger.ReadFrom.Configuration(configuration);
        var level = Enum.TryParse<LogEventLevel>(configuration["Serilog:MinimumLevel:Default"], out var configuredLevel)
            ? configuredLevel : LogEventLevel.Debug;
        ConfigureLevelSwitch(logger, level);
    }

    private static void ConfigureLevelSwitch(LoggerConfiguration logger, LogEventLevel level)
    {
        var levelSwitch = new LoggingLevelSwitch(level);
        LogLevelSwitchProvider.SetControlSwitch(levelSwitch);
        logger.MinimumLevel.ControlledBy(levelSwitch);
    }

    private sealed class LoggingRegistration { }

    /// <summary>
    /// Adds an OpenTelemetry sink to the provided <see cref="LoggerConfiguration"/> when OTLP environment/configuration variables are present.
    /// </summary>
    /// <param name="loggerConfiguration">The logger configuration to modify.</param>
    /// <param name="configuration">Configuration for reading OTLP endpoint, headers and resource attributes.</param>
    /// <remarks>
    /// Expected configuration keys: <c>OTEL_EXPORTER_OTLP_ENDPOINT</c>, <c>OTEL_EXPORTER_OTLP_HEADERS</c> (comma separated key=value) and <c>OTEL_RESOURCE_ATTRIBUTES</c> (single key=value).
    /// Throws if headers or attributes are malformed.
    /// </remarks>
    private static void WriteToOpenTelemetry(LoggerConfiguration loggerConfiguration, IConfiguration configuration)
    {
        if (!string.IsNullOrEmpty(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"])) // add serilog > otel > aspire log forwarder
        {
            loggerConfiguration.WriteTo.OpenTelemetry(
                options => // https://github.com/serilog/serilog-sinks-opentelemetry?tab=readme-ov-file#getting-started
                {
                    options.Endpoint = configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
                    foreach (var header in ParseKeyValuePairs(configuration["OTEL_EXPORTER_OTLP_HEADERS"], "OTEL_EXPORTER_OTLP_HEADERS"))
                    {
                        options.Headers.Add(header.Key, header.Value);
                    }

                    options.ResourceAttributes.Add("service.name", "presentation-web-server");

                    foreach (var attribute in ParseKeyValuePairs(configuration["OTEL_RESOURCE_ATTRIBUTES"], "OTEL_RESOURCE_ATTRIBUTES"))
                    {
                        options.ResourceAttributes[attribute.Key] = attribute.Value;
                    }
                });
        }
    }

    private static IEnumerable<KeyValuePair<string, string>> ParseKeyValuePairs(string value, string configurationKey)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            yield break;
        }

        foreach (var pair in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separatorIndex = pair.IndexOf('=');
            if (separatorIndex <= 0 || separatorIndex == pair.Length - 1)
            {
                throw new Exception($"Invalid {configurationKey} format {pair}");
            }

            yield return new KeyValuePair<string, string>(
                pair[..separatorIndex].Trim(),
                pair[(separatorIndex + 1)..].Trim());
        }
    }
}
