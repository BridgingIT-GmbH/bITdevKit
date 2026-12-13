// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.MetricsStorage;

using BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.Jobs;
using Microsoft.EntityFrameworkCore;

/// <summary>Runs the metrics protocol on an isolated SqlServer catalog.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~SqlServerMetricsStorageContractTests</code></example>
[Collection(nameof(JobsTestEnvironmentCollection))]
public sealed class SqlServerMetricsStorageContractTests(JobsTestEnvironmentFixture fixture) : EntityFrameworkMetricsStorageContractTestsBase
{
    private readonly string database = "metrics_" + Guid.NewGuid().ToString("N");

    /// <inheritdoc />
    protected override void ConfigureDatabase(DbContextOptionsBuilder options)
    {
        var connection = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(fixture.SqlConnectionString) { InitialCatalog = this.database };
        options.UseSqlServer(connection.ConnectionString, sql => sql.EnableRetryOnFailure());
    }
}
