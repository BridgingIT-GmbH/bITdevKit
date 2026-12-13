// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web;

using Application.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Presentation;
using Presentation.Web.Storage;

/// <summary>Renders the storage Usage pages under custom prefixes with fictional cache-only observations.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~StorageUsageDashboardTests</code></example>
public sealed class StorageUsageDashboardTests
{
    /// <summary>Verifies routed views and JSON state without resolving storage providers for refresh.</summary>
    /// <example><code>await suite.Usage_CustomPrefix_RendersAndReturnsExplicitStates("blobs", "stale");</code></example>
    [Theory]
    [InlineData("files", "populated")]
    [InlineData("files", "unsupported")]
    [InlineData("files", "partial")]
    [InlineData("files", "stale")]
    [InlineData("files", "long")]
    [InlineData("files", "disabled")]
    [InlineData("files", "empty")]
    [InlineData("blobs", "populated")]
    [InlineData("documents", "populated")]
    [InlineData("blobs", "empty")]
    [InlineData("documents", "unsupported")]
    [InlineData("blobs", "stale")]
    [InlineData("documents", "partial")]
    [InlineData("blobs", "long")]
    [InlineData("documents", "disabled")]
    public async Task Usage_CustomPrefix_RendersAndReturnsExplicitStates(string feature, string state)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddBlobStorage(options => options.UsageCollection.Enabled = false).WithInMemoryClient("archive");
        builder.Services.AddDocumentStorage(options => options.UsageCollection.Enabled = false).WithProvider<Invoice>(_ => new InMemoryDocumentStoreProvider());
        builder.Services.AddFileStorage(factory => factory.RegisterProvider("archive", provider => provider.UseInMemory("invoices"))).WithUsageCollection(usage => usage.Enabled(false));
        var cache = Substitute.For<IStorageUsageSnapshotService>();
        var storageFeature = feature == "files" ? StorageUsageFeature.Files : feature == "blobs" ? StorageUsageFeature.Blobs : StorageUsageFeature.Documents;
        cache.GetSnapshot(storageFeature, Arg.Any<string>(), Arg.Any<string>()).Returns(StorageUsageDashboardFixture.Snapshot(storageFeature, state));
        cache.GetHistory(Arg.Any<StorageUsageHistoryQuery>()).Returns(StorageUsageDashboardFixture.History(storageFeature, state));
        builder.Services.AddSingleton(cache);
        var queries = Substitute.For<IMetricsStorageQueryService>();
        queries.ReadAsync(Arg.Any<MetricsStorageReadQuery>(), Arg.Any<CancellationToken>()).Returns(Result<MetricsStorageReadResult>.Success(StorageUsageDashboardFixture.Durable(StorageUsageDashboardFixture.Snapshot(storageFeature, state), StorageUsageDashboardFixture.History(storageFeature, state))));
        builder.Services.AddSingleton(queries);
        builder.Services.AddDashboard(options => options.AllowAnonymous().WithGroupPath("/ops/tools").WithPluginAssemblyContaining<BridgingIT.DevKit.Presentation.Web.Storage.Blobs.Dashboard.DashboardEndpoints>());
        await using var app = builder.Build();
        app.UseRouting();
        app.MapEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var page = await client.GetAsync($"/ops/tools/storage/{feature}/usage");
        var html = await page.Content.ReadAsStringAsync();
        page.IsSuccessStatusCode.ShouldBeTrue(html);
        html.ShouldContain("data-dashboard-view=\"usage\"");
        html.ShouldContain($"/ops/tools/storage/{feature}/usage/data");
        html.ShouldContain("usage-reset");
        html.ShouldContain("Estimated item history");
        if (feature == "files")
        {
            html.ShouldContain("Estimated directories");
            html.ShouldContain("File payload bytes");
            html.ShouldContain("Registered provider");
            html.ShouldContain("Exact location");
            html.ShouldContain("Directories and indexes");
            html.ShouldNotContain("id=\"usage-ratio\"");
            html.ShouldNotContain("id=\"usage-original\"");
        }

        using var data = await client.GetAsync($"/ops/tools/storage/{feature}/usage/data");
        data.IsSuccessStatusCode.ShouldBeTrue();
        var json = await data.Content.ReadAsStringAsync();
        json.ShouldContain("\"quality\"");
        json.ShouldContain("\"history\"");
        cache.DidNotReceive().GetHistory(Arg.Any<StorageUsageHistoryQuery>());
        await queries.Received(1).ReadAsync(Arg.Is<MetricsStorageReadQuery>(query => query.Selection.AllNodes && query.HistorySources.Contains("storage_usage")), Arg.Any<CancellationToken>());
    }

    /// <summary>Supplies fictional dashboard registration data.</summary>
    /// <example><code>var invoice = new Invoice { Reference = "A-42" };</code></example>
    public sealed class Invoice
    {
        /// <summary>Gets or sets the sample reference.</summary>
        /// <example><code>invoice.Reference = "A-42";</code></example>
        public string Reference { get; set; }
    }
}
