// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities;

using BridgingIT.DevKit.Tests.Metrics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Verifies schedule and publication deadlines independently of provider clocks.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~MetricsHealthPolicyTests</code></example>
public sealed class MetricsHealthPolicyTests
{
    /// <summary>Fluent configuration wins over a section even across registration calls.</summary>
    /// <example><code>tests.Configure_ReusesSingletons(true);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Configure_ReusesSingletons(bool fluentFirst)
    {
        var section = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
            { ["Metrics:Health:StaleIntervalMultiplier"] = "3" }).Build().GetSection("Metrics:Health");
        var services = new ServiceCollection();
        services.AddMetricsStorage();
        var sut = services.AddMetrics((MetricsBuilderContext _) => { });
        sut.Options.StaleIntervalMultiplier.ShouldBe(2);
        if (fluentFirst) sut.StaleIntervalMultiplier(4);
        services.AddMetrics(o => o.WithHealth(section));
        sut.Options.StaleIntervalMultiplier.ShouldBe(fluentFirst ? 4 : 3);
        if (!fluentFirst) sut.StaleIntervalMultiplier(4);

        using var provider = services.BuildServiceProvider();
        provider.GetServices<MetricsHealthRegistry>().Single().Snapshot().StaleIntervalMultiplier.ShouldBe(4);
        provider.GetRequiredService<IMetricsHealthQueryService>().ShouldBeSameAs(provider.GetRequiredService<IMetricsStorageQueryService>());
    }

    /// <summary>Both configuration paths reject nonpositive deadlines.</summary>
    /// <example><code>tests.Configure_InvalidThresholdFails(0);</code></example>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Configure_InvalidThresholdFails(int multiplier)
    {
        var sut = new ServiceCollection().AddMetrics((MetricsBuilderContext _) => { });
        Should.Throw<ArgumentOutOfRangeException>(() => sut.StaleIntervalMultiplier(multiplier));
        Should.Throw<ArgumentOutOfRangeException>(() => sut.Options.ConfigureStaleIntervalMultiplier(multiplier));
    }

    /// <summary>Eligibility and successful observations have the same inclusive deadline.</summary>
    /// <example><code>tests.EvaluateGroup_UsesStrictThreshold(30);</code></example>
    [Theory]
    [InlineData(30)]
    [InlineData(300)]
    public void EvaluateGroup_UsesStrictThreshold(int seconds)
    {
        var clock = new MetricsTestTimeProvider();
        var then = clock.GetUtcNow();
        var interval = TimeSpan.FromSeconds(seconds);
        clock.Advance(interval * 2);
        MetricsHealthPolicy.EvaluateGroup(interval, 2, then, then, clock.GetUtcNow()).ShouldBe(MetricsHealthState.Healthy);
        MetricsHealthPolicy.EvaluateGroup(interval, 2, then, null, clock.GetUtcNow()).ShouldBe(MetricsHealthState.WarmingUp);
        clock.Advance(TimeSpan.FromTicks(1));
        MetricsHealthPolicy.EvaluateGroup(interval, 2, then, then, clock.GetUtcNow(), failed: true).ShouldBe(MetricsHealthState.Stale);
        MetricsHealthPolicy.EvaluateGroup(TimeSpan.MaxValue, int.MaxValue, then, then, clock.GetUtcNow()).ShouldBe(MetricsHealthState.Healthy);
    }

    /// <summary>The clock on a displayed reading includes each configured delivery allowance exactly once.</summary>
    /// <example><code>tests.DisplayedValue_AddsDeliveryBudget(10, 1);</code></example>
    [Theory]
    [InlineData(10, 1)]
    [InlineData(5, 1)]
    [InlineData(10, 6)]
    public void DisplayedValue_AddsDeliveryBudget(int flush, int cache)
    {
        var clock = new MetricsTestTimeProvider();
        var sample = clock.GetUtcNow();
        bool? Stale(DateTimeOffset? observation) => MetricsHealthPolicy.IsDisplayedValueStale(observation, clock.GetUtcNow(),
            TimeSpan.FromSeconds(1), 2, TimeSpan.FromSeconds(flush), TimeSpan.FromSeconds(cache));
        clock.Advance(TimeSpan.FromSeconds(2 + flush + cache));
        Stale(sample).ShouldBe(false);
        clock.Advance(TimeSpan.FromTicks(1));
        Stale(sample).ShouldBe(true);
        Stale(sample.AddSeconds(1)).ShouldBe(false);
        Stale(null).ShouldBeNull();
    }
}
