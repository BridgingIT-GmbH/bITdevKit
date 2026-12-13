// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;

/// <summary>
/// Provides fluent configuration for the devkit metrics feature registration.
/// </summary>
/// <example>
/// <code>
/// services.AddMetrics(options => options
///     .Enabled(true)
///     .AddEndpoints(true));
/// </code>
/// </example>
public class MetricsBuilderContext(IServiceCollection services, MetricsOptions options)
{
    /// <summary>
    /// Gets the service collection being configured.
    /// </summary>
    /// <example><code>var services = context.Services;</code></example>
    public IServiceCollection Services { get; } = services;

    /// <summary>
    /// Gets the metrics feature options being configured.
    /// </summary>
    /// <example><code>var enabled = context.Options.Enabled;</code></example>
    public MetricsOptions Options { get; } = options;

    /// <summary>Registers application-wide ad hoc dashboard controls using the existing Broadcasting feature.</summary>
    /// <returns>The same builder.</returns>
    /// <example><code>services.AddMetrics(o => o.WithBroadcastingControls());</code></example>
    public MetricsBuilderContext WithBroadcastingControls()
    {
        this.Services.AddBroadcasting().AddHandler<MetricsControlBroadcast, MetricsControlBroadcastHandler>();
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton<MetricsControlBroadcastExecutionTracker>(this.Services);
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton<MetricsControlBroadcastService>(this.Services);
        return this;
    }

    /// <summary>Selects the initial collection state; runtime controls remain available.</summary>
    /// <param name="enabled">Whether collection starts enabled.</param>
    /// <returns>The current metrics builder.</returns>
    /// <example><code>services.AddMetrics(o => o.Enabled());</code></example>
    public MetricsBuilderContext Enabled(bool enabled = true)
    {
        this.Options.Enabled = enabled;
        return this;
    }

    /// <summary>Enables or disables registration of the metrics endpoints.</summary>
    /// <param name="enabled">Whether endpoints are registered.</param>
    /// <returns>The current metrics builder.</returns>
    /// <example><code>services.AddMetrics(o => o.Enabled().AddEndpoints());</code></example>
    public MetricsBuilderContext AddEndpoints(bool enabled = true)
    {
        this.Options.EndpointsEnabled = enabled;
        return this;
    }

    /// <summary>Configures background persistence, retention, and bounded buffering.</summary>
    /// <param name="section">The optional Metrics:Storage configuration section.</param>
    /// <param name="configure">Explicit fluent overrides applied after configuration.</param>
    /// <returns>The current metrics builder for provider selection and further composition.</returns>
    /// <example><code>services.AddMetrics(o => o.WithStorage(configuration.GetSection("Metrics:Storage"), storage => storage.Retention(TimeSpan.FromDays(7))));</code></example>
    public MetricsBuilderContext WithStorage(IConfiguration section = null, Action<MetricsStorageOptionsBuilder> configure = null)
    {
        this.Services.AddMetricsStorage(section, configure);
        return this;
    }

    /// <summary>Reads the health settings from the supplied section. Fluent thresholds always take precedence.</summary>
    /// <example><code>services.AddMetrics(o => o.WithHealth(configuration.GetSection("Metrics:Health")));</code></example>
    public MetricsBuilderContext WithHealth(IConfiguration section)
    {
        ArgumentNullException.ThrowIfNull(section);
        if (section.GetValue<int?>(nameof(MetricsOptions.StaleIntervalMultiplier)) is { } multiplier)
        {
            this.Options.ConfigureStaleIntervalMultiplier(multiplier);
        }

        return this;
    }

    /// <summary>Sets the positive number of collection intervals before a scheduled group becomes stale.</summary>
    /// <example><code>services.AddMetrics(o => o.StaleIntervalMultiplier(3));</code></example>
    public MetricsBuilderContext StaleIntervalMultiplier(int value)
    {
        this.Options.StaleIntervalMultiplier = value;
        return this;
    }
}
