// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.MetricsStorage;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Infrastructure.EntityFramework.Metrics;
using BridgingIT.DevKit.Infrastructure.LiteDb;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Verifies provider selection inside the shared metrics registration callback.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~MetricsRegistrationTests</code></example>
public sealed class MetricsRegistrationTests
{
    /// <summary>Uses the host context and retains configured storage values across repeated metrics registration.</summary>
    /// <example><code>tests.AddMetrics_WithEntityFramework_SelectsOneProvider();</code></example>
    [Fact]
    public void AddMetrics_WithEntityFramework_SelectsOneProvider()
    {
        var services = new ServiceCollection();
        services.AddDbContext<MetricsRegistrationDbContext>(options => options.UseSqlite("Data Source=:memory:"));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["FlushInterval"] = "00:00:17" }).Build();

        var sut = services.AddMetrics(o => o.Enabled().AddEndpoints().WithStorage(config).WithEntityFramework<MetricsRegistrationDbContext>());
        services.AddMetrics(o => o.WithEntityFramework<MetricsRegistrationDbContext>());

        using var host = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        sut.Options.Enabled.ShouldBeTrue();
        host.GetRequiredService<IMetricsStorageProvider>().ShouldBeOfType<EntityFrameworkMetricsStorageProvider<MetricsRegistrationDbContext>>();
        host.GetRequiredService<MetricsStorageOptions>().FlushInterval.ShouldBe(TimeSpan.FromSeconds(17));
        services.Count(d => d.ServiceType == typeof(IMetricsStorageProvider)).ShouldBe(1);
    }

    /// <summary>Selects a native provider without opening its database during registration.</summary>
    /// <example><code>tests.AddMetrics_WithLiteDb_SelectsLazyProvider();</code></example>
    [Fact]
    public void AddMetrics_WithLiteDb_SelectsLazyProvider()
    {
        var path = Path.Combine(Path.GetTempPath(), $"metrics_registration_{Guid.NewGuid():N}.db");
        var services = new ServiceCollection();
        services.AddLiteDbDatabase(options => options.ConnectionString = path);

        var sut = services.AddMetrics(o => o.Enabled(false).WithLiteDb());

        using var host = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        sut.Options.Enabled.ShouldBeFalse();
        host.GetRequiredService<IMetricsStorageProvider>().ShouldBeOfType<LiteDbMetricsStorageProvider>();
        File.Exists(path).ShouldBeFalse();
    }

    /// <summary>Provides the two annotated sets required by the EF metrics provider.</summary>
    /// <example><code>services.AddDbContext&lt;MetricsRegistrationDbContext&gt;(options => options.UseSqlite(connectionString));</code></example>
    public sealed class MetricsRegistrationDbContext(DbContextOptions<MetricsRegistrationDbContext> options) : DbContext(options), IMetricsDbContext
    {
        /// <summary>Gets metrics records and checkpoints.</summary>
        /// <example><code>var records = context.MetricsRecords;</code></example>
        public DbSet<MetricsRecordEntity> MetricsRecords => this.Set<MetricsRecordEntity>();

        /// <summary>Gets the singleton metrics control state.</summary>
        /// <example><code>var state = context.MetricsState;</code></example>
        public DbSet<MetricsStateEntity> MetricsState => this.Set<MetricsStateEntity>();
    }
}
