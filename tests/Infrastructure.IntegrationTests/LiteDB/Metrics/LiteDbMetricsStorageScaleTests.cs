// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.LiteDB.MetricsStorage;

using BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.MetricsStorage;
using BridgingIT.DevKit.Tests.Metrics;

/// <summary>Qualifies actual native metrics collections without keyed collection enumeration.</summary>
/// <example><code>BDK_METRICS_STORAGE_PROOF=1 BDK_METRICS_STORAGE_TARGET=litedb dotnet test --filter Category=MetricsStorageScale</code></example>
[Collection("MetricsStorageScale")]
public sealed class LiteDbMetricsStorageScaleTests
{
    /// <summary>Executes the five-million-record native profile.</summary>
    /// <example><code>await tests.StandardProfile();</code></example>
    [MetricsStorageScaleFact("litedb")]
    [Trait("Category", "MetricsStorageScale")]
    public async Task StandardProfile()
    {
        await using var host = await MetricsStorageScaleHost.CreateAsync("litedb");
        await MetricsStorageScaleFixture.RunAsync(host.Provider, host.Clock, "litedb", host.InspectAsync, seed: host.SeedAsync, fixtureIndexes: host.ConfigureFixtureIndexesAsync);
    }

    /// <summary>Checks weekly and zoomed incident reads before and after unrelated fixture inserts.</summary>
    /// <example><code>await tests.IncidentWeekScale();</code></example>
    [MetricsStorageScaleFact("litedb")]
    [Trait("Category", "MetricsStorageScale")]
    public async Task IncidentWeekScale()
    {
        await using var host = await MetricsStorageScaleHost.CreateAsync("litedb");
        await MetricsStorageScaleFixture.SeedInvestigationAsync(host.Provider, host.Clock, "litedb", seed: host.SeedAsync, fixtureIndexes: host.ConfigureFixtureIndexesAsync);
    }

    /// <summary>Checks native byte bounds for wide observations.</summary>
    /// <example><code>await tests.WideProfile();</code></example>
    [MetricsStorageScaleFact("litedb")]
    [Trait("Category", "MetricsStorageScale")]
    public async Task WideProfile()
    {
        await using var host = await MetricsStorageScaleHost.CreateAsync("litedb");
        await MetricsStorageScaleFixture.RunAsync(host.Provider, host.Clock, "litedb", host.InspectAsync, true, seed: host.SeedAsync, fixtureIndexes: host.ConfigureFixtureIndexesAsync);
    }
}
