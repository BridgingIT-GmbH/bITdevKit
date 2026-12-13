// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework;

using System.Diagnostics;
using Application.Storage;
using Infrastructure.EntityFramework;
using Infrastructure.EntityFramework.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static StorageUsageProofScope;

/// <summary>Proves File Storage catalog grouping, location aliases, metadata-only sampling, and schema-lock fallback.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~FileStorageUsageProviderTests</code></example>
[Collection("Storage usage scale")]
public sealed class FileStorageUsageProviderTests
{
    /// <summary>Uses the shared source catalog and coordinator without duplicated backing store totals.</summary>
    /// <example><code>await suite.FileUsage_CustomSchemaAndAliases_CollectsWithoutContentReads("postgres");</code></example>
    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    [InlineData("sqlite")]
    public async Task FileUsage_CustomSchemaAndAliases_CollectsWithoutContentReads(string engine)
    {
        await using var proof = await CreateAsync(engine, files: true);
        var factory = proof.Services.GetRequiredService<IFileStorageProviderFactory>();
        var provider = factory.CreateProvider("archive");
        for (var index = 0; index < 64; index++)
        {
            using var content = new MemoryStream(new byte[128]);
            var written = await provider.WriteFileAsync($"parent/item-{index}.bin", content);
            written.IsSuccess.ShouldBeTrue(string.Join("; ", written.Errors.Select(error => System.Text.Json.JsonSerializer.Serialize(error, error.GetType()))));
        }

        await using var scope = proof.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<UsageContext>();
        if (engine == "postgres") await context.Database.ExecuteSqlRawAsync("ANALYZE");
        var adapters = proof.Services.GetServices<IStorageUsageProviderSource>().Single().GetProviders();
        adapters.Count.ShouldBe(3);
        var descriptor = (await adapters[0].DescribeAsync()).Value;
        var map = StorageUsageTableMap.Create(context.Model, StorageUsageFeature.Files);
        map.DataTables.Select(table => table.Table).ShouldBe(["Files", "FileContents"]);
        map.DimensionTables.Select(table => table.Table).ShouldBe(["Directories"]);
        var snapshotService = proof.Services.GetRequiredService<IStorageUsageSnapshotService>();
        await proof.Services.GetRequiredService<StorageUsageCollectionCoordinator>().CollectAsync(StorageUsageFeature.Files, new());
        var snapshot = snapshotService.GetSnapshot(StorageUsageFeature.Files);
        snapshot.Sources.ShouldHaveSingleItem();
        snapshot.Bindings.Count.ShouldBe(3);
        if (engine == "sqlite")
        {
            descriptor.Capabilities.IsSupported.ShouldBeFalse();
            snapshot.State.ShouldBe(StorageUsageState.Unsupported);
            snapshot.Totals.ItemCount.Value.ShouldBeNull();
            snapshot.PhysicalSize.TotalBytes.ShouldBeNull();
            return;
        }

        snapshot.Totals.ItemCount.Value.GetValueOrDefault().ShouldBeGreaterThanOrEqualTo(64d);
        snapshot.Totals.DirectoryCount.Value.GetValueOrDefault().ShouldBeGreaterThanOrEqualTo(2d);
        snapshot.PhysicalSize.DirectoriesBytes.ShouldNotBeNull();
        snapshot.PhysicalSize.DimensionsBytes.ShouldBeNull();
        snapshot.PhysicalSize.TotalBytes.ShouldBe(snapshot.PhysicalSize.DataBytes + snapshot.PhysicalSize.DirectoriesBytes);
        await context.Database.OpenConnectionAsync();
        var capture = await new EntityFrameworkFileStorageUsageReader().CaptureAsync(context.Database.GetDbConnection(), map, descriptor, new(), new() { ScopedSamplingVerified = true }, engine == "sqlserver", CancellationToken.None);
        capture.Sample.Count.ShouldBeLessThanOrEqualTo(2048);
        capture.DirectorySample.Count.ShouldBeLessThanOrEqualTo(2048);
        var json = System.Text.Json.JsonSerializer.Serialize(capture);
        json.ShouldNotContain("parent/item-");
        var plain = await adapters[0].CaptureAsync(new());
        plain.IsSuccess.ShouldBeTrue();
        if (!(engine == "sqlserver" ? StorageUsageProviderProfile.SqlServerFiles : StorageUsageProviderProfile.PostgresFiles).ScopedSamplingVerified) plain.Value.Sample.ShouldBeEmpty();
    }

    /// <summary>Retains independently eligible directory sampling when the file catalog mapping is unavailable.</summary>
    /// <example><code>await suite.FileUsage_MissingFileCatalog_RetainsDirectoryCapability("postgres");</code></example>
    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task FileUsage_MissingFileCatalog_RetainsDirectoryCapability(string engine)
    {
        await using var proof = await CreateAsync(engine, files: true);
        await FileStorageUsageScaleFixture.SeedAsync(proof, 64, false);
        await using var scope = proof.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<UsageContext>();
        await context.Database.OpenConnectionAsync();
        var descriptor = (await proof.Services.GetServices<IStorageUsageProviderSource>().Single().GetProviders()[0].DescribeAsync()).Value;
        var map = StorageUsageTableMap.Create(context.Model, StorageUsageFeature.Files);
        var missing = new StorageUsageRelation("usage_proof", "MissingFiles");
        var capture = await new EntityFrameworkFileStorageUsageReader().CaptureAsync(context.Database.GetDbConnection(), map with { Items = missing, DataTables = [missing, map.DataTables[1]] }, descriptor, new(), new() { ScopedSamplingVerified = true }, engine == "sqlserver", CancellationToken.None);

        capture.ItemCount.Value.ShouldBeNull();
        capture.DirectoryCount.Value.ShouldBe(128d);
        capture.PhysicalSize.DirectoriesBytes.ShouldNotBeNull();
        capture.PhysicalSize.DataBytes.ShouldBeNull();
        capture.Descriptor.Capabilities.SupportsSampling.ShouldBeTrue();
    }

    /// <summary>Skips schema-contested diagnostics promptly without retaining locks or losing prior available catalogs.</summary>
    /// <example><code>await suite.FileUsage_SchemaContention_ReturnsWithinOneSecond("sqlserver");</code></example>
    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task FileUsage_SchemaContention_ReturnsWithinOneSecond(string engine)
    {
        await using var proof = await CreateAsync(engine, files: true);
        await using var blockerScope = proof.Services.CreateAsyncScope();
        await using var readerScope = proof.Services.CreateAsyncScope();
        var blocker = blockerScope.ServiceProvider.GetRequiredService<UsageContext>();
        var context = readerScope.ServiceProvider.GetRequiredService<UsageContext>();
        var descriptor = (await proof.Services.GetServices<IStorageUsageProviderSource>().Single().GetProviders()[0].DescribeAsync()).Value;
        await blocker.Database.OpenConnectionAsync();
        await using var transaction = await blocker.Database.BeginTransactionAsync();
        await blocker.Database.ExecuteSqlRawAsync(engine == "postgres" ? "LOCK TABLE usage_proof.\"Files\" IN ACCESS EXCLUSIVE MODE" : "ALTER TABLE usage_proof.Files ADD UsageBlocked int NULL");
        await context.Database.OpenConnectionAsync();
        var fresh = new EntityFrameworkStorageUsageProvider<UsageContext>(proof.Services.GetRequiredService<IServiceScopeFactory>(), new(), StorageUsageFeature.Files, new(), []);
        var resolutionWatch = Stopwatch.StartNew();
        var resolution = await fresh.DescribeAsync();
        resolutionWatch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1));
        if (engine == "sqlserver") resolution.IsFailure.ShouldBeTrue();
        var watch = Stopwatch.StartNew();
        var capture = await new EntityFrameworkFileStorageUsageReader().CaptureAsync(context.Database.GetDbConnection(), StorageUsageTableMap.Create(context.Model, StorageUsageFeature.Files), descriptor, new(), new() { ScopedSamplingVerified = true }, engine == "sqlserver", CancellationToken.None);
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1));
        capture.Sample.ShouldBeEmpty();
        capture.ReasonCode.ShouldNotBeNull();
        await transaction.RollbackAsync();
        (await fresh.DescribeAsync()).IsSuccess.ShouldBeTrue();
    }
}
