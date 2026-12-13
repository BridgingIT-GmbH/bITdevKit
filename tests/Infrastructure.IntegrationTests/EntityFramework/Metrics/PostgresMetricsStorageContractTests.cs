// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.MetricsStorage;

using BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.Jobs;
using Microsoft.EntityFrameworkCore;

/// <summary>Runs the metrics protocol on an isolated Postgres catalog.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~PostgresMetricsStorageContractTests</code></example>
[Collection(nameof(JobsTestEnvironmentCollection))]
public sealed class PostgresMetricsStorageContractTests(JobsTestEnvironmentFixture fixture) : EntityFrameworkMetricsStorageContractTestsBase
{
    private readonly string database = "metrics_" + Guid.NewGuid().ToString("N");

    /// <inheritdoc />
    protected override void ConfigureDatabase(DbContextOptionsBuilder options)
    {
        var connection = new Npgsql.NpgsqlConnectionStringBuilder(fixture.PostgresConnectionString) { Database = this.database };
        options.UseNpgsql(connection.ConnectionString);
    }
}
