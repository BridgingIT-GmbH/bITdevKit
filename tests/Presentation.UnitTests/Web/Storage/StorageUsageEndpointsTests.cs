// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web;

using System.Text.Json;
using Application.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Presentation.Web.Dashboard;
using Presentation.Web.Storage;

/// <summary>Verifies durable JSON reads and dashboard route prefixes.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~StorageUsageEndpointsTests</code></example>
public sealed class StorageUsageEndpointsTests
{
    /// <summary>Verifies read refresh uses only cache and bounds history.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Read_Refresh_UsesDurableProjectionAndBoundsHistory</code></example>
    [Theory]
    [InlineData(StorageUsageFeature.Files)]
    [InlineData(StorageUsageFeature.Blobs)]
    [InlineData(StorageUsageFeature.Documents)]
    public async Task Read_Refresh_UsesDurableProjectionAndBoundsHistory(StorageUsageFeature feature)
    {
        var cache = Substitute.For<IStorageUsageSnapshotService>();
        cache.GetSnapshot(feature, Arg.Any<string>(), Arg.Any<string>()).Returns(new StorageUsageSnapshot { Feature = feature, State = StorageUsageState.Partial, Bindings = [new() { ClientId = "archive", DocumentType = "missing", LocationName = "missing" }] });
        cache.GetHistory(Arg.Any<StorageUsageHistoryQuery>()).Returns(Array.Empty<StorageUsageScopeSnapshot>());
        var collection = new ServiceCollection().AddLogging();
        collection.AddSingleton(cache); collection.AddMetricsStorage();
        var queries = Substitute.For<IMetricsStorageQueryService>();
        var durable = StorageUsageDashboardFixture.Durable(cache.GetSnapshot(feature));
        queries.ReadAsync(Arg.Any<MetricsStorageReadQuery>(), Arg.Any<CancellationToken>()).Returns(Result<MetricsStorageReadResult>.Success(durable));
        collection.AddSingleton(queries);
        using var services = collection.BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };

        context.Request.QueryString = new("?clientId=archive&scope=missing");
        context.Response.Body = new MemoryStream();
        await (await StorageUsageEndpoints.Read(context, feature)).ExecuteAsync(context);
        context.Response.StatusCode.ShouldBe(200);
        context.Response.Headers.CacheControl.ToString().ShouldBe("no-store");
        context.Response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(context.Response.Body);
        json.RootElement.GetProperty("snapshot").GetProperty("state").GetString().ShouldBe("Partial");
        cache.DidNotReceive().GetHistory(Arg.Any<StorageUsageHistoryQuery>());
        await queries.Received(1).ReadAsync(Arg.Is<MetricsStorageReadQuery>(query => query.Selection.AllNodes && query.HistorySources.Contains("storage_usage")), Arg.Any<CancellationToken>());
    }

    /// <summary>Accepts a provider alias and rejects a location that belongs to another provider.</summary>
    /// <example><code>await suite.Read_FilesProviderAlias_ValidatesLocation("other", 400);</code></example>
    [Theory]
    [InlineData("invoices", 200)]
    [InlineData("other", 400)]
    public async Task Read_FilesProviderAlias_ValidatesLocation(string location, int status)
    {
        var cache = Substitute.For<IStorageUsageSnapshotService>();
        cache.GetSnapshot(StorageUsageFeature.Files, Arg.Any<string>(), Arg.Any<string>()).Returns(new StorageUsageSnapshot { Feature = StorageUsageFeature.Files, Bindings = [new() { ClientId = "archive", LocationName = "invoices" }] });
        cache.GetHistory(Arg.Any<StorageUsageHistoryQuery>()).Returns(Array.Empty<StorageUsageScopeSnapshot>());
        var collection = new ServiceCollection().AddLogging().AddSingleton(cache); collection.AddMetricsStorage();
        var queries = Substitute.For<IMetricsStorageQueryService>();
        var durable = StorageUsageDashboardFixture.Durable(cache.GetSnapshot(StorageUsageFeature.Files));
        queries.ReadAsync(Arg.Any<MetricsStorageReadQuery>(), Arg.Any<CancellationToken>()).Returns(Result<MetricsStorageReadResult>.Success(durable));
        collection.AddSingleton(queries);
        using var services = collection.BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };

        context.Request.QueryString = new("?provider=archive&scope=" + location);
        context.Response.Body = new MemoryStream();

        await (await StorageUsageEndpoints.Read(context, StorageUsageFeature.Files)).ExecuteAsync(context);

        context.Response.StatusCode.ShouldBe(status);
        cache.DidNotReceive().GetHistory(Arg.Any<StorageUsageHistoryQuery>());
    }

    /// <summary>Verifies routes custom dashboard prefix include usage.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Routes_CustomDashboardPrefix_IncludeUsage</code></example>
    [Fact]
    public void Routes_CustomDashboardPrefix_IncludeUsage()
    {
        var options = new DashboardEndpointsOptions { GroupPath = "/ops/tools" };

        Presentation.Web.Storage.Blobs.Dashboard.BlobStorageDashboardRoutes.BuildBlobsUsagePath(options).ShouldBe("/ops/tools/storage/blobs/usage");
        Presentation.Web.Storage.Documents.Dashboard.DocumentStorageDashboardRoutes.Usage(options).ShouldBe("/ops/tools/storage/documents/usage");
    }
}
