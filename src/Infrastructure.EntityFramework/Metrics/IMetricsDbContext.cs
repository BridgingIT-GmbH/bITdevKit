// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.EntityFramework.Metrics;

using Microsoft.EntityFrameworkCore;

/// <summary>Requires the two annotation-configured metrics sets on the host context.</summary>
/// <example><code>public DbSet&lt;MetricsRecordEntity&gt; MetricsRecords => this.Set&lt;MetricsRecordEntity&gt;();</code></example>
public interface IMetricsDbContext
{
    /// <summary>Gets the metrics observations and checkpoints.</summary>
    /// <example><code>var records = context.MetricsRecords;</code></example>
    DbSet<MetricsRecordEntity> MetricsRecords { get; }

    /// <summary>Gets application generation, independent writer admission, and shared-resource coordination state.</summary>
    /// <example><code>var state = context.MetricsState;</code></example>
    DbSet<MetricsStateEntity> MetricsState { get; }
}
