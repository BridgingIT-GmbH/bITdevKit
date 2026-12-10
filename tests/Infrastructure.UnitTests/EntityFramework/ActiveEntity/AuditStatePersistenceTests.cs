// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.UnitTests.EntityFramework.ActiveEntity;

using BridgingIT.DevKit.Shared.Domain;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

/// <summary>Runs the audit persistence contract with an isolated in-memory SQLite connection per unit test.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~AuditStatePersistenceTests</code></example>
public sealed class AuditStatePersistenceTests : AuditStatePersistenceContractTests, IAsyncLifetime
{
    private readonly SqliteConnection connection = new("Data Source=:memory:");

    /// <inheritdoc />
    public Task InitializeAsync() => this.connection.OpenAsync();

    /// <inheritdoc />
    public Task DisposeAsync() => this.connection.DisposeAsync().AsTask();

    /// <inheritdoc />
    protected override DbContextOptions<AuditContext> CreateOptions() =>
        new DbContextOptionsBuilder<AuditContext>().UseSqlite(this.connection).Options;
}
