// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.MetricsStorage;

using Microsoft.EntityFrameworkCore;

/// <summary>Qualifies the shared metrics protocol on a real SQLite file.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~SqliteMetricsStorageContractTests</code></example>
public sealed class SqliteMetricsStorageContractTests : EntityFrameworkMetricsStorageContractTestsBase
{
    private readonly string filename = Path.Combine(Path.GetTempPath(), "bdk-metrics-" + Guid.NewGuid().ToString("N") + ".db");

    /// <inheritdoc />
    protected override void ConfigureDatabase(DbContextOptionsBuilder options) => options.UseSqlite("Data Source=" + this.filename);
}
