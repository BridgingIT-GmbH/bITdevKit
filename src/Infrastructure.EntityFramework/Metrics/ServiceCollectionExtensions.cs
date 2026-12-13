// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Microsoft.Extensions.DependencyInjection;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Infrastructure.EntityFramework.Metrics;
using Microsoft.EntityFrameworkCore;

/// <summary>Selects host-owned EF persistence independently of metrics collection.</summary>
/// <example><code>services.AddMetrics(o => o.WithEntityFramework&lt;LedgerDbContext&gt;());</code></example>
public static class MetricsEntityFrameworkServiceCollectionExtensions
{
    /// <summary>Selects host-owned EF metrics storage through the metrics feature builder.</summary>
    /// <typeparam name="TContext">The host context exposing both annotated metrics sets.</typeparam>
    /// <param name="context">The metrics feature builder.</param>
    /// <returns>The current metrics builder.</returns>
    /// <example><code>services.AddMetrics(o => o.WithEntityFramework&lt;LedgerDbContext&gt;());</code></example>
    public static MetricsBuilderContext WithEntityFramework<TContext>(this MetricsBuilderContext context) where TContext : DbContext, IMetricsDbContext
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Services.AddMetricsStorage().WithEntityFrameworkProvider<TContext>();
        return context;
    }

    /// <summary>Selects SQL Server, PostgreSQL, or SQLite through the registered host context.</summary>
    /// <example><code>services.AddMetricsStorage().WithEntityFrameworkProvider&lt;LedgerDbContext&gt;();</code></example>
    public static MetricsStorageBuilderContext WithEntityFrameworkProvider<TContext>(this MetricsStorageBuilderContext context) where TContext : DbContext, IMetricsDbContext =>
        context.WithProvider<EntityFrameworkMetricsStorageProvider<TContext>>(services => new(services.GetRequiredService<IServiceScopeFactory>(), services.GetRequiredService<MetricsStorageOptions>(), services.GetService<TimeProvider>()));
}
