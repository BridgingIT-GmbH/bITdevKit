// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.DomainModel;

/// <summary>Identifies the relational providers qualifying the complete documented aggregate model.</summary>
/// <example><code>var provider = DomainModelProvider.PostgreSql;</code></example>
public enum DomainModelProvider
{
    /// <summary>Uses Microsoft SQL Server in a Testcontainer.</summary>
    SqlServer,

    /// <summary>Uses PostgreSQL in a Testcontainer.</summary>
    PostgreSql,

    /// <summary>Uses a real SQLite database in an isolated temporary file.</summary>
    Sqlite
}
