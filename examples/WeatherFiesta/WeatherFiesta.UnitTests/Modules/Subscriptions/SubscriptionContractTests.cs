// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Examples.WeatherFiesta.UnitTests.Subscriptions;

using BridgingIT.DevKit.Examples.WeatherFiesta.Contracts.Modules.Core;
using BridgingIT.DevKit.Examples.WeatherFiesta.Contracts.Modules.Subscriptions;

/// <summary>Verifies the public API consumed by weather operations.</summary>
/// <example><code>await tests.WeatherAccess_MapsPublicLimits(3, 4, false);</code></example>
public sealed class SubscriptionContractTests
{
    /// <summary>Checks finite and unlimited city limits on both sides of the boundary.</summary>
    /// <example><code>await tests.WeatherAccess_MapsPublicLimits(3, 3, false);</code></example>
    [Theory]
    [InlineData(3, 2, true)]
    [InlineData(3, 3, false)]
    [InlineData(3, 4, false)]
    [InlineData(-1, 999, true)]
    public async Task WeatherAccess_MapsPublicLimits(int maximum, int count, bool canAdd)
    {
        var contracts = Substitute.For<ISubscriptionContract>();
        var info = new SubscriptionInfo("Test", maximum, 16, false, true);
        using var source = new CancellationTokenSource();
        contracts.GetCurrentAsync(source.Token).Returns(Result<SubscriptionInfo>.Success(info));
        var sut = new WeatherAccessService(contracts);

        var result = await sut.GetCurrentAsync(source.Token);

        result.Value.ShouldBe(new WeatherLimits("Test", maximum, 16, false, true));
        Rule.Check(new SubscriptionCityLimitRule(result.Value, count)).IsSuccess.ShouldBe(canAdd);
    }

    /// <summary>Prevents an unavailable plan from granting access.</summary>
    /// <example><code>await tests.WeatherAccess_PreservesFailure("inactive");</code></example>
    [Theory]
    [InlineData("inactive")]
    [InlineData("missing")]
    [InlineData("unavailable")]
    public async Task WeatherAccess_PreservesFailure(string message)
    {
        var contracts = Substitute.For<ISubscriptionContract>();
        contracts.GetCurrentAsync().Returns(Result<SubscriptionInfo>.Failure(message));
        var sut = new WeatherAccessService(contracts);

        var result = await sut.GetCurrentAsync();

        result.IsFailure.ShouldBeTrue();
        result.Messages.ShouldContain(message);
    }

    /// <summary>Verifies that each module groups its layers and references only public contracts across modules.</summary>
    /// <example><code>tests.ModuleAssemblies_ReferenceOnlyContractsAcrossModules();</code></example>
    [Fact]
    public void ModuleAssemblies_ReferenceOnlyContractsAcrossModules()
    {
        var core = typeof(WeatherAccessService).Assembly;
        var subscriptions = typeof(SubscriptionContract).Assembly;
        var coreContracts = typeof(UserDeletedNotification).Assembly;
        var subscriptionContracts = typeof(ISubscriptionContract).Assembly;

        core.ShouldNotBeSameAs(subscriptions);
        typeof(City).Assembly.ShouldBeSameAs(core);
        typeof(CoreDbContext).Assembly.ShouldBeSameAs(core);
        typeof(UserSubscription).Assembly.ShouldBeSameAs(subscriptions);
        typeof(SubscriptionsDbContext).Assembly.ShouldBeSameAs(subscriptions);

        coreContracts.ShouldNotBeSameAs(subscriptionContracts);
        foreach (var module in new[] { core, subscriptions })
        {
            module.GetReferencedAssemblies()
                .Where(a => a.Name.Contains("WeatherFiesta"))
                .Select(a => a.Name)
                .ShouldBe([coreContracts.GetName().Name, subscriptionContracts.GetName().Name], ignoreOrder: true);
        }

        foreach (var contracts in new[] { coreContracts, subscriptionContracts })
        {
            contracts.GetReferencedAssemblies().ShouldNotContain(a => a.Name.Contains("WeatherFiesta"));
        }
    }
}
