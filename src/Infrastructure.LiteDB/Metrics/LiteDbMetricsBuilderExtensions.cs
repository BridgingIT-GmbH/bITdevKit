// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Microsoft.Extensions.DependencyInjection;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Infrastructure.LiteDb;

/// <summary>Selects independent native metrics persistence through the registered database owner.</summary>
/// <example><code>services.AddMetrics(o => o.WithLiteDb());</code></example>
public static class LiteDbMetricsBuilderExtensions
{
    /// <summary>Selects native metrics storage through the metrics feature builder.</summary>
    /// <param name="context">The metrics feature builder.</param>
    /// <param name="configure">The optional named database and collection namespace settings.</param>
    /// <returns>The current metrics builder.</returns>
    /// <example><code>services.AddMetrics(o => o.WithLiteDb(options => options.DatabaseName = "telemetry"));</code></example>
    public static MetricsBuilderContext WithLiteDb(this MetricsBuilderContext context, Action<LiteDbFeatureOptions> configure = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Services.AddMetricsStorage().WithLiteDbProvider(configure);
        return context;
    }

    /// <summary>Registers exactly the metrics records and state feature collections.</summary>
    /// <example><code>services.AddMetricsStorage().WithLiteDbProvider(options => options.DatabaseName = "telemetry");</code></example>
    public static MetricsStorageBuilderContext WithLiteDbProvider(this MetricsStorageBuilderContext context, Action<LiteDbFeatureOptions> configure = null)
    {
        var options = context.Services.RegisterLiteDbFeature("metrics", ["records", "state"], configure);
        if (options.MaxMaterializedRows < Math.Max(context.Options.SweepBatchSize, Math.Max(context.Options.BatchSize, context.Options.ReadPageSize)) + 1) throw new ArgumentException("Native materialization bounds are smaller than metrics command bounds.");
        return context.WithProvider<LiteDbMetricsStorageProvider>(sp => new(new(sp.GetRequiredService<IServiceScopeFactory>(), options), sp.GetRequiredService<MetricsStorageOptions>(), sp.GetService<TimeProvider>()));
    }
}
