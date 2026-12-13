// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.UnitTests.Storage.Usage;

using BridgingIT.DevKit.Application.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Verifies independent collection configuration and validation.</summary>
/// <example><code>var sut = new StorageUsageCollectionOptions();</code></example>
public class StorageUsageConfigurationTests
{
    /// <summary>Checks the interview defaults and validates their combination.</summary>
    /// <example><code>Defaults_AgreedValues_AreValid();</code></example>
    [Fact]
    public void Defaults_AgreedValues_AreValid()
    {
        var sut = new StorageUsageCollectionOptions();
        sut.Enabled.ShouldBeTrue();
        sut.Interval.ShouldBe(TimeSpan.FromSeconds(30));
        sut.StartupDelay.ShouldBe(TimeSpan.FromSeconds(30));
        sut.CollectionTimeout.ShouldBe(TimeSpan.FromSeconds(10));
        sut.HistoryRetention.ShouldBe(TimeSpan.FromHours(24));
        sut.MaxScopesPerFeature.ShouldBe(1000);
        sut.Validate().IsSuccess.ShouldBeTrue();
    }

    /// <summary>Checks that JSON configuration binds before explicit fluent overrides.</summary>
    /// <example><code>Registration_AppsettingsAndFluent_FluentWins();</code></example>
    [Fact]
    public void Registration_AppsettingsAndFluent_FluentWins()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["DocumentStorage:UsageCollection:Enabled"] = "false",
            ["DocumentStorage:UsageCollection:Interval"] = "00:07:00",
            ["BlobStorage:UsageCollection:StartupDelay"] = "00:00:42"
        }).Build();
        var services = new ServiceCollection();
        var sut = services.AddDocumentStorage(configuration: configuration)
            .WithUsageCollection(options => options.Enabled(true).Interval(TimeSpan.FromMinutes(9)));
        var blobs = services.AddBlobStorage(configuration: configuration);
        sut.Options.UsageCollection.Enabled.ShouldBeTrue();
        sut.Options.UsageCollection.Interval.ShouldBe(TimeSpan.FromMinutes(9));
        blobs.Options.UsageCollection.StartupDelay.ShouldBe(TimeSpan.FromSeconds(42));
        blobs.Options.UsageCollection.Interval.ShouldBe(TimeSpan.FromSeconds(30));
    }

    /// <summary>Rejects invalid collection budgets at configuration time.</summary>
    /// <example><code>Validate_InvalidLimits_ReturnsFailure(0);</code></example>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Validate_InvalidLimits_ReturnsFailure(int capacity)
    {
        var sut = new StorageUsageCollectionOptions { MaxScopesPerFeature = capacity };

        sut.Validate().IsFailure.ShouldBeTrue();
        Should.Throw<ArgumentException>(() => sut.Snapshot());
    }

    /// <summary>Rejects whole-table sampling and inconsistent timeout configuration.</summary>
    /// <example><code>Validate_UnsafeSamplingAndTimeouts_ReturnsFailure();</code></example>
    [Fact]
    public void Validate_UnsafeSamplingAndTimeouts_ReturnsFailure()
    {
        new StorageUsageCollectionOptions { MaxSamplePercent = 100 }.Validate().IsFailure.ShouldBeTrue();
        new StorageUsageCollectionOptions { LockTimeout = TimeSpan.FromSeconds(11) }.Validate().IsFailure.ShouldBeTrue();
        new StorageUsageCollectionOptions { MinimumScopeSampleCount = 5000 }.Validate().IsFailure.ShouldBeTrue();
        new StorageUsageCollectionOptions { Interval = TimeSpan.Zero }.Validate().IsFailure.ShouldBeTrue();
    }
}
