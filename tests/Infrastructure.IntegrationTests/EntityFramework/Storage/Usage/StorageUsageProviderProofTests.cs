// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework;

using System.Diagnostics;
using Application.Storage;
using Infrastructure.EntityFramework.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using static StorageUsageProofScope;

/// <summary>Proves live catalog allocation, native samples, schema contention, and cancellation.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~StorageUsageProviderProofTests</code></example>
public sealed class StorageUsageProviderProofTests(ITestOutputHelper output)
{
    /// <summary>Verifies current schema custom mappings catalogs and scalar metadata.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~CurrentSchema_CustomMappings_CatalogsAndScalarMetadata</code></example>
    [Theory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task CurrentSchema_CustomMappings_CatalogsAndScalarMetadata(string engine)
    {
        await using var proof = await CreateAsync(engine);
        await using var scope = proof.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<UsageContext>();
        await Shared.Storage.StorageSizeMetadataContractTests.VerifyDocumentAsync(new Infrastructure.EntityFramework.Storage.EntityFrameworkDocumentStoreProvider<UsageContext>(proof.Services.GetRequiredService<IServiceScopeFactory>()), "combined");
        await Shared.Storage.StorageSizeMetadataContractTests.VerifyBlobAsync(new Infrastructure.EntityFramework.Storage.EntityFrameworkBlobStoreProvider<UsageContext>(proof.Services.GetRequiredService<IServiceScopeFactory>()), "reverse");
        var docs = scope.ServiceProvider.GetRequiredService<IDocumentStoreClientFactory>().CreateClient<UsageDocument>("default");
        for (var index = 0; index < 32; index++) (await docs.UpsertAsync(new("archive", index.ToString()), new() { Text = new string('a', 8192) })).IsSuccess.ShouldBeTrue();
        var blobs = scope.ServiceProvider.GetRequiredService<IBlobStoreClientFactory>().CreateClient("archive");
        for (var index = 0; index < 32; index++) (await blobs.UploadAsync(new() { Key = new("archive", index.ToString()), Content = new MemoryStream(new byte[128]) })).IsSuccess.ShouldBeTrue();
        if (engine == "postgres") await context.Database.ExecuteSqlRawAsync("ANALYZE");
        var providers = proof.Services.GetServices<IStorageUsageProvider>().ToArray();
        providers.Length.ShouldBe(2);
        foreach (var provider in providers)
        {
            var description = (await provider.DescribeAsync()).Value;
            description.Bindings.Count.ShouldBe(2);
            var capture = await provider.CaptureAsync(new());
            capture.IsSuccess.ShouldBeTrue();
            if (engine == "sqlite")
            {
                description.Capabilities.IsSupported.ShouldBeFalse();
                capture.Value.State.ShouldBe(StorageUsageState.Unsupported);
                continue;
            }

            description.Capabilities.SupportsSampling.ShouldBeTrue();
            capture.Value.PhysicalSize.DataBytes.ShouldNotBeNull();
            capture.Value.PhysicalSize.DimensionsBytes.ShouldNotBeNull();
            capture.Value.PhysicalSize.TotalBytes.ShouldBe(capture.Value.PhysicalSize.DataBytes + capture.Value.PhysicalSize.DimensionsBytes);
            capture.Value.Sample.Count.ShouldBeLessThanOrEqualTo(4096);
            if (description.Feature == StorageUsageFeature.Documents) capture.Value.ItemCount.Value.GetValueOrDefault().ShouldBeGreaterThanOrEqualTo(32d);
            var map = StorageUsageTableMap.Create(context.Model, description.Feature);
            map.Items.Schema.ShouldBe("usage_proof");
            await context.Database.OpenConnectionAsync();
            var connection = context.Database.GetDbConnection();
            var sqlConnection = connection as SqlConnection;
            if (sqlConnection is not null)
            {
                sqlConnection.StatisticsEnabled = true;
                sqlConnection.ResetStatistics();
            }

            var candidate = engine == "postgres"
                ? await new PostgresStorageUsageReader().CaptureAsync(connection, map, description, new(), new() { ScopedSamplingVerified = true }, CancellationToken.None)
                : await new SqlServerStorageUsageReader().CaptureAsync(connection, map, description, new(), new() { ScopedSamplingVerified = true }, CancellationToken.None);
            if (sqlConnection is not null)
            {
                var roundtrips = Convert.ToInt64(sqlConnection.RetrieveStatistics()["ServerRoundtrips"]);
                roundtrips.ShouldBeGreaterThan(0);
                roundtrips.ShouldBeLessThanOrEqualTo(5);
                output.WriteLine($"SQL Server {description.Feature}: {roundtrips} catalog/sample round trips, state={candidate.State}, sampling={candidate.Descriptor.Capabilities.SupportsSampling}");
                sqlConnection.StatisticsEnabled = false;
            }

            candidate.PhysicalSize.TotalBytes.ShouldNotBeNull();
            candidate.Sample.Count.ShouldBeLessThanOrEqualTo(4096);
            var sql = engine == "postgres" ? PostgresStorageUsageReader.SampleSql(map, 1, 4096) : SqlServerStorageUsageReader.SampleSql(map, 1, 4096);
            output.WriteLine(sql);
            await using var explain = connection.CreateCommand();
            explain.CommandText = engine == "postgres" ? "EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + sql : "SET STATISTICS XML ON; " + sql + " SET STATISTICS XML OFF;";
            var plans = new List<string>();
            await using (var rows = await explain.ExecuteReaderAsync())
            {
                do { while (await rows.ReadAsync()) for (var column = 0; column < rows.FieldCount; column++) if (!rows.IsDBNull(column)) plans.Add(rows.GetValue(column).ToString()); } while (await rows.NextResultAsync());
            }

            var plan = string.Join("\n", plans);
            await WriteEvidenceAsync("sample-plan-" + engine + "-" + description.Feature, new { plan });
            plan.ShouldContain(engine == "postgres" ? "Sample Scan" : "Clustered Index Scan", Case.Insensitive);
            output.WriteLine(plan);
            if (engine == "sqlserver") { explain.CommandText = "SET STATISTICS XML OFF; SELECT @@LOCK_TIMEOUT;"; Convert.ToInt32(await explain.ExecuteScalarAsync()).ShouldBe(-1); }

            await context.Database.CloseConnectionAsync();
        }

        await proof.Services.GetRequiredService<StorageUsageCollectionCoordinator>().CollectAsync(StorageUsageFeature.Documents, new());
        await proof.Services.GetRequiredService<StorageUsageCollectionCoordinator>().CollectAsync(StorageUsageFeature.Blobs, new());
        var snapshot = proof.Services.GetRequiredService<IStorageUsageSnapshotService>().GetSnapshot(StorageUsageFeature.Documents);
        snapshot.Sources.ShouldHaveSingleItem();
        if (engine != "sqlite") snapshot.PhysicalSize.TotalBytes.ShouldNotBeNull();
        await WriteEvidenceAsync("schema-proof-" + engine, new { engine, freshSchema = true, customMappings = true, sizeMetadata = true, catalog = engine != "sqlite", scopedProfile = engine != "sqlite" });
    }

    /// <summary>Retains known catalog fields and restores a nondefault pooled-connection lock timeout when a relation is absent.</summary>
    /// <example><code>await suite.SqlServerCatalogBatch_MissingRelation_PreservesPartialFieldsAndLockTimeout();</code></example>
    [Fact]
    public async Task SqlServerCatalogBatch_MissingRelation_PreservesPartialFieldsAndLockTimeout()
    {
        await using var proof = await CreateAsync("sqlserver");
        await using var scope = proof.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<UsageContext>();
        var map = StorageUsageTableMap.Create(context.Model, StorageUsageFeature.Documents);
        var descriptor = (await proof.Services.GetServices<IStorageUsageProvider>().SingleAsync(StorageUsageFeature.Documents)).Value;
        await context.Database.OpenConnectionAsync();
        await context.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 2345;");
        var sut = new SqlServerStorageUsageReader();
        try
        {
            var capture = await sut.CaptureAsync(context.Database.GetDbConnection(), map with
            {
                DimensionTables = [map.DimensionTables[0], new("usage_proof", "MissingDimensionNames")]
            }, descriptor, new(), new() { ScopedSamplingVerified = false }, CancellationToken.None);

            capture.ItemCount.Value.ShouldNotBeNull();
            capture.PhysicalSize.DataBytes.ShouldNotBeNull();
            capture.PhysicalSize.DimensionsBytes.ShouldBeNull();
            capture.ReasonCode.ShouldBe("sampling-unverified");
            await using var check = context.Database.GetDbConnection().CreateCommand();
            check.CommandText = "SELECT @@LOCK_TIMEOUT;";
            Convert.ToInt32(await check.ExecuteScalarAsync()).ShouldBe(2345);
        }
        finally
        {
            await context.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT -1;");
        }
    }

    /// <summary>Preserves the availability of an independent primary catalog read when a later relation holds a schema lock.</summary>
    /// <example><code>await suite.SqlServerCatalogBatch_LaterSchemaLock_MatchesIndependentCatalogAvailability();</code></example>
    [Fact]
    public async Task SqlServerCatalogBatch_LaterSchemaLock_MatchesIndependentCatalogAvailability()
    {
        await using var proof = await CreateAsync("sqlserver");
        await using var blockerScope = proof.Services.CreateAsyncScope();
        await using var scope = proof.Services.CreateAsyncScope();
        var blocker = blockerScope.ServiceProvider.GetRequiredService<UsageContext>();
        var context = scope.ServiceProvider.GetRequiredService<UsageContext>();
        var map = StorageUsageTableMap.Create(context.Model, StorageUsageFeature.Documents);
        var descriptor = (await proof.Services.GetServices<IStorageUsageProvider>().SingleAsync(StorageUsageFeature.Documents)).Value;
        var blocked = map.DimensionTables[^1];
        await blocker.Database.OpenConnectionAsync();
        await using var transaction = await blocker.Database.BeginTransactionAsync();
        await using var blockCommand = blocker.Database.GetDbConnection().CreateCommand();
        blockCommand.Transaction = transaction.GetDbTransaction();
        blockCommand.CommandText = $"ALTER TABLE {SqlServerStorageUsageReader.Quote(blocked.Schema)}.{SqlServerStorageUsageReader.Quote(blocked.Table)} ADD UsageBlocked int NULL;";
        await blockCommand.ExecuteNonQueryAsync();
        await context.Database.OpenConnectionAsync();
        var sut = new SqlServerStorageUsageReader();
        var independent = await sut.CaptureAsync(context.Database.GetDbConnection(), map with
        {
            DataTables = [map.Items], DimensionTables = []
        }, descriptor, new(), new() { ScopedSamplingVerified = false }, CancellationToken.None);
        output.WriteLine($"Independent primary catalog: count={independent.ItemCount.Value}, data={independent.PhysicalSize.DataBytes}, reason={independent.ReasonCode}");
        var watch = Stopwatch.StartNew();

        var capture = await sut.CaptureAsync(context.Database.GetDbConnection(), map, descriptor, new(), new() { ScopedSamplingVerified = true }, CancellationToken.None);

        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1));
        capture.ItemCount.Value.ShouldBe(independent.ItemCount.Value);
        capture.PhysicalSize.DataBytes.ShouldBe(independent.PhysicalSize.DataBytes);
        capture.PhysicalSize.DimensionsBytes.ShouldBeNull();
        capture.Sample.ShouldBeEmpty();
        capture.ReasonCode.ShouldBe("catalog-or-sample-unavailable");
        await using var check = context.Database.GetDbConnection().CreateCommand();
        check.CommandText = "SELECT @@LOCK_TIMEOUT;";
        Convert.ToInt32(await check.ExecuteScalarAsync()).ShouldBe(-1);
        await transaction.RollbackAsync();
    }

    /// <summary>Keeps catalog values when an engine version or SQL Server read policy is outside the verified sampling profile.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~UnverifiedVersionAndReadPolicy_ReturnCatalogOnly</code></example>
    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task UnverifiedVersionAndReadPolicy_ReturnCatalogOnly(string engine)
    {
        await using var proof = await CreateAsync(engine);
        await using var scope = proof.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<UsageContext>();
        var map = StorageUsageTableMap.Create(context.Model, StorageUsageFeature.Documents);
        var descriptor = (await proof.Services.GetServices<IStorageUsageProvider>().SingleAsync(StorageUsageFeature.Documents)).Value;
        await context.Database.OpenConnectionAsync();
        var connection = context.Database.GetDbConnection();
        var unverified = new StorageUsageProviderProfile { ScopedSamplingVerified = true, ServerMajorVersion = 0 };
        var capture = engine == "postgres"
            ? await new PostgresStorageUsageReader().CaptureAsync(connection, map, descriptor, new(), unverified, CancellationToken.None)
            : await new SqlServerStorageUsageReader().CaptureAsync(connection, map, descriptor, new(), unverified, CancellationToken.None);
        capture.Sample.ShouldBeEmpty();
        capture.Descriptor.Capabilities.SupportsSampling.ShouldBeFalse();
        capture.PhysicalSize.TotalBytes.ShouldNotBeNull();
        capture.ReasonCode.ShouldBe("sampling-unverified");
        if (engine != "sqlserver") return;

        await context.Database.ExecuteSqlRawAsync("ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT OFF WITH ROLLBACK IMMEDIATE;");
        capture = await new SqlServerStorageUsageReader().CaptureAsync(connection, map, descriptor, new(), StorageUsageProviderProfile.SqlServer, CancellationToken.None);
        capture.Sample.ShouldBeEmpty();
        capture.Descriptor.Capabilities.SupportsSampling.ShouldBeFalse();
        capture.PhysicalSize.TotalBytes.ShouldNotBeNull();
        capture.ReasonCode.ShouldBe("row-versioning-required");
    }

    /// <summary>Verifies schema contention and cancellation return prompt partial capture.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~SchemaContentionAndCancellation_ReturnPromptPartialCapture</code></example>
    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task SchemaContentionAndCancellation_ReturnPromptPartialCapture(string engine)
    {
        await using var proof = await CreateAsync(engine);
        await using var blockerScope = proof.Services.CreateAsyncScope();
        await using var readerScope = proof.Services.CreateAsyncScope();
        var blocker = blockerScope.ServiceProvider.GetRequiredService<UsageContext>();
        var context = readerScope.ServiceProvider.GetRequiredService<UsageContext>();
        var map = StorageUsageTableMap.Create(context.Model, StorageUsageFeature.Documents);
        var description = (await proof.Services.GetServices<IStorageUsageProvider>().Last().DescribeAsync()).Value;
        await blocker.Database.OpenConnectionAsync();
        await using var transaction = await blocker.Database.BeginTransactionAsync();
        await blocker.Database.ExecuteSqlRawAsync(engine == "postgres" ? "LOCK TABLE usage_proof.\"Documents\" IN ACCESS EXCLUSIVE MODE" : "ALTER TABLE usage_proof.Documents ADD UsageBlocked int NULL");
        await context.Database.OpenConnectionAsync();
        var watch = Stopwatch.StartNew();
        var capture = engine == "postgres"
            ? await new PostgresStorageUsageReader().CaptureAsync(context.Database.GetDbConnection(), map, description, new(), new() { ScopedSamplingVerified = true }, CancellationToken.None)
            : await new SqlServerStorageUsageReader().CaptureAsync(context.Database.GetDbConnection(), map, description, new(), new() { ScopedSamplingVerified = true }, CancellationToken.None);
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1));
        capture.Sample.ShouldBeEmpty();
        capture.ReasonCode.ShouldNotBeNull();
        await transaction.RollbackAsync();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        if (engine == "sqlserver")
        {
            capture = await new SqlServerStorageUsageReader().CaptureAsync(context.Database.GetDbConnection(), map, description, new(), new(), cancelled.Token);
            capture.ReasonCode.ShouldBe("capture-timeout");
        }

        await WriteEvidenceAsync("contention-proof-" + engine, new { engine, milliseconds = watch.Elapsed.TotalMilliseconds, capture.ReasonCode });
    }

    /// <summary>Verifies limited catalog permissions return unavailable without fallback.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~LimitedCatalogPermissions_ReturnUnavailableWithoutFallback</code></example>
    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task LimitedCatalogPermissions_ReturnUnavailableWithoutFallback(string engine)
    {
        await using var proof = await CreateAsync(engine);
        await using var scope = proof.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<UsageContext>();
        await context.Database.OpenConnectionAsync();
        await context.Database.ExecuteSqlRawAsync(engine == "postgres"
            ? "CREATE ROLE usage_limited NOLOGIN; REVOKE ALL ON SCHEMA usage_proof FROM usage_limited;"
            : "CREATE USER usage_limited WITHOUT LOGIN; DENY VIEW DATABASE STATE TO usage_limited; DENY VIEW DATABASE PERFORMANCE STATE TO usage_limited;");
        await using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = engine == "postgres" ? "SET ROLE usage_limited" : "EXECUTE AS USER = 'usage_limited'";
        await command.ExecuteNonQueryAsync();
        var map = StorageUsageTableMap.Create(context.Model, StorageUsageFeature.Documents);
        StorageUsageCapture capture;
        try
        {
            capture = engine == "postgres"
                ? await new PostgresStorageUsageReader().CaptureAsync(context.Database.GetDbConnection(), map, new(), new(), new() { ScopedSamplingVerified = true }, CancellationToken.None)
                : await new SqlServerStorageUsageReader().CaptureAsync(context.Database.GetDbConnection(), map, new(), new(), new() { ScopedSamplingVerified = true }, CancellationToken.None);
            capture.Sample.ShouldBeEmpty();
            capture.ReasonCode.ShouldNotBeNull();
        }
        finally
        {
            command.CommandText = engine == "postgres" ? "RESET ROLE" : "REVERT";
            await command.ExecuteNonQueryAsync();
        }

        await WriteEvidenceAsync("permission-proof-" + engine, new { engine, capture.ReasonCode, sampleRows = capture.Sample.Count });
    }

    /// <summary>Verifies collection deadline driver cancels outstanding statement.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~CollectionDeadline_DriverCancelsOutstandingStatement</code></example>
    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task CollectionDeadline_DriverCancelsOutstandingStatement(string engine)
    {
        await using var proof = await CreateAsync(engine);
        await using var scope = proof.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<UsageContext>();
        await context.Database.OpenConnectionAsync();
        await using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = engine == "postgres" ? "SELECT pg_sleep(20)" : "WAITFOR DELAY '00:00:20'";
        command.CommandTimeout = 30;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var watch = Stopwatch.StartNew();
        var failure = await Record.ExceptionAsync(() => command.ExecuteNonQueryAsync(deadline.Token));
        failure.ShouldNotBeNull();
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(12));
        await WriteEvidenceAsync("deadline-proof-" + engine, new { engine, milliseconds = watch.Elapsed.TotalMilliseconds, exception = failure.GetType().Name });
    }

    /// <summary>Verifies default namespace catalog resolution deduplicates actual tables.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~DefaultNamespace_CatalogResolution_DeduplicatesActualTables</code></example>
    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task DefaultNamespace_CatalogResolution_DeduplicatesActualTables(string engine)
    {
        await using var proof = await CreateAsync(engine);
        await using var adminScope = proof.Services.CreateAsyncScope();
        var admin = adminScope.ServiceProvider.GetRequiredService<UsageContext>();
        var adminConnection = admin.Database.GetConnectionString();
        string firstConnection, secondConnection;
        if (engine == "postgres")
        {
            firstConnection = new Npgsql.NpgsqlConnectionStringBuilder(adminConnection) { SearchPath = "usage_proof" }.ConnectionString;
            secondConnection = new Npgsql.NpgsqlConnectionStringBuilder(adminConnection) { SearchPath = "usage_proof, public" }.ConnectionString;
        }
        else
        {
            await admin.Database.ExecuteSqlRawAsync("CREATE LOGIN usage_private WITH PASSWORD = 'UsageProof!Private2026'; CREATE USER usage_private FOR LOGIN usage_private WITH DEFAULT_SCHEMA = usage_proof; GRANT SELECT ON SCHEMA::usage_proof TO usage_private; GRANT VIEW DATABASE STATE TO usage_private; GRANT VIEW DATABASE PERFORMANCE STATE TO usage_private;");
            firstConnection = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(adminConnection) { UserID = "usage_private", Password = "UsageProof!Private2026" }.ConnectionString;
            secondConnection = adminConnection;
        }

        ServiceProvider Services(string connection) => new ServiceCollection().AddDbContext<DefaultUsageContext>(options =>
        {
            if (engine == "postgres") options.UseNpgsql(connection); else options.UseSqlServer(connection);
        }).BuildServiceProvider();
        await using var first = Services(firstConnection);
        await using var second = Services(secondConnection);
        var identity = new StorageUsageStoreIdentity();
        var one = new EntityFrameworkStorageUsageProvider<DefaultUsageContext>(first.GetRequiredService<IServiceScopeFactory>(), identity, StorageUsageFeature.Documents, new(), [new() { ClientId = "one" }]);
        var two = new EntityFrameworkStorageUsageProvider<DefaultUsageContext>(second.GetRequiredService<IServiceScopeFactory>(), identity, StorageUsageFeature.Documents, new(), [new() { ClientId = "two" }]);
        var firstCapture = await one.CaptureAsync(new());
        firstCapture.IsSuccess.ShouldBeTrue();
        firstCapture.Value.Descriptor.IsPhysicalIdentityResolved.ShouldBeTrue();
        if (engine == "postgres")
        {
            var secondCapture = await two.CaptureAsync(new());
            secondCapture.IsSuccess.ShouldBeTrue();
            secondCapture.Value.Descriptor.PhysicalStoreKey.ShouldBe(firstCapture.Value.Descriptor.PhysicalStoreKey);
        }

        firstCapture.Value.PhysicalSize.TotalBytes.ShouldNotBeNull();
        await WriteEvidenceAsync("namespace-proof-" + engine, new { engine, resolved = firstCapture.Value.Descriptor.IsPhysicalIdentityResolved });
    }

    /// <summary>Maps unqualified storage relations to prove database namespace resolution.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~DefaultUsageContext</code></example>
    public sealed class DefaultUsageContext(DbContextOptions<DefaultUsageContext> options) : DbContext(options), Infrastructure.EntityFramework.IDocumentStoreContext, Infrastructure.EntityFramework.IBlobStoreContext
    {
        /// <inheritdoc />
        public DbSet<Infrastructure.EntityFramework.StorageDocument> StorageDocuments { get; set; }

        /// <inheritdoc />
        public DbSet<Infrastructure.EntityFramework.StorageBlob> StorageBlobs { get; set; }

        /// <inheritdoc />
        public DbSet<Infrastructure.EntityFramework.StorageBlobChunk> StorageBlobChunks { get; set; }

        protected override void OnModelCreating(ModelBuilder builder)
        {
            builder.Entity<Infrastructure.EntityFramework.StorageDocument>().ToTable("Documents");
            builder.Entity<Infrastructure.EntityFramework.StorageDocumentDimension>().ToTable("DocumentDimensions");
            builder.Entity<Infrastructure.EntityFramework.StorageDocumentDimensionName>().ToTable("DocumentNames");
            builder.Entity<Infrastructure.EntityFramework.StorageBlob>().ToTable("Blobs");
            builder.Entity<Infrastructure.EntityFramework.StorageBlobChunk>().ToTable("Chunks");
            builder.Entity<Infrastructure.EntityFramework.StorageBlobDimension>().ToTable("BlobDimensions");
            builder.Entity<Infrastructure.EntityFramework.StorageBlobDimensionName>().ToTable("BlobNames");
        }
    }

    private static async Task WriteEvidenceAsync(string name, object value)
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../artifacts/storage-usage"));
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, name + ".json"), System.Text.Json.JsonSerializer.Serialize(value, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }
}
