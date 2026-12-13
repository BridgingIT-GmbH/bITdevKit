// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web;

using System.Net;
using System.Text.Json;
using Application.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Presentation;
using Presentation.Web.Storage;

/// <summary>Verifies explicit collection admission and cached refresh through the real hosted workers.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~StorageUsageCollectionEndpointsTests</code></example>
public sealed class StorageUsageCollectionEndpointsTests
{
    /// <summary>Returns before measurement completes, bounds queued work, and publishes results for later cache reads.</summary>
    /// <example><code>await suite.Collect_ProviderRequest_CoalescesAndPublishesDurableSnapshot(StorageUsageFeature.Documents);</code></example>
    [Theory]
    [InlineData(StorageUsageFeature.Documents)]
    [InlineData(StorageUsageFeature.Blobs)]
    [InlineData(StorageUsageFeature.Files)]
    public async Task Collect_ProviderRequest_CoalescesAndPublishesDurableSnapshot(StorageUsageFeature feature)
    {
        var fixture = await CreateAppAsync(feature);
        await using var app = fixture.App;
        using var client = fixture.Client;
        var path = Path(feature);
        try
        {
            using var initial = await client.GetAsync(path + "/data");
            initial.StatusCode.ShouldBe(HttpStatusCode.OK);
            await fixture.Provider.DidNotReceive().CaptureAsync(Arg.Any<StorageUsageCollectionOptions>(), Arg.Any<CancellationToken>());

            using var request = Request(path);
            request.Headers.Add("Origin", client.BaseAddress.GetLeftPart(UriPartial.Authority));
            using var accepted = await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(5));
            accepted.StatusCode.ShouldBe(HttpStatusCode.Accepted);
            using var receipt = JsonDocument.Parse(await accepted.Content.ReadAsStringAsync());
            var requestId = receipt.RootElement.GetProperty("requestId").GetGuid();
            requestId.ShouldNotBe(Guid.Empty);
            await fixture.Started.Task.WaitAsync(TimeSpan.FromSeconds(15));
            fixture.Release.Task.IsCompleted.ShouldBeFalse();

            using var queued = await client.SendAsync(Request(path));
            queued.StatusCode.ShouldBe(HttpStatusCode.Accepted);
            using var full = await client.SendAsync(Request(path));
            full.StatusCode.ShouldBe(HttpStatusCode.Accepted);
            using var duplicate = JsonDocument.Parse(await full.Content.ReadAsStringAsync());
            duplicate.RootElement.GetProperty("requestId").GetGuid().ShouldBe(requestId);
            fixture.Worker.GetWorkSnapshot().Pending.Count.ShouldBe(0);
            fixture.Worker.GetStatus().ActiveWorkCount.ShouldBe(1);

            using var pending = await client.GetAsync(path + "/data");
            using var pendingData = JsonDocument.Parse(await pending.Content.ReadAsStringAsync());
            pendingData.RootElement.GetProperty("collectionAvailable").GetBoolean().ShouldBeTrue();
            await fixture.Provider.Received(1).CaptureAsync(Arg.Any<StorageUsageCollectionOptions>(), Arg.Any<CancellationToken>());

            fixture.Release.TrySetResult();
            await WaitUntilAsync(() => fixture.Worker.GetWorkSnapshot().Recent.Count == 1);
            fixture.Worker.GetWorkSnapshot().Recent.Single().Outcome.ShouldBe(BackgroundWorkOutcome.Succeeded);
            var coordinator = app.Services.GetRequiredService<MetricsStorageCoordinator>();
            await coordinator.CaptureAsync(); await coordinator.FlushAsync(); app.Services.GetRequiredService<IMetricsStorageQueryService>().Invalidate();
            var resource = MetricsStorageIdentity.Hash(feature == StorageUsageFeature.Documents ? "documentstorage" : feature == StorageUsageFeature.Blobs ? "blobstorage" : "filestorage", "test-" + feature);
            var state = await app.Services.GetRequiredService<IMetricsStorageProvider>().ReadStateAsync(MetricsStorageIdentity.ResourceStateId(resource));
            state.Value.CompletedRequestId.ShouldBe(requestId); state.Value.PendingRequestId.ShouldBeNull();
            using var completed = await client.GetAsync(path + "/data");
            using var data = JsonDocument.Parse(await completed.Content.ReadAsStringAsync());
            data.RootElement.GetProperty("snapshot").GetProperty("totals").GetProperty("itemCount").GetProperty("value").GetDouble().ShouldBe(101);
            data.RootElement.GetProperty("history").GetArrayLength().ShouldBe(1);
            data.RootElement.GetProperty("collectionAvailable").GetBoolean().ShouldBeTrue();
            await fixture.Provider.Received(1).CaptureAsync(Arg.Any<StorageUsageCollectionOptions>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            fixture.Release.TrySetResult();
        }
    }

    /// <summary>Rejects unsafe requests without submitting any measurement work.</summary>
    /// <example><code>await suite.Collect_InvalidOriginOrHeader_RejectsWithoutCollection(StorageUsageFeature.Blobs, true);</code></example>
    [Theory]
    [InlineData(StorageUsageFeature.Documents, true)]
    [InlineData(StorageUsageFeature.Blobs, true)]
    [InlineData(StorageUsageFeature.Files, true)]
    [InlineData(StorageUsageFeature.Documents, false)]
    public async Task Collect_InvalidOriginOrHeader_RejectsWithoutCollection(StorageUsageFeature feature, bool crossOrigin)
    {
        var fixture = await CreateAppAsync(feature);
        await using var app = fixture.App;
        using var client = fixture.Client;
        using var request = Request(Path(feature));
        if (crossOrigin) request.Headers.Add("Origin", "https://unrelated.test");
        else request.Headers.Remove("X-Requested-With");

        using var response = await client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await fixture.Provider.DidNotReceive().CaptureAsync(Arg.Any<StorageUsageCollectionOptions>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Inherits dashboard authentication for both cached reads and explicit collection.</summary>
    /// <example><code>await suite.Collect_AnonymousCaller_RequiresDashboardAuthentication(StorageUsageFeature.Documents);</code></example>
    [Theory]
    [InlineData(StorageUsageFeature.Documents)]
    [InlineData(StorageUsageFeature.Blobs)]
    [InlineData(StorageUsageFeature.Files)]
    public async Task Collect_AnonymousCaller_RequiresDashboardAuthentication(StorageUsageFeature feature)
    {
        var fixture = await CreateAppAsync(feature, requireAuthentication: true);
        await using var app = fixture.App;
        using var client = fixture.Client;

        using var response = await client.SendAsync(Request(Path(feature)));
        using var cached = await client.GetAsync(Path(feature) + "/data");

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        cached.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        await fixture.Provider.DidNotReceive().CaptureAsync(Arg.Any<StorageUsageCollectionOptions>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Rejects inactive collectors and leaves the cached capability unavailable.</summary>
    /// <example><code>await suite.Collect_InactiveWorker_ReturnsUnavailable(StorageUsageFeature.Files, false, true);</code></example>
    [Theory]
    [InlineData(StorageUsageFeature.Documents, false, true)]
    [InlineData(StorageUsageFeature.Blobs, false, true)]
    [InlineData(StorageUsageFeature.Files, false, true)]
    [InlineData(StorageUsageFeature.Documents, true, false)]
    [InlineData(StorageUsageFeature.Blobs, true, false)]
    [InlineData(StorageUsageFeature.Files, true, false)]
    public async Task Collect_InactiveWorker_ReturnsUnavailable(StorageUsageFeature feature, bool enabled, bool supported)
    {
        var fixture = await CreateAppAsync(feature, enabled, supported);
        await using var app = fixture.App;
        using var client = fixture.Client;

        using var response = await client.SendAsync(Request(Path(feature)));

        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        using var cached = await client.GetAsync(Path(feature) + "/data");
        using var data = JsonDocument.Parse(await cached.Content.ReadAsStringAsync());
        data.RootElement.GetProperty("collectionAvailable").GetBoolean().ShouldBeFalse();
        await fixture.Provider.DidNotReceive().CaptureAsync(Arg.Any<StorageUsageCollectionOptions>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Returns an unavailable response when the feature has no registered worker.</summary>
    /// <example><code>await suite.Collect_MissingWorker_ReturnsUnavailable(StorageUsageFeature.Documents);</code></example>
    [Theory]
    [InlineData(StorageUsageFeature.Documents)]
    [InlineData(StorageUsageFeature.Blobs)]
    [InlineData(StorageUsageFeature.Files)]
    public async Task Collect_MissingWorker_ReturnsUnavailable(StorageUsageFeature feature)
    {
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };

        context.Request.Headers["X-Requested-With"] = "fetch";
        context.Response.Body = new MemoryStream();

        await (await StorageUsageEndpoints.RequestCollection(context, feature)).ExecuteAsync(context);

        context.Response.StatusCode.ShouldBe(StatusCodes.Status503ServiceUnavailable);
    }

    private static string Path(StorageUsageFeature feature) => "/ops/tools/storage/" + feature.ToString().ToLowerInvariant() + "/usage";

    private static HttpRequestMessage Request(string path)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path + "/collect");
        request.Headers.Add("X-Requested-With", "fetch");
        return request;
    }

    private static async Task WaitUntilAsync(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!ready()) await Task.Delay(10, timeout.Token);
    }

    private static async Task<(WebApplication App, HttpClient Client, IStorageUsageProvider Provider, StorageUsageCollectionBackgroundService Worker, TaskCompletionSource Started, TaskCompletionSource Release)>
        CreateAppAsync(StorageUsageFeature feature, bool enabled = true, bool supported = true, bool requireAuthentication = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        if (requireAuthentication)
        {
            builder.Services.AddAuthentication("test").AddCookie("test", options => options.Events.OnRedirectToLogin = context =>
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            });
            builder.Services.AddAuthorization();
        }

        void Configure(StorageUsageCollectionOptions options)
        {
            options.Enabled = enabled;
            options.StartupDelay = TimeSpan.FromHours(1);
            options.StartupJitter = TimeSpan.Zero;
        }

        builder.Services.AddDocumentStorage(options => Configure(options.UsageCollection)).WithProvider<StorageUsageDashboardTests.Invoice>(_ => new InMemoryDocumentStoreProvider());
        builder.Services.AddBlobStorage(options => Configure(options.UsageCollection)).WithInMemoryClient("archive");
        builder.Services.AddFileStorage(factory => factory.RegisterProvider("archive", provider => provider.UseInMemory("invoices")))
            .WithUsageCollection(usage => usage.Enabled(enabled).StartupDelay(TimeSpan.FromHours(1)));
        var provider = Substitute.For<IStorageUsageProvider>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var app = default(WebApplication);
        StorageUsageProviderDescriptor Descriptor()
        {
            var document = app.Services.GetServices<DocumentStoreClientDescriptor>().Single();
            return new()
            {
                Feature = feature, DatabaseKey = "test", PhysicalStoreKey = "test-" + feature,
                Capabilities = supported ? new() { SupportsItemCount = true } : StorageUsageCapabilities.Unsupported,
                Bindings = [feature == StorageUsageFeature.Documents
                    ? new() { ClientId = document.ClientId, ClientName = document.Name, DocumentType = document.TypeIdentity.Value }

                    : new() { ClientId = "archive", ClientName = "archive", LocationName = feature == StorageUsageFeature.Files ? "invoices" : null }]
            };
        }

        provider.DescribeAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult(Result<StorageUsageProviderDescriptor>.Success(Descriptor())));
        var captures = 0;
        provider.CaptureAsync(Arg.Any<StorageUsageCollectionOptions>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var count = Interlocked.Increment(ref captures);
            started.TrySetResult();
            await release.Task.WaitAsync(call.ArgAt<CancellationToken>(1));
            return Result<StorageUsageCapture>.Success(new()
            {
                Descriptor = Descriptor(), ItemCount = new() { Value = 100 + count, CapturedAt = DateTimeOffset.UtcNow }, State = StorageUsageState.Partial
            });
        });
        builder.Services.AddSingleton(provider);
        builder.Services.AddDashboard(options =>
        {
            if (!requireAuthentication) options.AllowAnonymous();
            options.WithGroupPath("/ops/tools").WithPluginAssemblyContaining<Presentation.Web.Storage.Blobs.Dashboard.DashboardEndpoints>();
        });
        app = builder.Build();
        app.UseRouting();
        if (requireAuthentication)
        {
            app.UseAuthentication();
            app.UseAuthorization();
        }

        app.MapEndpoints();
        await app.StartAsync();
        var worker = feature switch
        {
            StorageUsageFeature.Documents => (StorageUsageCollectionBackgroundService)app.Services.GetRequiredService<DocumentStorageUsageCollectionService>(),
            StorageUsageFeature.Blobs => app.Services.GetRequiredService<BlobStorageUsageCollectionService>(),
            _ => app.Services.GetRequiredService<FileStorageUsageCollectionService>()
        };

        await WaitUntilAsync(() => worker.GetStatus().Lifecycle == (enabled && supported ? BackgroundWorkerLifecycle.Running : BackgroundWorkerLifecycle.Disabled));
        return (app, app.GetTestClient(), provider, worker, started, release);
    }
}
