// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Repositories;
using BridgingIT.DevKit.Infrastructure.EntityFramework;
using BridgingIT.DevKit.Infrastructure.EntityFramework.Repositories;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>Qualifies SQL Server settings and its native bulk writer.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~SqlServerEntityBulkInsertProviderTests</code></example>
[IntegrationTest("Infrastructure")]
[Collection(nameof(ActiveEntityTestEnvironmentCollection))]
public class SqlServerEntityBulkInsertProviderTests(
    ITestOutputHelper output,
    TestEnvironmentFixture fixture
)
{
    private readonly TestEnvironmentFixture fixture = fixture.WithOutput(output);

    [Fact]
    public async Task InsertAsync_FlatEntities_InsertsRowsWithProviderSpecificOptions()
    {
        // Arrange
        await using var verificationContext = this.fixture.EnsureSqlServerDbContext(output, true);
        using var serviceProvider = this.CreateServiceProvider<BulkInsertPersonStub, StubDbContext>(
            new SqlServerEntityBulkInsertOptions
            {
                SqlBulkCopyOptions = SqlBulkCopyOptions.TableLock,
            },
            verificationContext.Database.GetConnectionString()
        );
        using var scope = serviceProvider.CreateScope();
        var sut = scope.ServiceProvider.GetRequiredService<
            IEntityBulkInserter<BulkInsertPersonStub>
        >();
        var marker = $"Bulk {DateTime.UtcNow.Ticks}";
        var entities = Enumerable
            .Range(1, 5)
            .Select(i => new BulkInsertPersonStub
            {
                FirstName = $"Bulk-{i}",
                LastName = marker,
                Age = 20 + i,
            })
            .ToList();

        // Act
        var result = await sut.InsertAsync(entities);

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldBe(entities.Count);
        entities.ShouldAllBe(e => e.Id != Guid.Empty);

        var stored = await verificationContext
            .BulkInsertPersons.Where(e => e.LastName == marker)
            .OrderBy(e => e.FirstName)
            .ToListAsync();

        stored.Count.ShouldBe(entities.Count);
        stored.Select(e => e.Age).ShouldBe([21, 22, 23, 24, 25]);
    }

    [Fact]
    public async Task InsertAsync_OwnedTransactionProviderFailure_RollsBackProviderWrite()
    {
        // Arrange
        await using var verificationContext = this.fixture.EnsureSqlServerDbContext(output, true);
        await verificationContext.Database.ExecuteSqlRawAsync(
            """
            IF OBJECT_ID(N'[dbo].[BulkInsertTransactionProbe]', N'U') IS NULL
            BEGIN
                CREATE TABLE [dbo].[BulkInsertTransactionProbe]
                (
                    [Marker] nvarchar(128) NOT NULL PRIMARY KEY
                );
            END
            """
        );
        var marker = $"rollback-{Guid.NewGuid():N}";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSqlServerDbContext<StubDbContext>(
            verificationContext.Database.GetConnectionString()
        );
        services.RemoveAll<IEntityBulkInsertProvider>();
        services.AddSingleton<IEntityBulkInsertProvider>(
            new WriteThenThrowBulkInsertProvider(marker)
        );
        services.AddEntityFrameworkBulkInserter<BulkInsertPersonStub, StubDbContext>();
        using var serviceProvider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true }
        );
        using var scope = serviceProvider.CreateScope();
        var sut = scope.ServiceProvider.GetRequiredService<
            IEntityBulkInserter<BulkInsertPersonStub>
        >();

        // Act
        var result = await sut.InsertAsync([
            new BulkInsertPersonStub
            {
                FirstName = "Provider",
                LastName = "Failure",
                Age = 42,
            },
        ]);

        // Assert
        result.IsFailure.ShouldBeTrue();
        result.Errors.ShouldContain(error => error is EntityBulkInsertProviderError);
        var probeCount = await verificationContext
            .Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS [Value] FROM [dbo].[BulkInsertTransactionProbe] WHERE [Marker] = {0}",
                marker
            )
            .SingleAsync();
        probeCount.ShouldBe(0);
    }

    [Fact]
    public async Task InsertAsync_SqlServerProviderWithoutActiveTransaction_ThrowsBeforeWrite()
    {
        // Arrange
        await using var context = this.fixture.EnsureSqlServerDbContext(output, true);
        var entity = new BulkInsertPersonStub
        {
            FirstName = "Missing",
            LastName = "Transaction",
            Age = 42,
        };
        var batch = new EntityBulkInsertMappingBuilder<BulkInsertPersonStub>().Build(
            context,
            [entity],
            new EntityBulkInsertOptions()
        );
        var sut = new SqlServerEntityBulkInsertProvider(NullLoggerFactory.Instance);
        await context.Database.OpenConnectionAsync();

        // Act
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.InsertAsync(context, batch)
        );

        // Assert
        exception.Message.ShouldContain("active Microsoft.Data.SqlClient.SqlTransaction");
    }

    [Fact]
    public async Task InsertAsync_KeepGeneratedIdentityValues_PreservesIdentityValue()
    {
        // Arrange
        await using var setupContext = this.fixture.EnsureSqlServerDbContext(output, true);
        await setupContext.Database.ExecuteSqlRawAsync(
            """
            IF OBJECT_ID(N'[dbo].[BulkInsertIdentityPersons]', N'U') IS NULL
            BEGIN
                CREATE TABLE [dbo].[BulkInsertIdentityPersons]
                (
                    [Id] int IDENTITY(1, 1) NOT NULL PRIMARY KEY,
                    [Name] nvarchar(128) NOT NULL
                );
            END
            """
        );
        await setupContext.Database.ExecuteSqlRawAsync(
            "DELETE FROM [dbo].[BulkInsertIdentityPersons] WHERE [Id] = {0}",
            10_001
        );
        using var serviceProvider = this.CreateServiceProvider<
            IdentityBulkInsertPerson,
            IdentityBulkInsertDbContext
        >(
            new SqlServerEntityBulkInsertOptions { KeepGeneratedIdentityValues = true },
            setupContext.Database.GetConnectionString()
        );
        using var scope = serviceProvider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<IdentityBulkInsertDbContext>();
        var sut = scope.ServiceProvider.GetRequiredService<
            IEntityBulkInserter<IdentityBulkInsertPerson>
        >();
        var entity = new IdentityBulkInsertPerson { Id = 10_001, Name = "Preserved identity" };

        // Act
        var result = await sut.InsertAsync([entity]);

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldBe(1);
        (
            await context
                .Set<IdentityBulkInsertPerson>()
                .AsNoTracking()
                .SingleAsync(e => e.Id == entity.Id)
        ).Name.ShouldBe(entity.Name);
    }

    [Theory]
    [InlineData(SqlBulkCopyOptions.KeepIdentity)]
    [InlineData(SqlBulkCopyOptions.UseInternalTransaction)]
    public async Task InsertAsync_ProviderManagedBulkCopyOption_ReturnsFailure(
        SqlBulkCopyOptions bulkCopyOption
    )
    {
        // Arrange
        await using var setupContext = this.fixture.EnsureSqlServerDbContext(output, true);
        using var serviceProvider = this.CreateServiceProvider<BulkInsertPersonStub, StubDbContext>(
            new SqlServerEntityBulkInsertOptions { SqlBulkCopyOptions = bulkCopyOption },
            setupContext.Database.GetConnectionString()
        );
        using var scope = serviceProvider.CreateScope();
        var sut = scope.ServiceProvider.GetRequiredService<
            IEntityBulkInserter<BulkInsertPersonStub>
        >();

        // Act
        var result = await sut.InsertAsync([
            new BulkInsertPersonStub
            {
                FirstName = "Forbidden",
                LastName = "Option",
                Age = 42,
            },
        ]);

        // Assert
        result.IsFailure.ShouldBeTrue();
        result.Errors.ShouldContain(error =>
            error.Message.Contains(
                nameof(SqlServerEntityBulkInsertOptions.SqlBulkCopyOptions),
                StringComparison.Ordinal
            )
            && error.Message.Contains(
                nameof(EntityBulkInsertOptions.KeepGeneratedIdentityValues),
                StringComparison.Ordinal
            )
        );
    }

    private ServiceProvider CreateServiceProvider<TEntity, TContext>(
        EntityBulkInsertOptions options = null,
        string connectionString = null,
        Action<EntityBulkInserterBuilderContext<TEntity>> configure = null
    )
        where TEntity : class, IEntity
        where TContext : DbContext
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSqlServerDbContext<TContext>(
            connectionString ?? this.fixture.SqlConnectionString
        );
        var builder = services.AddEntityFrameworkBulkInserter<TEntity, TContext>(options);
        configure?.Invoke(builder);

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private sealed class IdentityBulkInsertPerson : Entity<int>
    {
        public string Name { get; set; }
    }

    private sealed class WriteThenThrowBulkInsertProvider(string marker) : IEntityBulkInsertProvider
    {
        public string ProviderName => SqlServerEntityBulkInsertProvider.EntityFrameworkProviderName;

        public async Task<long> InsertAsync<TEntity>(
            DbContext context,
            EntityBulkInsertBatch<TEntity> batch,
            CancellationToken cancellationToken = default
        )
            where TEntity : class
        {
            await context.Database.ExecuteSqlRawAsync(
                "INSERT INTO [dbo].[BulkInsertTransactionProbe] ([Marker]) VALUES ({0})",
                [marker],
                cancellationToken
            );
            throw new InvalidOperationException("Provider failure after transactional write.");
        }
    }

    private sealed class IdentityBulkInsertDbContext(
        DbContextOptions<IdentityBulkInsertDbContext> options
    ) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<IdentityBulkInsertPerson>(builder =>
            {
                builder.ToTable("BulkInsertIdentityPersons");
                builder.HasKey(entity => entity.Id);
                builder.Property(entity => entity.Id).UseIdentityColumn();
                builder.Property(entity => entity.Name).IsRequired().HasMaxLength(128);
            });
        }
    }
}
