// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.UnitTests.EntityFramework.Database.Metrics;

using System.Text.Json;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Infrastructure.EntityFramework;
using Microsoft.Extensions.Logging;

/// <summary>Checks database resource naming, identity and configuration limits.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~DatabaseMetricsContractTests</code></example>
public sealed class DatabaseMetricsContractTests
{
    /// <summary>Checks the export schema for each scope.</summary>
    /// <example><code>tests.Definitions_KeepFixedScopeAndUnits("sqlite", "database", 3);</code></example>
    [Theory]
    [InlineData("sqlite", "database", 3)]
    [InlineData("sqlite", "instance", 0)]
    [InlineData("sqlserver", "database", 12)]
    [InlineData("sqlserver", "instance", 3)]
    [InlineData("postgres", "database", 5)]
    [InlineData("postgres", "instance", 6)]
    public void Definitions_KeepFixedScopeAndUnits(string provider, string scope, int count)
    {
        var sut = DatabaseMetricCatalog.GetDefinitions(provider, scope);
        sut.Select(field => field.Name).Distinct().Count().ShouldBe(count);
        foreach (var field in sut)
        {
            field.InstrumentName.ShouldMatch("^bdk_database_[a-z0-9_]+$");
            field.InstrumentName.ShouldBe((scope == "instance" ? "bdk_database_instance_" : "bdk_database_") + field.Name);
            DatabaseMetricCatalog.IsInstrument(field.InstrumentName).ShouldBeTrue();
            field.Unit.ShouldBe(field.Name switch
            {
                "cpu_cores" => "{core}",
                "cpu_utilization_percent" => "%",
                "blocks_read_per_second" or "buffer_hits_per_second" => "{block}/s",
                "read_operations_per_second" or "write_operations_per_second" => "{operation}/s",
                "read_bytes_per_second" or "write_bytes_per_second" => "By/s",
                _ when field.IsSize => "By",
                _ => "ms"
            });
        }
    }

    /// <summary>Invalid intervals and unsafe public names cannot become worker settings.</summary>
    /// <example><code>tests.Validate_RejectsInvalidSettings();</code></example>
    [Fact]
    public void Validate_RejectsInvalidSettings()
    {
        var sut = new DatabaseMetricsOptions();
        foreach (var input in new[] { TimeSpan.Zero, TimeSpan.FromSeconds(-1), TimeSpan.MaxValue })
        {
            Should.Throw<ArgumentException>(() => (sut with { CollectionInterval = input }).Validate());
            Should.Throw<ArgumentException>(() => (sut with { SizeInterval = input }).Validate());
            Should.Throw<ArgumentException>(() => (sut with { CollectionTimeout = input }).Validate());
        }

        Should.Throw<ArgumentException>(() => (sut with { DisplayName = "/var/private/path" }).Validate());
        Should.Throw<ArgumentException>(() => (sut with { DisplayName = new string('a', 65) }).Validate());
        Should.Throw<ArgumentException>(() => (sut with { DatabaseIdentity = " " }).Validate());
        Should.Throw<ArgumentException>(() => (sut with { InstanceIdentity = new string('b', 129) }).Validate());
        foreach (var capacity in new[] { 0, -1, double.NaN, double.PositiveInfinity })
        {
            Should.Throw<ArgumentOutOfRangeException>(() => (sut with { CpuCapacityCores = capacity }).Validate());
        }
    }

    /// <summary>Providers, host names and labels cannot leak into opaque keys or bind unrelated resources.</summary>
    /// <example><code>tests.Resolve_SeparatesHostsAndSupportsAliases();</code></example>
    [Fact]
    public void Resolve_SeparatesHostsAndSupportsAliases()
    {
        var settings = new DatabaseMetricsOptions();
        const string Path = "/data/private-tenant.db";
        var first = DatabaseMetricsIdentity.Resolve("sqlite", "database", ("hostname-one", Path), settings);
        var second = DatabaseMetricsIdentity.Resolve("sqlite", "database", ("hostname-two", Path), settings);
        first.ResourceId.ShouldNotBe(second.ResourceId);
        first.ParentId.ShouldNotBe(second.ParentId);
        var sut = DatabaseMetricsIdentity.Resolve("sqlite", "database", ("hostname-two", "alias"),
            settings with { InstanceIdentity = "hostname-one", DatabaseIdentity = Path });
        sut.ShouldBe(first);
        JsonSerializer.Serialize(sut).ShouldNotContain("private-tenant");
        JsonSerializer.Serialize(sut).ShouldNotContain("hostname");
        DatabaseMetricsIdentity.Resolve("postgres", "database", ("hostname-one", null), settings).ShouldBeNull();
    }

    /// <summary>Conflicting modules keep the first connection and report one redacted warning per affected key.</summary>
    /// <example><code>tests.Register_ResolvesSettingsPerPhysicalResource();</code></example>
    [Fact]
    public void Register_ResolvesSettingsPerPhysicalResource()
    {
        var logger = Substitute.For<ILogger<DatabaseMetricsRegistry>>();
        var descriptor = DatabaseMetricsIdentity.Resolve("sqlserver", "database", ("endpoint-sensitive", "catalog-sensitive"), new());
        var first = new DatabaseMetricsTarget(descriptor, TimeSpan.FromSeconds(3), () => throw new InvalidOperationException());
        var other = first with { Timeout = TimeSpan.FromSeconds(8) };
        var sut = new DatabaseMetricsRegistry([first, first, other, other], logger);
        sut.Targets.Single().ShouldBeSameAs(first);
        var warning = logger.ReceivedCalls().Single(c => c.GetMethodInfo().Name == "Log").GetArguments();
        warning[0].ShouldBe(LogLevel.Warning);
        warning[2].ToString().ShouldNotContain("sensitive");
        warning[2].ToString().ShouldContain(descriptor.ResourceId);
    }
}
