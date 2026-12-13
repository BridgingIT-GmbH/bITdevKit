// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.DomainModel;

using BridgingIT.DevKit.Shared.Domain;
using Microsoft.EntityFrameworkCore;

/// <summary>Verifies the audit contract against a real SQL Server instance.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~AuditStateSqlServerTests</code></example>
[Collection(nameof(DomainModelPersistenceCollection))]
public sealed class AuditStateSqlServerTests(DomainModelPersistenceFixture fixture) : AuditStatePersistenceContractTests
{
    /// <inheritdoc />
    protected override DbContextOptions<AuditContext> CreateOptions() => fixture.CreateOptions<AuditContext>(DomainModelProvider.SqlServer);
}

/// <summary>Verifies the audit contract against a real PostgreSQL instance.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~AuditStatePostgreSqlTests</code></example>
[Collection(nameof(DomainModelPersistenceCollection))]
public sealed class AuditStatePostgreSqlTests(DomainModelPersistenceFixture fixture) : AuditStatePersistenceContractTests
{
    /// <inheritdoc />
    protected override DbContextOptions<AuditContext> CreateOptions() => fixture.CreateOptions<AuditContext>(DomainModelProvider.PostgreSql);
}

/// <summary>Verifies the audit contract against isolated SQLite database files.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~AuditStateSqliteTests</code></example>
[Collection(nameof(DomainModelPersistenceCollection))]
public sealed class AuditStateSqliteTests(DomainModelPersistenceFixture fixture) : AuditStatePersistenceContractTests
{
    /// <inheritdoc />
    protected override DbContextOptions<AuditContext> CreateOptions() => fixture.CreateOptions<AuditContext>(DomainModelProvider.Sqlite);
}
