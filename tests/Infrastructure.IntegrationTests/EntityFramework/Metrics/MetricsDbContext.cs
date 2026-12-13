// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.MetricsStorage;

using BridgingIT.DevKit.Infrastructure.EntityFramework.Metrics;
using Microsoft.EntityFrameworkCore;

/// <summary>Discovers both metrics entities through sets and their own annotations.</summary>
/// <example><code>await context.Database.EnsureCreatedAsync();</code></example>
public sealed class MetricsDbContext(DbContextOptions<MetricsDbContext> options) : DbContext(options), IMetricsDbContext
{
    /// <inheritdoc />
    public DbSet<MetricsRecordEntity> MetricsRecords => this.Set<MetricsRecordEntity>();

    /// <inheritdoc />
    public DbSet<MetricsStateEntity> MetricsState => this.Set<MetricsStateEntity>();
}
