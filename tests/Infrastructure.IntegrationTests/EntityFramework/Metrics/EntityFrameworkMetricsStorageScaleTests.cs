// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.MetricsStorage;

using BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.Jobs;
using BridgingIT.DevKit.Tests.Metrics;

/// <summary>Qualifies actual SqlServer metrics tables at increasing retained record counts.</summary>
/// <example><code>BDK_METRICS_STORAGE_PROOF=1 BDK_METRICS_STORAGE_TARGET=sqlserver dotnet test --filter Category=MetricsStorageScale</code></example>
[Collection("JobsTestEnvironmentCollection")]
public sealed class SqlServerMetricsStorageScaleTests(JobsTestEnvironmentFixture fixture)
{
    /// <summary>Verifies the actual bulk write exposes seek plans before the opt-in large qualification runs.</summary>
    /// <example><code>await tests.BulkBatch_UsesPrimaryKeyLookups();</code></example>
    [Fact]
    public async Task BulkBatch_UsesPrimaryKeyLookups()
    {
        await using var host = await MetricsStorageScaleHost.CreateAsync("sqlserver", fixture.SqlConnectionString);
        var state = (await host.Provider.OpenAsync(new(Guid.NewGuid()))).Value;
        await host.ConfigureFixtureIndexesAsync(false, CancellationToken.None);
        foreach (var chunk in Enumerable.Range(1, 2048).Chunk(512))
        {
            var seed = chunk.Select(index => MetricsStorageProviderContractTestsBase.Record(state, host.Clock,
                MetricsStorageIdentity.Hash("bulk-seed", index.ToString(System.Globalization.CultureInfo.InvariantCulture)), index)).ToArray();
            await host.SeedAsync(seed, CancellationToken.None);
        }

        var checkpoints = Enumerable.Range(1, 64).Select(index => MetricsStorageProviderContractTestsBase.Record(state, host.Clock,
            MetricsStorageIdentity.Hash("bulk-checkpoint", index.ToString(System.Globalization.CultureInfo.InvariantCulture)), index, MetricsStorageRecordKind.Checkpoint)).ToArray();
        await host.SeedAsync(checkpoints, CancellationToken.None);
        await host.ConfigureFixtureIndexesAsync(true, CancellationToken.None);
        var rows = Enumerable.Range(1, 64).Select(index => MetricsStorageProviderContractTestsBase.Record(state, host.Clock,
            MetricsStorageIdentity.Hash("bulk-plan", index.ToString(System.Globalization.CultureInfo.InvariantCulture)), index))
            .Concat(checkpoints.Select(record => record with { CaptureSequence = record.CaptureSequence + 100 })).ToArray();
        var result = await host.Provider.WriteBatchAsync(new(state.WriterRunId, state.Generation, rows, state.Token));
        result.IsSuccess.ShouldBeTrue(); result.Value.Accepted.ShouldBe(128);
        await host.InspectBulkWritePlansAsync();
    }

    /// <summary>Executes the opt-in standard profile and records native plans.</summary>
    /// <example><code>await tests.StandardProfile();</code></example>
    [MetricsStorageScaleFact("sqlserver")]
    [Trait("Category", "MetricsStorageScale")]
    public async Task StandardProfile()
    {
        await LimitFixtureServerMemoryAsync(fixture.SqlConnectionString);
        await using var host = await MetricsStorageScaleHost.CreateAsync("sqlserver", fixture.SqlConnectionString);
        await MetricsStorageScaleFixture.RunAsync(host.Provider, host.Clock, "sqlserver", host.InspectAsync, false, seed: host.SeedAsync, fixtureIndexes: host.ConfigureFixtureIndexesAsync);
    }

    /// <summary>Checks weekly and zoomed incident reads before and after unrelated fixture inserts.</summary>
    /// <example><code>await tests.IncidentWeekScale();</code></example>
    [MetricsStorageScaleFact("sqlserver")]
    [Trait("Category", "MetricsStorageScale")]
    public async Task IncidentWeekScale()
    {
        await LimitFixtureServerMemoryAsync(fixture.SqlConnectionString);
        await using var host = await MetricsStorageScaleHost.CreateAsync("sqlserver", fixture.SqlConnectionString);
        await MetricsStorageScaleFixture.SeedInvestigationAsync(host.Provider, host.Clock, "sqlserver", seed: host.SeedAsync, fixtureIndexes: host.ConfigureFixtureIndexesAsync);
    }

    /// <summary>Executes the opt-in wide profile and records native plans.</summary>
    /// <example><code>await tests.WideProfile();</code></example>
    [MetricsStorageScaleFact("sqlserver")]
    [Trait("Category", "MetricsStorageScale")]
    public async Task WideProfile()
    {
        await LimitFixtureServerMemoryAsync(fixture.SqlConnectionString);
        await using var host = await MetricsStorageScaleHost.CreateAsync("sqlserver", fixture.SqlConnectionString);
        await MetricsStorageScaleFixture.RunAsync(host.Provider, host.Clock, "sqlserver", host.InspectAsync, true, seed: host.SeedAsync, fixtureIndexes: host.ConfigureFixtureIndexesAsync);
    }

    private static async Task LimitFixtureServerMemoryAsync(string connectionString)
    {
        // This connection belongs to the collection's disposable SQL Server container.
        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "EXEC sys.sp_configure 'show advanced options', 1; RECONFIGURE; EXEC sys.sp_configure 'max server memory (MB)', 2048; RECONFIGURE;";
        await command.ExecuteNonQueryAsync();
    }

}

/// <summary>Qualifies actual Postgres metrics tables at increasing retained record counts.</summary>
/// <example><code>BDK_METRICS_STORAGE_PROOF=1 BDK_METRICS_STORAGE_TARGET=postgres dotnet test --filter Category=MetricsStorageScale</code></example>
[Collection("JobsTestEnvironmentCollection")]
public sealed class PostgresMetricsStorageScaleTests(JobsTestEnvironmentFixture fixture)
{
    /// <summary>Executes the opt-in standard profile and records native plans.</summary>
    /// <example><code>await tests.StandardProfile();</code></example>
    [MetricsStorageScaleFact("postgres")]
    [Trait("Category", "MetricsStorageScale")]
    public async Task StandardProfile()
    {
        await using var host = await MetricsStorageScaleHost.CreateAsync("postgres", fixture.PostgresConnectionString);
        await MetricsStorageScaleFixture.RunAsync(host.Provider, host.Clock, "postgres", host.InspectAsync, false, seed: host.SeedAsync, fixtureIndexes: host.ConfigureFixtureIndexesAsync);
    }

    /// <summary>Checks weekly and zoomed incident reads before and after unrelated fixture inserts.</summary>
    /// <example><code>await tests.IncidentWeekScale();</code></example>
    [MetricsStorageScaleFact("postgres")]
    [Trait("Category", "MetricsStorageScale")]
    public async Task IncidentWeekScale()
    {
        await using var host = await MetricsStorageScaleHost.CreateAsync("postgres", fixture.PostgresConnectionString);
        await MetricsStorageScaleFixture.SeedInvestigationAsync(host.Provider, host.Clock, "postgres", seed: host.SeedAsync, fixtureIndexes: host.ConfigureFixtureIndexesAsync);
    }

    /// <summary>Executes the opt-in wide profile and records native plans.</summary>
    /// <example><code>await tests.WideProfile();</code></example>
    [MetricsStorageScaleFact("postgres")]
    [Trait("Category", "MetricsStorageScale")]
    public async Task WideProfile()
    {
        await using var host = await MetricsStorageScaleHost.CreateAsync("postgres", fixture.PostgresConnectionString);
        await MetricsStorageScaleFixture.RunAsync(host.Provider, host.Clock, "postgres", host.InspectAsync, true, seed: host.SeedAsync, fixtureIndexes: host.ConfigureFixtureIndexesAsync);
    }

}

/// <summary>Qualifies actual Sqlite metrics tables at increasing retained record counts.</summary>
/// <example><code>BDK_METRICS_STORAGE_PROOF=1 BDK_METRICS_STORAGE_TARGET=sqlite dotnet test --filter Category=MetricsStorageScale</code></example>
[Collection("MetricsStorageScale")]
public sealed class SqliteMetricsStorageScaleTests
{
    /// <summary>Executes the opt-in standard profile and records native plans.</summary>
    /// <example><code>await tests.StandardProfile();</code></example>
    [MetricsStorageScaleFact("sqlite")]
    [Trait("Category", "MetricsStorageScale")]
    public async Task StandardProfile()
    {
        await using var host = await MetricsStorageScaleHost.CreateAsync("sqlite");
        await MetricsStorageScaleFixture.RunAsync(host.Provider, host.Clock, "sqlite", host.InspectAsync, false, seed: host.SeedAsync, fixtureIndexes: host.ConfigureFixtureIndexesAsync);
    }

    /// <summary>Checks weekly and zoomed incident reads before and after unrelated fixture inserts.</summary>
    /// <example><code>await tests.IncidentWeekScale();</code></example>
    [MetricsStorageScaleFact("sqlite")]
    [Trait("Category", "MetricsStorageScale")]
    public async Task IncidentWeekScale()
    {
        await using var host = await MetricsStorageScaleHost.CreateAsync("sqlite");
        await MetricsStorageScaleFixture.SeedInvestigationAsync(host.Provider, host.Clock, "sqlite", seed: host.SeedAsync, fixtureIndexes: host.ConfigureFixtureIndexesAsync);
    }

    /// <summary>Executes the opt-in wide profile and records native plans.</summary>
    /// <example><code>await tests.WideProfile();</code></example>
    [MetricsStorageScaleFact("sqlite")]
    [Trait("Category", "MetricsStorageScale")]
    public async Task WideProfile()
    {
        await using var host = await MetricsStorageScaleHost.CreateAsync("sqlite");
        await MetricsStorageScaleFixture.RunAsync(host.Provider, host.Clock, "sqlite", host.InspectAsync, true, seed: host.SeedAsync, fixtureIndexes: host.ConfigureFixtureIndexesAsync);
    }

}
