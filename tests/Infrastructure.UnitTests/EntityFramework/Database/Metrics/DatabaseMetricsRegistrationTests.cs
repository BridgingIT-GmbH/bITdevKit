// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.UnitTests.EntityFramework.Database.Metrics;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Infrastructure.EntityFramework;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Validates EF builder composition without a live monitored database.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~DatabaseMetricsRegistrationTests</code></example>
public sealed class DatabaseMetricsRegistrationTests
{
    /// <summary>Exercises startup switches independently of module order, effective credentials and global settings.</summary>
    /// <example><code>await tests.Modules_DeduplicatePhysicalStores(true);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Modules_DeduplicatePhysicalStores(bool metricsFirst)
    {
        var services = new ServiceCollection();
        if (metricsFirst) services.AddMetrics(m => m.Enabled(false));
        var section = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["Enabled"] = "false",
            ["CpuCapacityCores"] = "2.5",
            ["SizeInterval"] = "00:08:00",
            ["CollectionInterval"] = "00:01:00",
            ["CollectionTimeout"] = "00:00:07"
        }).Build();

        var sut = services.AddSqlServerDbContext<First>("Server=sql;Database=inventory;User Id=one;Password=dummy");
        sut.WithHealthCheck().WithDatabaseMetrics(section).WithInstanceMetrics(m => m.Enabled(false)).ShouldBeSameAs(sut);
        services.Any(s => s.ServiceType == typeof(DatabaseMetricsCollectionService)).ShouldBeFalse();
        sut.WithDatabaseMetrics(section, m => m.Enabled().CollectionTimeout(TimeSpan.FromSeconds(4)))
            .WithDbContextFactory().ShouldBeSameAs(sut);
        services.AddSqlServerDbContext<Second>("Data Source=sql;Initial Catalog=inventory;User ID=two;Password=other")
            .WithDatabaseMetrics().WithInstanceMetrics(m => m.CpuCapacityCores(1.5));
        services.AddSqlServerDbContext<Third>("Server=sql;Database=orders")
            .WithDatabaseMetrics().WithInstanceMetrics(section, m => m.Enabled());
        services.AddSqlServerDbContext<Fourth>("Server=another;Database=orders")
            .WithInstanceMetrics(section, m => m.Enabled()).WithDatabaseMetrics().WithHealthCheck();
        if (!metricsFirst) services.AddMetrics(m => m.Enabled(false));

        await using var host = services.BuildServiceProvider();
        var targets = host.GetRequiredService<DatabaseMetricsRegistry>().Targets;
        targets.Count(t => t.Descriptor.Scope == "database").ShouldBe(3);
        targets.Count(t => t.Descriptor.Scope == "instance").ShouldBe(2);
        targets[0].Timeout.ShouldBe(TimeSpan.FromSeconds(4));
        targets[0].Descriptor.CollectionInterval.ShouldBe(TimeSpan.FromMinutes(1));
        targets[0].Descriptor.SizeInterval.ShouldBe(TimeSpan.FromMinutes(8));
        targets[0].Descriptor.ParentId.ShouldBe(targets[1].Descriptor.ResourceId);
        targets[1].Descriptor.CollectionInterval.ShouldBe(TimeSpan.FromSeconds(30));
        targets[1].Timeout.ShouldBe(TimeSpan.FromSeconds(3));
        targets[0].CpuCapacityCores.ShouldBeNull();
        targets[1].CpuCapacityCores.ShouldBe(1.5);
        targets.Last(t => t.Descriptor.Scope == "instance").CpuCapacityCores.ShouldBe(2.5);
        host.GetRequiredService<IMetricsControl>().IsCollectionEnabled.ShouldBeFalse();
        host.GetRequiredService<DatabaseMetricsCollectionCoordinator>().ShouldNotBeNull();
        services.Count(s => s.ServiceType == typeof(DatabaseMetricsCollectionService)).ShouldBe(1);
        host.GetServices<MetricsStorageSourceRegistration>().Count(s => s.SourceKey == DatabaseMetricCatalog.SourceKey).ShouldBe(1);
    }

    /// <summary>PostgreSQL search paths share a database and SQLite files share a host.</summary>
    /// <example><code>await tests.ProviderBuilders_ShareWithoutFactories();</code></example>
    [Fact]
    public async Task ProviderBuilders_ShareWithoutFactories()
    {
        var services = new ServiceCollection();
        var sut = services.AddPostgresDbContext<First>("Host=server;Database=inventory;Search Path=catalog");
        sut.WithDatabaseMetrics().WithInstanceMetrics().WithHealthCheck().ShouldBeSameAs(sut);
        services.AddPostgresDbContext<Second>("Host=server;Database=inventory;Search Path=sales").WithDatabaseMetrics();
        services.AddSqliteDbContext<Third>("Data Source=./inventory.db").WithInstanceMetrics().WithDatabaseMetrics();
        services.AddSqliteDbContext<Fourth>("Data Source=inventory.db").WithDatabaseMetrics().WithHealthCheck();

        await using var host = services.BuildServiceProvider();
        var targets = host.GetRequiredService<DatabaseMetricsRegistry>().Targets;
        targets.Count.ShouldBe(3);
        targets.Count(t => t.Descriptor.Provider == "sqlite").ShouldBe(1);
        host.GetServices<IDatabaseMetricsCapabilities>().Single().Unavailable.Single().Reason.ShouldBe("unsupported");
        host.GetRequiredService<DatabaseMetricsCollectionCoordinator>().ShouldNotBeNull();
    }

    /// <summary>An instance-only opt-in is independent and an unsupported SQLite instance registers no worker.</summary>
    /// <example><code>await tests.InstanceOnly_RequiresNoDatabaseOptIn();</code></example>
    [Fact]
    public async Task InstanceOnly_RequiresNoDatabaseOptIn()
    {
        var services = new ServiceCollection();
        services.AddSqliteDbContext<First>("Data Source=:memory:").WithInstanceMetrics();
        services.AddSqlServerDbContext<Second>("Server=sql;Database=unmonitored");
        services.Any(d => d.ServiceType == typeof(DatabaseMetricsCollectionService)).ShouldBeFalse();
        services.AddPostgresDbContext<Third>("Host=server;Database=catalog").WithInstanceMetrics();
        await using var host = services.BuildServiceProvider();
        var sut = host.GetRequiredService<DatabaseMetricsRegistry>().Targets.Single();
        sut.Descriptor.Scope.ShouldBe("instance");
        sut.Descriptor.ParentId.ShouldBeEmpty();
    }

    private sealed class First(DbContextOptions<First> options) : DbContext(options);

    private sealed class Second(DbContextOptions<Second> options) : DbContext(options);

    private sealed class Third(DbContextOptions<Third> options) : DbContext(options);

    private sealed class Fourth(DbContextOptions<Fourth> options) : DbContext(options);
}
